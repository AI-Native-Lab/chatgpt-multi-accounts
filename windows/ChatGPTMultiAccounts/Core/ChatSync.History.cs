using static ChatGPTMultiAccounts.Core.SharedChats;

namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    // Paginated thread/read does not reconstruct missing turns from a copied JSONL.
    // The primary key of an index is the physical session UUID at the end of the file name.
    const string Projection = "thread_history_projection_state";
    static readonly string[] HistoryTables = ["thread_turns", "thread_items", "thread_realtime_items", Projection];
    internal static string ProjectionQuery(string file, string? session = null)
    {
        bool status = Sqlite.ReadOnly(file, "PRAGMA table_info(thread_turns)").Any(r => r[1] as string == "status");
        // A terminal status can arrive after the final rollout byte was already indexed.
        string finished = status ? "(SELECT count(*) FROM thread_turns f WHERE f.thread_id=p.thread_id " +
            "AND f.status IN ('completed','failed','interrupted'))" : "0";
        return "SELECT thread_id,next_rollout_byte_offset,next_rollout_ordinal," +
            "(SELECT count(*) FROM thread_turns t WHERE t.thread_id=p.thread_id)," +
            "(SELECT count(*) FROM thread_items i WHERE i.thread_id=p.thread_id)," + finished +
            " FROM thread_history_projection_state p" +
            (session == null ? " ORDER BY thread_id" : $" WHERE p.thread_id={Sqlite.Quote(session)}");
    }

    sealed record Cursor(long Bytes, long Ordinal, long Turns, long Items, long Finished)
    {
        public bool Extends(Cursor old) => Bytes >= old.Bytes && Ordinal >= old.Ordinal && Turns >= old.Turns
            && Items >= old.Items && Finished >= old.Finished && this != old;
    }
    sealed record Edition(Data Owner, string File, Cursor End);
    sealed record Catalog(string File, Dictionary<string, Cursor> Entries)
    {
        public Sqlite.Copy? Snapshot;
        public bool CheckedSchema, CanStream;
    }

    sealed partial class Changes
    {
        static string At(Cursor end) => $"next_rollout_byte_offset={end.Bytes} AND next_rollout_ordinal={end.Ordinal}";

        static void CheckHistorySchema(Sqlite.Copy snapshot, Catalog destination)
        {
            foreach (string table in HistoryTables)
            {
                var columns = Columns(snapshot, table);
                if (!columns.Contains("thread_id") || !columns.SequenceEqual(
                    Sqlite.ReadOnly(destination.File, $"PRAGMA table_info({table})").Select(r => r[1] as string)))
                    throw new IOException("Incompatible history schemas.");
            }
        }

        readonly Dictionary<string, Catalog> catalogs = new();
        readonly Dictionary<(string Thread, string Session), List<Edition>> editions = new();

        public void CloseCatalogs()
        {
            foreach (var catalog in catalogs.Values) catalog.Snapshot?.Dispose();
        }

        void ObserveHistory(List<Data> data)
        {
            foreach (var d in data)
            {
                string? file = NewestDatabase(d.Window.Home, "thread_history");
                if (file == null || new FileInfo(file).LinkTarget != null || !d.ThreadColumns.Contains("history_mode")) continue;
                try
                {
                    var entries = Sqlite.ReadOnly(file, ProjectionQuery(file))
                        .Where(r => r is [string, long, long, long, long, long]).ToDictionary(r => (string)r[0]!,
                            r => new Cursor((long)r[1]!, (long)r[2]!, (long)r[3]!, (long)r[4]!, (long)r[5]!));
                    catalogs[d.Window.Id] = new(file, entries);
                    void ObserveFile(string thread, string path)
                    {
                        string session = SessionKey(path);
                        if (!Guid.TryParseExact(session, "D", out _) || !entries.TryGetValue(session, out var end) ||
                            end.Bytes <= 0 || end.Ordinal <= 0 || (IsPlainChat(path) && end.Bytes > Size(path))) return;
                        var key = (thread, session);
                        if (!editions.TryGetValue(key, out var available)) editions[key] = available = new();
                        available.Add(new(d, path, end));
                    }
                    foreach (var c in d.Chats.Values.Where(c => c.TopLevel && c.Paginated && !c.Segment && c.File != null && !Skip(c)))
                    {
                        if (ValidRollout(d.Window, c.File!)) ObserveFile(c.Id, c.File!);
                        if (d.Parents.TryGetValue(c.Id, out string? parent)) ObserveFile(c.Id, parent);
                    }
                }
                catch (IOException e) { report.Notes.Add($"Couldn't read the turn index in {d.Window.Label}: {e.Message}"); }
            }
        }

        // A running turn may contain many separate user and assistant messages.
        // Publish only the prefix durably indexed by Codex. The same SQLite snapshot
        // is used later by SyncHistory, even if the source keeps appending meanwhile.
        public long? Checkpoint(Data source, Chat chat, string path, Data target, Chat? own)
        {
            if (!source.Window.Live || !chat.Paginated || !IsPlainChat(path) || chat.Archived ||
                own is { Paginated: false } || own?.File is string file && (!IsPlainChat(file) ||
                    SessionKey(file) != SessionKey(path))) return null;
            string key = SessionKey(path);
            if (!Guid.TryParseExact(key, "D", out _) ||
                !catalogs.TryGetValue(source.Window.Id, out var from) ||
                !catalogs.TryGetValue(target.Window.Id, out var to) ||
                !from.Entries.TryGetValue(key, out var end) || end.Bytes <= 0 ||
                end.Bytes > Size(path) || CompleteLength(path, end.Bytes) != end.Bytes) return null;
            var before = to.Entries.GetValueOrDefault(key);
            bool longer = before != null && end.Finished > before.Finished && end.Turns > before.Turns;
            if (!longer && before != null && (!end.Extends(before) || before.Bytes >= end.Bytes)) return null;
            if (!longer && own?.File != null && Size(own.File) >= end.Bytes) return null;
            string match = $"thread_id={Sqlite.Quote(key)}";
            if (!from.CheckedSchema)
            {
                var items = Sqlite.ReadOnly(from.File, "PRAGMA table_info(thread_items)").Select(r => r[1] as string).ToHashSet();
                var turns = Sqlite.ReadOnly(from.File, "PRAGMA table_info(thread_turns)").Select(r => r[1] as string).ToHashSet();
                from.CanStream = items.IsSupersetOf(["item_type", "rollout_ordinal", "turn_id"]) &&
                    turns.IsSupersetOf(["rollout_ordinal", "status", "turn_id"]);
                from.CheckedSchema = true;
            }
            if (!from.CanStream) return null;
            // Do not copy a large database on every token, command or progress event.
            // A stale inProgress flag from an earlier interrupted turn is insufficient.
            string query = $"SELECT 1 FROM {Projection} p WHERE {match} AND EXISTS(SELECT 1 FROM thread_items WHERE {match} " +
                $"AND rollout_ordinal >= {(longer ? 0 : before?.Ordinal ?? 0)} AND rollout_ordinal < p.next_rollout_ordinal " +
                "AND item_type IN ('userMessage','agentMessage') AND turn_id=(SELECT turn_id FROM " +
                $"(SELECT turn_id,status FROM thread_turns WHERE {match} ORDER BY rollout_ordinal DESC LIMIT 1) " +
                "WHERE status='inProgress'))";
            if (from.Snapshot == null)
            {
                if (Sqlite.ReadOnly(from.File, query).Count == 0) return null;
                from.Snapshot = Sqlite.CopyOf(from.File, online: true);
            }
            if (from.Snapshot.Query(query).Count != 1) return null;
            // A busy source may have advanced between ObserveHistory and the
            // online backup. Publish exactly what this snapshot indexes instead
            // of losing every attempt to the next command or token event.
            if (from.Snapshot.Query(ProjectionQuery(from.Snapshot.File, key)) is not
                [[_, long bytes, long ordinal, long turnCount, long itemCount, long finished]]) return null;
            var actual = new Cursor(bytes, ordinal, turnCount, itemCount, finished);
            if (actual != end)
            {
                if (!actual.Extends(end) || bytes > Size(path) || CompleteLength(path, bytes) != bytes ||
                    !editions.TryGetValue((chat.Id, key), out var available)) return null;
                from.Entries[key] = end = actual;
                available.RemoveAll(e => e.Owner == source);
                available.Add(new(source, path, actual));
            }
            foreach (string table in HistoryTables)
                if (!Columns(from.Snapshot, table).SequenceEqual(
                    Sqlite.ReadOnly(to.File, $"PRAGMA table_info({table})").Select(r => r[1] as string))) return null;
            return end.Bytes;
        }

        void SyncHistory(Data original, Data d, Writers writers, Func<Window, bool>? eligible)
        {
            if (!catalogs.TryGetValue(d.Window.Id, out var destination)) return;
            var batches = new Dictionary<Catalog, List<(string Session, string Thread, Cursor? Before, Cursor After)>>();
            foreach (var c in d.Chats.Values.Where(c => c.TopLevel && c.Paginated && c.File != null && !Skip(c)))
            {
                if (!ValidRollout(d.Window, c.File!) || original.Chats.GetValueOrDefault(c.Id)?.Segment == true) continue;
                void Add(string path)
                {
                    string key = SessionKey(path);
                    if (!editions.TryGetValue((c.Id, key), out var available)) return;
                    var before = destination.Entries.GetValueOrDefault(key);
                    // The most advanced replica may be writing a new turn. In that case
                    // repair the last committed version from another matching replica.
                    foreach (var src in available.Where(e => e.Owner.Window.Id != d.Window.Id && (before == null || e.End.Extends(before)))
                        .OrderByDescending(e => e.End.Bytes).ThenByDescending(e => e.End.Turns).ThenByDescending(e => e.End.Items).ThenByDescending(e => e.End.Finished))
                    {
                        if ((IsPlainChat(path) && Size(path) < src.End.Bytes) || !File.Exists(src.File)) continue;
                        if (!writers.Take(c.Id)) return;
                        var check = CompareContent(src.File, path);
                        if (check.Result == Comparison.Different || Math.Min(check.SourceLength, check.TargetLength) < src.End.Bytes) continue;
                        var source = catalogs[src.Owner.Window.Id];
                        if (!batches.TryGetValue(source, out var list)) batches[source] = list = new();
                        list.Add((key, c.Id, before, src.End));
                        break;
                    }
                }
                if (original.Parents.TryGetValue(c.Id, out string? parent)) Add(parent);
                Add(c.File!);
            }
            if (batches.Count == 0 || eligible?.Invoke(d.Window) == false) return;
            Backup(layout, d, destination.File);
            int repaired = 0;
            foreach (var (source, rows) in batches)
            {
                try
                {
                    var snapshot = source.Snapshot ??= Sqlite.CopyOf(source.File, online: true);
                    var sql = new List<string>();
                    CheckHistorySchema(snapshot, destination);
                    foreach (var (session, _, before, after) in rows)
                    {
                        string match = $"thread_id={Sqlite.Quote(session)}";
                        string expected = before == null ? $"NOT EXISTS(SELECT 1 FROM main.{Projection} WHERE {match})"
                            : $"EXISTS(SELECT 1 FROM main.{Projection} WHERE {match} AND {At(before)})";
                        // A single busy thread or an unrelated branch must not roll back all other repairs.
                        sql.Add($"INSERT INTO temp.ready SELECT {Sqlite.Quote(session)} WHERE {expected} " +
                            $"AND EXISTS(SELECT 1 FROM src.{Projection} WHERE {match} AND {At(after)}) " +
                            $"AND NOT EXISTS(SELECT turn_id FROM main.thread_turns WHERE {match} EXCEPT SELECT turn_id FROM src.thread_turns WHERE {match});");
                        foreach (string table in HistoryTables)
                        {
                            string delta = before == null ? "" : $" EXCEPT SELECT * FROM main.{table} WHERE {match}";
                            sql.Add($"INSERT OR REPLACE INTO main.{table} SELECT * FROM src.{table} WHERE {match} " +
                                $"AND thread_id IN (SELECT id FROM temp.ready){delta};");
                        }
                    }
                    if (eligible?.Invoke(d.Window) == false) return;
                    var ready = Sqlite.WriteReturning(destination.File, $"ATTACH DATABASE {Sqlite.Quote(snapshot.File)} AS src;BEGIN IMMEDIATE;" +
                        "CREATE TEMP TABLE ready(id TEXT PRIMARY KEY);" + string.Concat(sql) + "COMMIT;SELECT id FROM temp.ready;")
                        .Select(row => (string)row[0]!).ToHashSet();
                    original.Received.UnionWith(rows.Where(x => ready.Contains(x.Session)).Select(x => x.Thread));
                    report.Deferred += rows.Count - ready.Count;
                    report.Histories += ready.Count;
                    repaired += ready.Count;
                }
                catch (IOException e)
                {
                    report.Deferred++;
                    report.Notes.Add($"Couldn't refresh a turn index in {d.Window.Label}: {e.Message}");
                }
            }
            if (repaired > 0) report.Notes.Add($"Repaired {repaired} local turn indexes in {d.Window.Label}.");
        }
    }
}
