namespace ChatGPTMultiAccounts.Core;

/// <summary>Coalesce rapid switches and only signal a profile known to the manager.</summary>
internal sealed class ProfileFocus
{
    int last;
    long next;

    public bool Entered(Snapshot? snapshot, int pid, long now)
    {
        if (pid <= 0 || snapshot == null || (snapshot.Main.Pid != pid && !snapshot.Accounts.Any(a => a.Pid == pid)))
        {
            last = 0;
            return false;
        }
        if (last == pid || now < next) return false;
        last = pid;
        next = now + 750;
        return true;
    }
}

/// <summary>Called from the manager's serial background queue. Use committed fields as
/// the change signal because an open WAL can keep its timestamp and size across writes.</summary>
internal sealed class LiveSyncMonitor
{
    long nextProbe, nextSweep;
    bool waiting;
    IReadOnlyDictionary<string, ChatSync.Window>? busyLocks;
    public string? ReleasedDestination { get; private set; }
    int? observed;

    public bool Due(IEnumerable<string> homes, long now, bool activated = false)
    {
        // A release can arrive between ticks. Prioritize that destination without
        // changing source selection, even if a different account just gained focus.
        ReleasedDestination = busyLocks?.FirstOrDefault(pair => WriterReleaseWatch.Released(pair.Key)).Value?.Id;
        if (now < nextProbe && !activated && ReleasedDestination == null) return false;
        if (now >= nextProbe) nextProbe = now + 2400;
        var hash = new HashCode();
        foreach (var home in homes)
        {
            hash.Add(home);
            if (SharedChats.NewestDatabase(home, "state") is not string database) continue;
            try
            {
                Add(ref hash, Path.Combine(home, CodexProjects.TitlesFile));
                Add(ref hash, Path.Combine(home, "external_agent_session_imports.json"));
                // A native reindex can change the sidebar without touching a rollout or the state database.
                string directory = Path.Combine(home, "sqlite");
                string catalog = Path.Combine(directory, "codex.db");
                if (File.Exists(catalog) && !Junction.IsLink(directory) && new FileInfo(catalog).LinkTarget == null)
                {
                    try
                    {
                        foreach (var row in Sqlite.ReadOnly(catalog, "SELECT catalog_revision FROM local_thread_catalog_metadata WHERE id=1"))
                            hash.Add(row[0]);
                    }
                    catch (IOException) { /* Older catalogs have no revision. Keep watching the threads. */ }
                }
                var columns = Sqlite.ReadOnly(database, "PRAGMA table_info(threads)").Select(r => r[1] as string).ToHashSet();
                if (!columns.Contains("id") || !columns.Contains("rollout_path")) continue;
                string[] fields = { "rollout_path", "id", "updated_at_ms", "updated_at", "archived", "archived_at",
                    "recency_at", "recency_at_ms", "name", "title", "preview", "is_pinned", "project_id", "thread_section_id", "section_position", "section_entered_at_ms" };
                string sql = $"SELECT {string.Join(",", fields.Where(columns.Contains))} FROM threads ORDER BY id";
                foreach (var row in Sqlite.ReadOnly(database, sql))
                {
                    foreach (var value in row) hash.Add(value);
                    if (row[0] is not string path) continue;
                    if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
                    if (!Files.IsInside(path, home)) continue;
                    if (!Add(ref hash, path) && SharedChats.OtherForm(path) is string other) Add(ref hash, other);
                }
                string settings = Path.Combine(home, ".codex-global-state.sqlite");
                if (File.Exists(settings) && new FileInfo(settings).LinkTarget == null)
                    foreach (var row in Sqlite.ReadOnly(settings, "SELECT scope,key,value FROM settings WHERE key IN " +
                        "('unified-sidebar-project-order-v1','flat-project-sidebar-preferences-v1','sidebar-expanded-thread-lists-v1') ORDER BY scope,key"))
                        foreach (var value in row) hash.Add(value);
                if (SharedChats.NewestDatabase(home, "thread_history") is string history && new FileInfo(history).LinkTarget == null)
                    foreach (var row in Sqlite.ReadOnly(history, ChatSync.ProjectionQuery(history)))
                        foreach (var value in row) hash.Add(value);
                foreach (var row in Sqlite.ReadOnly(database, "SELECT p.id,p.name,p.position,r.path,r.position FROM projects p " +
                    "LEFT JOIN project_roots r ON p.id=r.project_id ORDER BY p.id,r.position"))
                    foreach (var value in row) hash.Add(value);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Incompatible schemas still receive periodic scans. A busy profile is retried.
                hash.Add(e.GetType());
            }
        }
        int current = hash.ToHashCode();
        // A release alone is enough to retry even with unchanged databases.
        // Keep the periodic sweep for inaccessible paths and missed releases.
        if (observed == current && now < nextSweep && !(activated && waiting) &&
            ReleasedDestination == null) return false;
        waiting = false;
        busyLocks = null;
        observed = current;
        nextSweep = now + 45000;
        return true;
    }

    static bool Add(ref HashCode hash, string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return false;
        hash.Add(file.Length);
        hash.Add(file.LastWriteTimeUtc.Ticks);
        return true;
    }

    public void Retry(long now, IReadOnlyDictionary<string, ChatSync.Window>? locks = null)
    {
        waiting = true;
        busyLocks = locks;
        nextSweep = Math.Min(nextSweep, now + 6000);
    }
    public void Reset()
    {
        observed = null;
        nextProbe = 0;
        waiting = false;
        busyLocks = null;
        ReleasedDestination = null;
    }
}
