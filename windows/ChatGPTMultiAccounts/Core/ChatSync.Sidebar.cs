namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    // ChatGPT's incremental sidebar scan can keep obsolete imports and skip older chats with an empty first
    // message. Reconcile only the local host, after re-reading the committed threads and checking their files.
    static void SyncSidebar(Layout layout, Data target, Dictionary<string, string> aliases, Report report,
        Func<Window, bool>? stillClosed, HashSet<string> hidden, Dictionary<string, string> names,
        HashSet<string> received, Writers writers, bool full)
    {
        var window = target.Window;
        string directory = Path.Combine(window.Home, "sqlite");
        string file = Path.Combine(directory, "codex.db");
        if (!File.Exists(file) || Junction.IsLink(directory) || new FileInfo(file).LinkTarget != null) return;
        using var copy = Sqlite.CopyOf(file, online: window.Live);
        var catalog = Columns(copy, "local_thread_catalog");
        if (catalog.Count == 0) return;
        string[] columns = { "host_id", "thread_id", "display_title", "source_created_at", "source_updated_at", "cwd",
            "source_kind", "model_provider", "git_branch", "observation_sequence", "thread_source", "source_recency_at",
            "project_id", "originator" };
        string[] required = { "created_at", "updated_at", "source", "cwd", "title", "archived" };
        if (!columns.All(catalog.Contains) || !required.All(target.ThreadColumns.Contains)
            || !Columns(copy, "local_thread_catalog_sync_state").Contains("observation_sequence"))
        {
            report.Notes.Add($"Skipped the local sidebar of {window.Label} because its database format has changed.");
            return;
        }
        var hosts = copy.Query("SELECT host_id FROM local_thread_catalog_hosts WHERE host_kind = 'local'");
        if (hosts.Count != 1 || hosts[0][0] is not string local) return;
        string host = Sqlite.Quote(local);
        var rows = copy.Query($"SELECT thread_id, display_title, source_updated_at, source_recency_at, project_id, observation_sequence "
            + $"FROM local_thread_catalog WHERE host_id = {host}").ToDictionary(r => (string)r[0]!);
        var indexed = rows.Keys.ToHashSet();
        var active = target.Chats.Values.Where(c => c.TopLevel && !c.Archived && c.File != null
            && InSessions(window.Home, c.File)).Select(c => c.Id).ToHashSet();
        var add = active.Except(indexed).ToList();
        var stale = aliases.Where(p => indexed.Contains(p.Key) && !target.Chats.ContainsKey(p.Key) && active.Contains(p.Value)).ToList();
        var archivedAliases = aliases.Where(p => !target.Chats.ContainsKey(p.Key) && hidden.Contains(p.Value)
            && target.Chats.TryGetValue(p.Value, out var canonical) && canonical.Archived && canonical.File != null)
            .Select(p => p.Key);
        var hide = hidden.Union(archivedAliases).Intersect(indexed).Where(id => !target.Chats.TryGetValue(id, out var c) || c.Archived).ToList();
        string Column(string name, string fallback = "NULL") => target.ThreadColumns.Contains(name) ? "t." + name : fallback;
        string guard = $"EXISTS (SELECT 1 FROM local_thread_catalog_hosts WHERE host_id = {host} AND host_kind = 'local')";
        // Reserve the next local observation in this transaction. Older scans must not replace newer entries.
        string sequence = $"COALESCE((SELECT observation_sequence + 1 FROM local_thread_catalog_sync_state WHERE host_id = {host}), 0)";
        bool confirmTitle = window.Live && catalog.Contains("pending_observed_title");
        string recency = $"COALESCE({Column("recency_at")}, t.updated_at)";
        var sql = new List<string>();
        foreach (var row in target.Copy.Query($"SELECT t.id, t.updated_at, {recency} FROM threads t WHERE t.archived = 0"))
        {
            if (row[0] is not string id || !active.Contains(id) || !rows.TryGetValue(id, out var old)) continue;
            var chat = target.Chats[id];
            string? title = old[1] as string;
            string? localTitle = string.IsNullOrEmpty(chat.Name) ? chat.Title : chat.Name;
            bool rename = names.TryGetValue(id, out string? name) && name != title && name == localTitle;
            var fields = new List<string>();
            if (rename) fields.Add($"display_title = {Sqlite.Quote(name)}");
            // Reindexing a batch can change the catalog timestamp on old imports without
            // changing actual thread activity. Preserve genuinely newer native activity.
            if (full && chat.Paginated && row[1] is long saved && saved > 0 && saved < Convert.ToDouble(old[2])
                && row[2] is long activity && activity > 0 && activity == Convert.ToDouble(old[3]) && title == localTitle)
                fields.Add($"source_updated_at = {saved}");
            if (row[1] is long updated && updated >= Convert.ToDouble(old[2]))
            {
                if (updated > Convert.ToDouble(old[2])) fields.Add($"source_updated_at = {updated}");
                if (row[2] is long recent && recent > Convert.ToDouble(old[3])) fields.Add($"source_recency_at = {recent}");
                if (target.ThreadColumns.Contains("project_id") && chat.ProjectId != old[4] as string)
                    fields.Add($"project_id = {Sqlite.Quote(chat.ProjectId)}");
            }
            bool incoming = received.Contains(id);
            if (fields.Count == 0 && !incoming) continue;
            // A local writer updates its own activity. Only queue fast retries for incoming changes.
            if (!writers.Take(id, retry: incoming || rename)) continue;
            // The native scan confirms titles published by another process. Keep a locally edited title intact.
            if (confirmTitle && (rename || (incoming && title == localTitle && !string.IsNullOrEmpty(title))))
                fields.Add("pending_observed_title = 1");
            if (incoming && catalog.Contains("missing_candidate") && !string.IsNullOrEmpty(chat.Preview))
                fields.Add("missing_candidate = 0");
            fields.Add($"observation_sequence = MAX(COALESCE(observation_sequence, 0), {sequence})");
            string previous = old[5] is long n ? n.ToString() : "NULL";
            string unchanged = old[2] is double time ? FormattableString.Invariant($" AND source_updated_at IS {time:R}") : "";
            if (old[3] is double last) unchanged += FormattableString.Invariant($" AND source_recency_at IS {last:R}");
            sql.Add($"UPDATE main.local_thread_catalog SET {string.Join(", ", fields)} "
                + $"WHERE host_id = {host} AND thread_id = {Sqlite.Quote(id)} AND display_title IS {Sqlite.Quote(title)} "
                + $"AND observation_sequence IS {previous}{unchanged} AND {guard};");
        }
        int refreshed = sql.Count;
        if (add.Count + stale.Count + hide.Count + refreshed == 0 || stillClosed?.Invoke(window) == false) return;
        if (hide.Count > 0)
            sql.Add($"DELETE FROM main.local_thread_catalog WHERE host_id = {host} AND {guard} "
                + $"AND thread_id IN ({string.Join(",", hide.Select(Sqlite.Quote))});");
        if (add.Count > 0)
        {
            string ids = string.Join(",", add.Select(Sqlite.Quote));
            // Paths in the catalog lack the Windows long-path prefix.
            sql.Add($"""
                INSERT INTO main.local_thread_catalog ({string.Join(",", columns)}{(confirmTitle ? ", pending_observed_title" : "")})
                SELECT {host}, t.id, COALESCE(NULLIF({Column("name")}, ''), t.title), t.created_at, t.updated_at,
                    CASE WHEN substr(t.cwd, 1, 4) = {Sqlite.Quote(LongPrefix)} THEN substr(t.cwd, 5) ELSE t.cwd END,
                    t.source, {Column("model_provider")}, {Column("git_branch")}, {sequence},
                    {Column("thread_source")}, {recency}, {Column("project_id")}, {Column("originator")}{(confirmTitle ? ", 1" : "")}
                FROM src.threads t WHERE t.id IN ({ids}) AND t.archived = 0 AND {guard}
                    AND NOT EXISTS (SELECT 1 FROM main.local_thread_catalog WHERE host_id = {host} AND thread_id = t.id);
                """);
        }
        foreach (var (id, canonical) in stale)
            sql.Add($"DELETE FROM main.local_thread_catalog WHERE host_id = {host} AND thread_id = {Sqlite.Quote(id)} AND {guard} "
                + $"AND EXISTS (SELECT 1 FROM local_thread_catalog WHERE host_id = {host} AND thread_id = {Sqlite.Quote(canonical)});");
        // Sqlite.Write uses a fresh connection. Only publish a revision if a guarded write actually succeeded.
        sql.Add("UPDATE main.local_thread_catalog_sync_state SET observation_sequence = observation_sequence + 1 "
            + $"WHERE host_id = {host} AND total_changes() > 0;");
        var metadata = Columns(copy, "local_thread_catalog_metadata");
        if (metadata.Contains("id") && metadata.Contains("catalog_revision"))
            sql.Add("UPDATE main.local_thread_catalog_metadata SET catalog_revision = catalog_revision + 1 WHERE id = 1 AND total_changes() > 0;");
        Backup(layout, target, file);
        Sqlite.Write(file, $"ATTACH DATABASE {Sqlite.Quote(target.Copy.File)} AS src;BEGIN IMMEDIATE;"
            + string.Concat(sql) + "COMMIT;DETACH DATABASE src;");
        report.SidebarAdded += add.Count;
        report.SidebarUpdated += refreshed;
        report.SidebarRemoved += stale.Count + hide.Count;
        report.Notes.Add($"Updated the local sidebar of {window.Label}. Added {add.Count} chats, refreshed {refreshed} and removed {stale.Count + hide.Count} entries.");
    }
}
