using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    static bool ValidRollout(Window window, string file) =>
        InSessions(window.Home, file) || InSessions(window.Home, file, archived: true);

    static string Journal(Layout layout) => Path.Combine(layout.SharingFolder, "changes.json");

    // A previous observation is distinct from a decision still waiting for a running window.
    // Keep fingerprints instead of message text or chat names in this file.
    sealed record Seen(string? Name, string? Index, bool Archived, bool Pinned, bool HasFile, string? Place, string? FileName);
    sealed record ArchiveState(bool Archived, long? At);
    sealed record ArchiveUndo(ArchiveState Before, string Relative, ArchiveState Applied);
    sealed class Profile
    {
        public Dictionary<string, Seen> Last { get; set; } = new();
        public Dictionary<string, ArchiveUndo> Archives { get; set; } = new();
        public Dictionary<string, string> Deleted { get; set; } = new();
        public HashSet<string> Hidden { get; set; } = new();
        public bool TrackingDeletes { get; set; }
        public List<string> Order { get; set; } = new();
        public Dictionary<string, List<string>> SidebarOrders { get; set; } = new();
        public Dictionary<string, Dictionary<string, string>> SidebarValues { get; set; } = new();
        public Dictionary<string, long> MissingSince { get; set; } = new();
        public Dictionary<string, long> MissingFileSince { get; set; } = new();
    }

    sealed class History
    {
        public Dictionary<string, Profile> Profiles { get; set; } = new();
        public Dictionary<string, string> Names { get; set; } = new();
        public Dictionary<string, ArchiveState> Archives { get; set; } = new();
        public Dictionary<string, bool> Pins { get; set; } = new();
        public Dictionary<string, string> Placements { get; set; } = new();
        public List<string> ProjectOrder { get; set; } = new();
        public Dictionary<string, string> SidebarValues { get; set; } = new();
        public HashSet<string> Deleted { get; set; } = new();
        public bool HasUndo => Profiles.Values.Any(p => p.Archives.Count + p.Deleted.Count > 0);
    }

    public static bool NeedsRestore(Layout layout)
    {
        try { return File.Exists(Journal(layout)) && LoadHistory(layout).HasUndo; }
        catch { return false; }
    }

    static History LoadHistory(Layout layout) => File.Exists(Journal(layout))
        ? JsonSerializer.Deserialize<History>(File.ReadAllText(Journal(layout))) ?? throw new InvalidDataException("Invalid sync journal.")
        : new();

    internal static void ForgetProfile(Layout layout, string id)
    {
        var history = LoadHistory(layout);
        if (history.Profiles.Remove(id))
            Files.WriteAtomically(Journal(layout), JsonSerializer.Serialize(history));
    }

    static string? Fingerprint(string? value) => string.IsNullOrEmpty(value) ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    sealed record Observation(Chat Chat, string? Name, CodexProjects.Title? Index, Seen? Previous, Placement? Place, Section? Section)
    {
        public Seen Current { get; } = new(Fingerprint(Name), Fingerprint(Index?.Name), Chat.Archived, Chat.Pinned, Chat.File != null, Place?.Hash,
            Chat.File == null ? null : Path.GetFileName(Chat.File));
        public ArchiveState Archive => new(Chat.Archived, Chat.ArchivedAt);
    }

    sealed partial class Changes : IDisposable
    {
        public void Dispose() => CloseCatalogs();
        readonly Layout layout;
        readonly Options options;
        readonly Report report;
        readonly History history;
        readonly Dictionary<string, string> imports;
        string? saved;
        readonly Dictionary<string, string> names = new();
        readonly HashSet<string> explicitNames = new();
        readonly HashSet<string> retired = new();
        public bool HasUndo => history.HasUndo;
        bool Full => options.Archives && options.Deletions;

        public Changes(Layout layout, Options options, Report report, Dictionary<string, string> imports)
        {
            this.layout = layout;
            this.options = options;
            this.report = report;
            this.imports = imports;
            history = LoadHistory(layout);
            if (File.Exists(Journal(layout))) saved = File.ReadAllText(Journal(layout));
        }

        public void Save()
        {
            report.Pending = history.Profiles.Values.Sum(p => (options.Archives ? 0 : p.Archives.Count)
                + (options.Deletions ? 0 : p.Deleted.Count));
            string json = JsonSerializer.Serialize(history);
            if (saved == json) return;
            Files.WriteAtomically(Journal(layout), json);
            saved = json;
        }
        public bool Skip(Chat chat) => (chat.Archived && (!options.Archives || retired.Contains(chat.Id)))
            || history.Deleted.Contains(chat.Id);

        public bool SkipDestination(Window window, string id)
        {
            var p = For(window);
            return p.Deleted.ContainsKey(id) || p.MissingSince.ContainsKey(id) || p.MissingFileSince.ContainsKey(id)
                || (p.Hidden.Contains(id) && !p.Last.ContainsKey(id));
        }

        Profile For(Window w) => history.Profiles.TryGetValue(w.Id, out var p) ? p : history.Profiles[w.Id] = new();

        Dictionary<string, CodexProjects.Title> Index(Window w)
        {
            try { return CodexProjects.ReadTitles(Path.Combine(w.Home, CodexProjects.TitlesFile)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                report.Notes.Add($"Couldn't read the name index in {w.Label}: {e.Message}");
                return new();
            }
        }

        static string? Name(Data d, Chat c) => d.ThreadColumns.Contains("name") ? c.Name : c.Title;

        public void Observe(List<Data> data, Dictionary<string, string> replaced, MessageCache messages)
        {
            if (options.Sharing) ObserveHistory(data);
            if (!options.Deletions)
            {
                history.Deleted.Clear();
                foreach (var profile in history.Profiles.Values)
                {
                    profile.TrackingDeletes = false;
                    profile.MissingSince.Clear();
                    profile.MissingFileSince.Clear();
                }
            }
            if (!options.Archives) history.Archives.Clear();
            else retired.UnionWith(Duplicates(data, messages, imports, compareArchives: true).Keys);
            if (!Full)
            {
                history.Pins.Clear();
                history.Placements.Clear();
                history.ProjectOrder.Clear();
            }
            else ObserveOrder(data);
            if (!options.Sharing) history.Names.Clear();
            var observations = new List<Observation>();
            foreach (var d in data)
            {
                var p = For(d.Window);
                var index = Index(d.Window);
                var previous = p.Last;
                p.Last = new();
                foreach (var c in d.Chats.Values.Where(c => c.TopLevel && !replaced.ContainsKey(c.Id)))
                {
                    var item = new Observation(c, Name(d, c), index.GetValueOrDefault(c.Id), previous.GetValueOrDefault(c.Id),
                        Full ? Locate(d, c) : null, c.SectionId == null ? null : d.Sections.GetValueOrDefault(c.SectionId));
                    p.Last[c.Id] = item.Current;
                    p.MissingSince.Remove(c.Id);
                    // ChatGPT can remove the file just before committing its DELETE. Avoid
                    // repairing that file in the gap or losing the last complete observation.
                    if (d.Window.Live && options.Deletions && c.File == null && item.Previous is { HasFile: true } prior)
                    {
                        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        if (!p.MissingFileSince.TryGetValue(c.Id, out long first) || first > now)
                            p.MissingFileSince[c.Id] = first = now;
                        if (now - first < 4000)
                        {
                            p.Last[c.Id] = prior;
                            report.Deferred++;
                            continue;
                        }
                    }
                    p.MissingFileSince.Remove(c.Id);
                    if (c.File == null || !ValidRollout(d.Window, c.File)) continue;
                    if (p.Archives.TryGetValue(c.Id, out var undo) && item.Archive != undo.Applied)
                        p.Archives.Remove(c.Id); // A later local action supersedes our change.
                    if (!c.Archived || options.Archives) observations.Add(item);
                }
                if (d.Window.Closed)
                    foreach (string id in p.Archives.Keys.Where(id => !d.Chats.ContainsKey(id) && !p.Deleted.ContainsKey(id)).ToArray())
                        p.Archives.Remove(id);

                // Never infer a deletion from a missing database, an old tombstone, a reset or our own cleanup.
                bool detect = options.Deletions && p.TrackingDeletes;
                p.TrackingDeletes = options.Deletions;
                if (!detect) continue;
                var missing = previous.Where(pair => pair.Value.HasFile && !d.Chats.ContainsKey(pair.Key)
                    && !p.Deleted.ContainsKey(pair.Key) && !replaced.ContainsKey(pair.Key)).ToList();
                if (missing.Count > 1 && !p.Last.Keys.Any(previous.ContainsKey))
                {
                    p.MissingSince.Clear();
                    report.Notes.Add($"Skipped deletions in {d.Window.Label} because its local chat list was reset.");
                    continue;
                }
                foreach (var pair in missing)
                {
                    p.MissingFileSince.Remove(pair.Key);
                    if (!d.Window.Closed && !ConfirmedMissing(d, p, pair.Key, pair.Value))
                    {
                        p.Last[pair.Key] = pair.Value;
                        report.Deferred++;
                        continue;
                    }
                    history.Deleted.Add(pair.Key);
                    p.Hidden.Add(pair.Key);
                    p.MissingSince.Remove(pair.Key);
                    p.Archives.Remove(pair.Key);
                }
            }
            if (options.Sharing)
            {
                foreach (var group in observations.GroupBy(o => o.Chat.Id))
                {
                    if (history.Deleted.Contains(group.Key) || retired.Contains(group.Key)) continue;
                    var copies = group.OrderByDescending(o => o.Chat.Updated).ToList();
                    ChooseName(group.Key, copies);
                    if (options.Archives)
                    {
                        var changed = copies.Where(o => o.Previous != null && o.Previous.Archived != o.Chat.Archived)
                            .OrderByDescending(ArchiveTime).FirstOrDefault();
                        if (changed != null || !history.Archives.ContainsKey(group.Key))
                            history.Archives[group.Key] = (changed ?? copies.OrderByDescending(ArchiveTime)
                                .ThenByDescending(o => o.Chat.Archived).First()).Archive;
                    }
                    if (Full)
                    {
                        var active = copies.Select(x => x.Chat).Where(c => !c.Archived && c.File != null && !c.Segment).ToList();
                        if (active.Count > 1)
                            activity[group.Key] = (active.Max(c => c.Updated), active.Max(c => c.Recent),
                                active.MaxBy(c => c.Updated)!, active.MaxBy(c => c.Recent)!);
                        ChoosePlacement(group.Key, copies);
                        var changed = copies.FirstOrDefault(o => o.Previous != null && o.Previous.Pinned != o.Chat.Pinned);
                        if (changed != null || !history.Pins.ContainsKey(group.Key))
                            history.Pins[group.Key] = changed?.Chat.Pinned ?? copies.Any(o => o.Chat.Pinned);
                    }
                }
            }
            Save(); // Durable decisions also cover targets that are still open or fail during this run.
        }

        static long ArchiveTime(Observation o) => o.Chat.Archived && o.Chat.ArchivedAt is long time
            ? time * 1000 : o.Chat.Updated;

        // A live index can lose a row temporarily during reindexing. Require two snapshots
        // separated by a quiet interval, no writer, no remaining rollout and a final row check.
        bool ConfirmedMissing(Data d, Profile p, string id, Seen seen)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!d.Window.Live) return false;
            if (!p.MissingSince.TryGetValue(id, out long first) || first > now)
            {
                p.MissingSince[id] = now;
                return false;
            }
            if (now - first < 4000 || seen.FileName is not string file || Path.GetFileName(file) != file) return false;
            using var writer = Live.Acquire(d.Window, id);
            if (writer == null) return false;
            var search = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (string folder in new[] { "sessions", "archived_sessions" })
            {
                string path = Path.Combine(d.Window.Home, folder);
                if (!Directory.Exists(path)) continue;
                if (new DirectoryInfo(path).LinkTarget != null || Directory.EnumerateFiles(path, "*", search).Any(f =>
                    string.Equals(Path.GetFileName(f), file, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(SharedChats.OtherForm(f)), file, StringComparison.OrdinalIgnoreCase))) return false;
            }
            return Sqlite.ReadOnly(d.Database, $"SELECT id FROM threads WHERE id={Sqlite.Quote(id)}").Count == 0;
        }

        // A rename need not append a rollout line or change updated_at. Prefer an actual edit since
        // the last scan to an older index entry replicated by an earlier release.
        void ChooseName(string id, List<Observation> copies)
        {
            var byIndex = copies.Where(o => !string.IsNullOrWhiteSpace(o.Index?.Name))
                .OrderByDescending(o => o.Index!.Updated).ToList();
            var edit = copies.Where(o => o.Previous != null && o.Current.Name != o.Previous.Name && o.Current.Name != null)
                .OrderByDescending(o => o.Name == o.Index?.Name ? o.Index?.Updated : null).FirstOrDefault();
            var indexEdit = byIndex.FirstOrDefault(o => o.Previous != null && o.Current.Index != o.Previous.Index);
            string? winner = edit?.Name ?? indexEdit?.Index?.Name;
            if (winner == null && history.Names.TryGetValue(id, out string? hash))
                winner = copies.FirstOrDefault(o => o.Current.Name == hash)?.Name ?? byIndex.FirstOrDefault(o => o.Current.Index == hash)?.Index?.Name;
            winner ??= byIndex.FirstOrDefault()?.Index?.Name ?? copies.FirstOrDefault(o => !string.IsNullOrWhiteSpace(o.Name))?.Name;
            if (string.IsNullOrWhiteSpace(winner) || winner.Contains('\0')) return;
            names[id] = winner;
            history.Names[id] = Fingerprint(winner)!;
            if (edit != null || byIndex.Count > 0 || copies.Any(o => o.Chat.Name != null)) explicitNames.Add(id);
        }

        public void Apply(Data original, Dictionary<string, string> aliases, Func<Window, bool>? stillClosed)
        {
            var w = original.Window;
            var p = For(w);
            if (!options.Sharing && p.Deleted.Count + p.Archives.Count == 0) return;
            using var fresh = original.Changed ? Read(w, report) : null;
            var before = original.Changed ? fresh : original;
            if (before == null) return;
            using var writers = new Writers(w, report);
            bool backedUp = false;
            void Protect()
            {
                if (stillClosed?.Invoke(w) == false) throw new IOException("This window has opened.");
                if (backedUp) return;
                Backup(layout, before);
                backedUp = true;
            }

            void Attempt(string action, Action apply)
            {
                try { apply(); }
                catch (Exception e) { report.Notes.Add($"Couldn't {action} in {w.Label}: {e.Message}"); }
            }

            int restoredBefore = report.Restored;
            if (!options.Deletions)
                foreach (var (id, token) in p.Deleted.ToArray())
                    if (writers.Take(id)) Attempt("restore a chat", () => Restore(before, p, id, token, Protect));

            using var restored = report.Restored > restoredBefore ? Read(w, report) : null;
            var current = report.Restored > restoredBefore ? restored : before;
            if (current == null) return;
            var updates = new List<string>();
            var guards = new List<string>();
            var postponed = new HashSet<string>();
            var observedIndex = Index(w);
            int renamed = 0, pins = 0, moved = 0;
            foreach (var c in current.Chats.Values.Where(c => c.TopLevel))
            {
                if (c.File == null || !ValidRollout(w, c.File)) continue;
                if (w.Live && p.Last.TryGetValue(c.Id, out var seen))
                {
                    var now = new Observation(c, Name(current, c), observedIndex.GetValueOrDefault(c.Id),
                        null, Full ? Locate(current, c) : null, null).Current;
                    if (now.Name != seen.Name || now.Index != seen.Index || now.Archived != seen.Archived ||
                        now.Pinned != seen.Pinned || now.Place != seen.Place)
                    {
                        postponed.Add(c.Id);
                        report.Deferred++;
                        continue;
                    }
                }
                if (history.Deleted.Contains(c.Id))
                {
                    if (writers.Take(c.Id)) Attempt("back up and remove a chat", () => Remove(current, p, c, Protect));
                    continue;
                }
                if (options.Archives || p.Archives.ContainsKey(c.Id))
                    Attempt("change a chat's archive status", () => Archive(current, p, c, Protect, writers));
                if (!options.Sharing || aliases.ContainsKey(c.Id) || Skip(c)) continue;
                bool changeName = names.TryGetValue(c.Id, out string? name) && name != Name(current, c);
                bool changePin = history.Pins.TryGetValue(c.Id, out bool pinned) && c.Pinned != pinned && current.ThreadColumns.Contains("is_pinned");
                bool changePlace = Full && placements.TryGetValue(c.Id, out var desired) && Locate(current, c) != desired.Place;
                // Indexed thread/list skips empty previews, even when a valid imported session has a title.
                // Use the existing title without changing the first message or copying pasted content.
                bool repairPreview = !c.Archived && !c.HasParent && !c.Native && imports.ContainsKey(c.Id)
                    && current.ThreadColumns.Contains("preview") && string.IsNullOrEmpty(c.Preview)
                    && !string.IsNullOrWhiteSpace(c.Title) && InSessions(w.Home, c.File);
                var fields = ActivityFields(current, c);
                if (!(fields.Count > 0 || changeName || changePin || changePlace || repairPreview) || !writers.Take(c.Id)) continue;
                if (repairPreview) fields.Add("preview = COALESCE(NULLIF(preview, ''), title)");
                if (changeName)
                {
                    string column = current.ThreadColumns.Contains("name") ? "name" : "title";
                    if (current.ThreadColumns.Contains(column))
                    {
                        fields.Add($"{column} = {Sqlite.Quote(name)}");
                        renamed++;
                    }
                }
                if (changePin)
                {
                    fields.Add($"is_pinned = {(pinned ? 1 : 0)}");
                    pins++;
                }
                int count = fields.Count;
                if (changePlace) PlaceChat(current, c, fields, updates);
                if (fields.Count != count) moved++;
                if (fields.Count > 0)
                {
                    original.Received.Add(c.Id);
                    guards.Add(Live.Guard(current, c, c.Id, metadataOnly: true));
                    updates.Add($"UPDATE threads SET {string.Join(", ", fields)} WHERE id = {Sqlite.Quote(c.Id)};");
                }
            }
            if (updates.Count > 0)
            {
                Protect();
                Sqlite.Write(current.Database, "BEGIN IMMEDIATE;" + string.Concat(guards) + string.Concat(updates) + "COMMIT;");
                report.Renamed += renamed;
                report.Pins += pins;
                report.Moved += moved;
            }
            using var updated = backedUp ? Read(w, report) : null;
            var after = backedUp ? updated : current;
            if (after == null) return;
            if (stillClosed?.Invoke(w) == false) return;
            if (Full) Attempt("align local projects", () => AlignProjects(original, after, stillClosed));
            if (options.Sharing) Attempt("update the turn index", () => SyncHistory(original, after, writers, stillClosed));
            var index = observedIndex;
            if (options.Sharing) Attempt("update the chat name index", () => WriteNames(after, index, writers, postponed));
            var last = after.Chats.Values.Where(c => c.TopLevel).ToDictionary(c => c.Id, c =>
                new Observation(c, Name(after, c), index.GetValueOrDefault(c.Id), null, Full ? Locate(after, c) : null, null).Current);
            if (w.Live)
                foreach (var pair in p.Last)
                    if (postponed.Contains(pair.Key) || p.MissingFileSince.ContainsKey(pair.Key)
                        || (!last.ContainsKey(pair.Key) && !p.Deleted.ContainsKey(pair.Key)))
                        last[pair.Key] = pair.Value;
            p.Last = last;
            p.Hidden.RemoveWhere(id => after.Chats.TryGetValue(id, out var c) && !c.Archived);
            if (options.Archives) p.Hidden.UnionWith(after.Chats.Values.Where(c => c.TopLevel && c.Archived).Select(c => c.Id));
            Save();
            Attempt("update the local sidebar", () => SyncSidebar(layout, after, aliases, report, stillClosed, p.Hidden,
                names.Where(kv => explicitNames.Contains(kv.Key)).ToDictionary(), original.Received, writers, Full));
            if (backedUp) report.Notes.Add($"Updated local chat settings in {w.Label}.");
        }

        void WriteNames(Data d, Dictionary<string, CodexProjects.Title> index, Writers writers, HashSet<string> postponed)
        {
            var additions = new Dictionary<string, CodexProjects.Title>();
            foreach (var chat in d.Chats.Values.Where(c => c.TopLevel && c.File != null))
            {
                if (Skip(chat) || !names.TryGetValue(chat.Id, out var name) || name != Name(d, chat)) continue;
                var previous = index.GetValueOrDefault(chat.Id);
                if (previous?.Name == name || (previous == null && !d.ThreadColumns.Contains("name"))) continue;
                if (postponed.Contains(chat.Id) || !writers.Take(chat.Id)) continue;
                var time = DateTimeOffset.UtcNow;
                if (previous?.Updated >= time) time = previous.Updated.Value.AddTicks(1);
                string line = JsonSerializer.Serialize(new { id = chat.Id, thread_name = name, updated_at = time });
                additions[chat.Id] = new(line, time, name);
            }
            if (additions.Count == 0) return;
            string file = Path.Combine(d.Window.Home, CodexProjects.TitlesFile);
            if (new FileInfo(file).LinkTarget != null) throw new IOException("The name index is a link.");
            using var guard = d.Window.Live ? Live.TryLock(file + ".lock", true) : null;
            if (d.Window.Live)
            {
                if (guard == null) { report.Deferred++; return; }
                var latest = CodexProjects.ReadTitles(file);
                if (additions.Keys.Any(id => latest.GetValueOrDefault(id) != index.GetValueOrDefault(id)))
                {
                    report.Deferred++;
                    return;
                }
            }
            CodexProjects.Backup(layout, new(d.Window.Id, d.Window.Label, d.Window.Home, true), file);
            string lines = string.Join('\n', additions.Values.Select(t => t.Line)) + "\n";
            if (d.Window.Live)
            {
                using var output = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                if (output.Length > 0)
                {
                    output.Seek(-1, SeekOrigin.End);
                    if (output.ReadByte() != '\n') lines = "\n" + lines;
                }
                output.Write(Encoding.UTF8.GetBytes(lines));
                output.Flush(true);
            }
            else
            {
                string old = File.Exists(file) ? File.ReadAllText(file) : "";
                if (old.Length > 0 && !old.EndsWith('\n')) old += "\n";
                Files.WriteAtomically(file, old + lines);
            }
            foreach (var pair in additions) index[pair.Key] = pair.Value;
        }
    }
}
