using System.Text.Json;
using ZstdSharp;
using static ChatGPTMultiAccounts.Core.SharedChats;

namespace ChatGPTMultiAccounts.Core;

/// <summary>Shares local Codex chats and projects between the windows (the main ChatGPT and every account) by giving
/// each one copies of the others'.
///
/// Since ChatGPT 26.1215 each copy of ChatGPT shows only the chats in its own database (the table threads of
/// state_N.sqlite, with each chat file's full path) and the projects in its tables projects and project_roots. So each
/// window keeps its own chat files, and each eligible window gets:
/// - every chat another window lists that it doesn't: the file is copied to the same place in its own folder, and the
///   other window's row is added to its database, pointing at that copy and at its own project for the same folder;
/// - every project another window has that it doesn't (a project is known by its folders);
/// - the lines another window added to a chat it already has, when its own copy is the start of that one.
/// Only top-level chats participate. Archived conversations require explicit opt-in. A chat
/// or project a window removed doesn't come back to it: what each window had after it was last given chats is kept in
/// &lt;home&gt;\sharing\sync\&lt;id&gt;.json. Two copies of a chat that went different ways are each left as they are.
/// Live mode requires Codex writer locks. Databases are backed up in &lt;home&gt;\sharing\backups before changes.
/// ChatGPT doesn't document its databases: a table or column this needs that isn't there is skipped, with a note.</summary>
public static partial class ChatSync
{
    /// <summary>A copy of ChatGPT: "main" or an account's id, how messages name it, its CODEX_HOME, and whether it is
    /// closed. Live writes also require a compatible writer-lock directory.</summary>
    public sealed record Window(string Id, string Label, string Home, bool Closed)
    {
        internal bool Live { get; init; }
    }
    public sealed record Options(bool Archives = false, bool Deletions = false, bool Sharing = true, bool Live = false)
    {
        internal string? FirstDestination { get; init; }
    }

    public sealed class Report
    {
        /// <summary>Chats given to a window, lines added to a chat a window had, projects given.</summary>
        public int Copied, Updated, Projects, Removed, SidebarAdded, SidebarUpdated, SidebarRemoved;
        public int Renamed, ArchiveChanges, Deleted, Restored, Pins, Moved, Pending;
        public int Deferred, Histories, Layouts;
        internal readonly Dictionary<string, Window> BusyLocks = new(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<(string Profile, string Thread)> WaitingForHistory = new();
        internal int CacheHits;
        /// <summary>Chats left as they were because two windows' copies went different ways (first seen this time).</summary>
        public int Conflicts => conflicted.Count;
        internal readonly HashSet<string> conflicted = new();
        public long CopiedBytes;
        /// <summary>The windows that got something.</summary>
        public readonly List<string> Changed = new();
        public readonly List<string> Notes = new();
    }

    public static string StateFolder(Layout layout) => Path.Combine(layout.SharingFolder, "sync");

    /// <summary>Gives eligible windows in <paramref name="targets"/> (all of them when null) the chats and projects
    /// of the others. Never throws: what can't be done is in the notes.</summary>
    public static Report Run(Layout layout, IReadOnlyList<Window> windows, IReadOnlyCollection<string>? targets = null,
        Action<string>? progress = null, Func<Window, bool>? stillClosed = null, Options? options = null)
    {
        var report = new Report();
        var data = new List<Data>();
        options ??= new();
        if (!options.Sharing) options = new(Sharing: false, Live: options.Live);
        try
        {
            foreach (var window in windows)
            {
                try
                {
                    bool live = options.Live && !window.Closed && Live.Supported(window);
                    if (options.Live && !window.Closed && !live) report.Deferred++;
                    if (Read(window with { Live = live }, report) is Data read) data.Add(read);
                }
                catch (Exception e) { report.Notes.Add($"Couldn't read the chats of {window.Label}: {e.Message}"); }
            }
            // Only reorder recipients. Focus must never break ties when deciding which edit is newer.
            var destinations = data.Where(d => (d.Window.Closed || d.Window.Live) && (targets == null || targets.Contains(d.Window.Id)))
                .OrderByDescending(d => d.Window.Id == options.FirstDestination).ToList();
            var imports = options.Sharing ? Imports(data) : new Dictionary<string, string>();
            using var changes = new Changes(layout, options, report, imports);
            if (!options.Sharing && !changes.HasUndo && !File.Exists(Journal(layout))) return report;
            if (options.Sharing) ResolveContinuations(data, report);
            progress?.Invoke("Checking for duplicate chats…");
            using var messages = new MessageCache(layout, report);
            var replaced = options.Sharing ? Duplicates(data, messages, imports) : new Dictionary<string, string>();
            changes.Observe(data, replaced, messages);
            var aliases = new Dictionary<string, Dictionary<string, string>>();
            foreach (var target in destinations)
            {
                if (!options.Sharing) break;
                progress?.Invoke($"Giving {target.Window.Label} the other windows' chats…");
                try
                {
                    if (stillClosed?.Invoke(target.Window) == false) continue;
                    var map = aliases[target.Window.Id] = new();
                    Give(layout, target, data.Where(d => d != target).ToList(), report, replaced, messages, stillClosed, changes, map);
                }
                catch (Exception e) { report.Notes.Add($"Couldn't give {target.Window.Label} the other windows' chats: {e.Message}"); }
            }
            // Finish reading sources before relocating any of their rollouts.
            foreach (var target in destinations)
            {
                try
                {
                    if (stillClosed?.Invoke(target.Window) == false) continue;
                    changes.Apply(target, aliases.GetValueOrDefault(target.Window.Id) ?? new(), stillClosed);
                }
                catch (Exception e) { report.Notes.Add($"Couldn't sync changes in {target.Window.Label}: {e.Message}"); }
            }
            changes.Save();
            if (options.Live && options.Sharing && OperatingSystem.IsWindows())
                foreach (var target in destinations) CompressIdleSession(target);
        }
        catch (Exception e) { report.Notes.Add($"Couldn't sync local chats: {e.Message}"); }
        finally
        {
            foreach (var d in data) d.Copy.Dispose();
        }
        return report;
    }

    // MARK: Reading a window

    sealed class Chat
    {
        public required string Id { get; init; }
        /// <summary>rollout_path, as the database has it.</summary>
        public required string Listed { get; init; }
        /// <summary>The chat's file inside the window's sessions folder, as it is there (plain or compressed), or null.</summary>
        public string? File { get; init; }
        public bool Archived { get; init; }
        public bool TopLevel { get; init; }
        public string? ProjectId { get; init; }
        public long Updated { get; init; }
        public long Recent { get; init; }
        public bool Segment { get; set; }
        public bool Paginated { get; init; }
        public string? ParentFile { get; set; }
        public string? ParentRelative { get; set; }
        public long Created { get; init; }
        public string? FirstMessage { get; init; }
        public string? Preview { get; init; }
        public string? Cwd { get; init; }
        public bool HasParent { get; init; }
        public bool Native { get; init; }
        public string? Name { get; init; }
        public string? Title { get; init; }
        public long? ArchivedAt { get; init; }
        public bool Pinned { get; init; }
        public string? SectionId { get; init; }
        public long? Position { get; init; }
        public long? EnteredAt { get; init; }
    }

    sealed class Data : IDisposable
    {
        public required Window Window { get; init; }
        public required string Database { get; init; }
        public required Sqlite.Copy Copy { get; init; }
        public required List<string> ThreadColumns { get; init; }
        public List<string> ProjectColumns { get; init; } = new();
        public List<string> RootColumns { get; init; } = new();
        public bool HasProjects => ProjectColumns.Contains("id") && RootColumns.Contains("project_id") && RootColumns.Contains("path");
        public Dictionary<string, Chat> Chats { get; } = new();
        /// <summary>Each project's id and its key: its folders.</summary>
        public Dictionary<string, string> ProjectKeys { get; } = new();
        public Dictionary<string, string> Parents { get; } = new();
        /// <summary>Every project's id, with folders or not.</summary>
        public HashSet<string> ProjectIds { get; } = new();
        public Dictionary<string, Section> Sections { get; } = new();
        public bool HasSections { get; set; }
        public bool HasAppearance { get; set; }
        /// <summary>Whether its database writes paths as \\?\C:\…, as ChatGPT does.</summary>
        public bool? Prefixed { get; set; }
        public bool Changed { get; set; }
        // A completed turn can extend the rollout without changing the catalog's whole-second timestamp.
        public HashSet<string> Received { get; } = new();
        public void Dispose() => Copy.Dispose();
    }

    const string LongPrefix = @"\\?\";

    static Data? Read(Window window, Report report)
    {
        if (NewestDatabase(window.Home, "state") is not string database) return null;
        if (window.Live && new FileInfo(database).LinkTarget != null) return null;
        var copy = Sqlite.CopyOf(database, online: !window.Closed);
        try
        {
            var columns = Columns(copy, "threads");
            if (!columns.Contains("id") || !columns.Contains("rollout_path"))
            {
                report.Notes.Add($"Left the chats of {window.Label} alone: its database {database} has no list of chats this app knows");
                copy.Dispose();
                return null;
            }
            var data = new Data
            {
                Window = window, Database = database, Copy = copy, ThreadColumns = columns,
                ProjectColumns = Columns(copy, "projects"), RootColumns = Columns(copy, "project_roots"),
            };
            string Column(string name, string otherwise = "NULL") => columns.Contains(name) ? name : otherwise;
            string Time(string field) => $"COALESCE({Column(field + "_ms")}, {Column(field)} * 1000, 0)";
            int prefixed = 0, plain = 0;
            foreach (var row in copy.Query($"SELECT id, rollout_path, {Column("archived", "0")}, {Column("source")}, {Column("project_id")}, "
                + $"{Time("updated_at")}, {Time("created_at")}, {Column("first_user_message")}, {Column("cwd")}, "
                + $"{Column("attached_thread_parent_id")}, {Column("forked_from_id")}, {Column("parent_thread_id")}, {Column("thread_source")}, "
                + $"{Column("name")}, {Column("title")}, {Column("archived_at")}, {Column("is_pinned")}, "
                + $"{Column("thread_section_id")}, {Column("section_position")}, {Column("section_entered_at_ms")}, {Column("preview")}, {Time("recency_at")}, {Column("history_mode")} FROM threads"))
            {
                if (row[0] is not string id || row[1] is not string listed) continue;
                if (listed.StartsWith(LongPrefix, StringComparison.Ordinal)) prefixed++; else plain++;
                string path = Strip(listed);
                string? file = Files.IsInside(path, Path.Combine(window.Home, "sessions")) || Files.IsInside(path, Path.Combine(window.Home, "archived_sessions"))
                    ? Existing(path) : null;
                data.Chats[id] = new Chat
                {
                    Id = id, Listed = listed, File = file,
                    Archived = row[2] is long a && a != 0,
                    Paginated = row[22] is "paginated",
                    // ChatGPT's own threads (reviews, sub-agents) name their source as JSON.
                    TopLevel = row[3] is not string source || !source.TrimStart().StartsWith('{'),
                    ProjectId = row[4]?.ToString(),
                    Updated = Convert.ToInt64(row[5]), Created = Convert.ToInt64(row[6]), Recent = Convert.ToInt64(row[21]),
                    FirstMessage = row[7] as string, Cwd = row[8] as string,
                    HasParent = row.Skip(9).Take(3).Any(p => p is string { Length: > 0 }),
                    Native = row[12] is string { Length: > 0 },
                    Name = row[13] as string, Title = row[14] as string, ArchivedAt = row[15] as long?,
                    Pinned = row[16] is long pin && pin != 0,
                    SectionId = row[17] as string, Position = row[18] as long?, EnteredAt = row[19] as long?, Preview = row[20] as string,
                };
            }
            data.Prefixed = prefixed + plain == 0 ? null : prefixed >= plain;
            var sections = Columns(copy, "thread_sections");
            if (columns.Contains("thread_section_id") && sections.Contains("id") && sections.Contains("name"))
            {
                data.HasSections = true;
                data.HasAppearance = sections.Contains("appearance");
                foreach (var row in copy.Query($"SELECT id, name, {(data.HasAppearance ? "appearance" : "NULL")} FROM thread_sections"))
                    if (row[0] is string key && row[1] is string label)
                        data.Sections[key] = new(key, label, row[2] as string);
            }
            if (data.HasProjects)
            {
                var roots = new Dictionary<string, List<string>>();
                string order = data.RootColumns.Contains("position") ? "position" : "rowid";
                foreach (var row in copy.Query($"SELECT project_id, path FROM project_roots ORDER BY project_id, {order}"))
                    if (row[0]?.ToString() is string projectId && row[1] is string root)
                        (roots.TryGetValue(projectId, out var list) ? list : roots[projectId] = new()).Add(root);
                foreach (var row in copy.Query("SELECT id FROM projects"))
                {
                    if (row[0]?.ToString() is not string projectId) continue;
                    data.ProjectIds.Add(projectId);
                    if (roots.TryGetValue(projectId, out var list)) data.ProjectKeys[projectId] = ProjectKey(list);
                }
            }
            return data;
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    static List<string> Columns(Sqlite.Copy copy, string table) =>
        copy.Query($"PRAGMA table_info({table})").Select(r => r[1] as string).OfType<string>().ToList();

    static string ProjectKey(IEnumerable<string> roots) =>
        string.Join("|", roots.Select(r => CodexProjects.Key(Strip(r)).ToLowerInvariant()));

    static string Strip(string path) => path.StartsWith(LongPrefix, StringComparison.Ordinal) ? path[LongPrefix.Length..] : path;

    static string? Existing(string path) =>
        System.IO.File.Exists(path) ? path : OtherForm(path) is string other && System.IO.File.Exists(other) ? other : null;

    // ChatGPT can compress or archive a source rollout between listing it and choosing a copy.
    static long Size(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return -1; }
    }

    // MARK: Giving a window the others' chats

    /// <summary>What a window had after it was last given chats, so what it removed stays removed.</summary>
    sealed class Known
    {
        public List<string> Threads { get; set; } = new();
        public List<string> Projects { get; set; } = new();
        /// <summary>Chats whose copies went different ways, already named in the log.</summary>
        public List<string> Conflicts { get; set; } = new();
        public Dictionary<string, string> Duplicates { get; set; } = new();
    }

    static void Give(Layout layout, Data target, List<Data> sources, Report report,
        Dictionary<string, string> replaced, MessageCache messages, Func<Window, bool>? stillClosed,
        Changes changes, Dictionary<string, string> aliases)
    {
        string stateFile = Path.Combine(StateFolder(layout), target.Window.Id + ".json");
        Known? known = null;
        try { if (System.IO.File.Exists(stateFile)) known = JsonSerializer.Deserialize<Known>(System.IO.File.ReadAllText(stateFile)); }
        catch (Exception e) { report.Notes.Add($"Couldn't read {stateFile} ({e.Message}); {target.Window.Label} gets every chat again"); }
        // A window with no chats at all was reset: it gets everything back.
        var removed = known != null && target.Chats.Count > 0 ? known.Threads.Where(id => !target.Chats.ContainsKey(id)).ToHashSet() : new();
        var removedProjects = known != null && target.ProjectKeys.Count > 0
            ? known.Projects.Where(k => !target.ProjectKeys.ContainsValue(k)).ToHashSet(StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
        var conflicts = new HashSet<string>(known?.Conflicts ?? new());
        var wanted = target.Chats.Values.Where(c => c.TopLevel && !c.Archived && replaced.ContainsKey(c.Id))
            .Select(c => replaced[c.Id]).ToHashSet();
        var installed = new Dictionary<string, string>();

        // Prefer more finished turns within the same physical session. Use the
        // original activity ordering for ties, segments and unindexed copies.
        var best = new Dictionary<string, (Data Source, Chat Chat, string File)>();
        foreach (var source in sources)
            foreach (var chat in source.Chats.Values)
            {
                if (!chat.TopLevel || chat.File == null || chat.Segment || replaced.ContainsKey(chat.Id) || changes.Skip(chat)
                    || changes.SkipDestination(target.Window, chat.Id)) continue;
                // As it is now: giving a window chats earlier in this run may have changed its compressed copy.
                if (Existing(chat.File) is not string file) continue;
                if (best.TryGetValue(chat.Id, out var current))
                {
                    long a = changes.Finished(source, chat, file);
                    long b = changes.Finished(current.Source, current.Chat, current.File);
                    bool comparable = a >= 0 && b >= 0 && a != b && SessionKey(file) == SessionKey(current.File);
                    if (comparable ? a < b : (chat.ParentFile != null, chat.Recent, chat.Updated, Size(file)).CompareTo(
                        (current.Chat.ParentFile != null, current.Chat.Recent, current.Chat.Updated, Size(current.File))) <= 0) continue;
                }
                best[chat.Id] = (source, chat, file);
            }

        var projects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);  // key → the target's project id
        foreach (var (id, key) in target.ProjectKeys) projects.TryAdd(key, id);
        string label = target.Window.Label;
        int copied = 0, updated = 0, given = 0;
        long bytes = 0;
        bool backedUp = false;
        void EnsureBackup()
        {
            if (backedUp) return;
            Backup(layout, target);
            backedUp = true;
        }

        foreach (var source in sources)
        {
            using var writers = new Writers(target.Window, report);
            var sql = new List<string>();
            var checks = new List<string>();
            var undo = new List<Action>();
            var newProjects = new List<(string Key, string Id)>();
            var newFiles = new Dictionary<string, string>();
            int sourceCopied = 0, sourceUpdated = 0;
            long sourceBytes = 0;

            // Its projects the target doesn't have.
            if (target.HasProjects && source.HasProjects)
                foreach (var (sourceId, key) in source.ProjectKeys)
                {
                    if (projects.ContainsKey(key) || removedProjects.Contains(key) || newProjects.Any(p => p.Key == key)) continue;
                    string? id = target.ProjectIds.Contains(sourceId) || newProjects.Any(p => p.Id == sourceId)
                        ? Guid.TryParse(sourceId, out _) ? Guid.NewGuid().ToString() : null : sourceId;
                    if (id == null)
                    {
                        report.Notes.Add($"Didn't give {label} the project {key} of {source.Window.Label}: it has another project with its id");
                        continue;
                    }
                    sql.Add(InsertFrom("projects", target.ProjectColumns, source.ProjectColumns, $"id = {Sqlite.Quote(sourceId)}",
                        c => c switch { "id" => Sqlite.Quote(id), "metadata" => "'{}'", _ => null }));
                    sql.Add(InsertFrom("project_roots", target.RootColumns, source.RootColumns, $"project_id = {Sqlite.Quote(sourceId)}",
                        c => c == "project_id" ? Sqlite.Quote(id) : null));
                    newProjects.Add((key, id));
                }
            string? ProjectFor(Chat chat) =>
                chat.ProjectId != null && source.ProjectKeys.TryGetValue(chat.ProjectId, out var key)
                    ? projects.TryGetValue(key, out var id) ? id : newProjects.FirstOrDefault(p => p.Key == key).Id : null;

            foreach (var (_, chat, sourceFile) in best.Values.Where(b => b.Source == source))
            {
                string relative = Path.GetRelativePath(source.Window.Home, sourceFile);
                try
                {
                    target.Chats.TryGetValue(chat.Id, out var own);
                    if (own != null && (!own.TopLevel || own.Segment || changes.Skip(own))) continue;
                    if (own?.ParentFile != null && chat.ParentFile == null) continue;
                    if (chat.ParentFile != null && !target.Parents.ContainsKey(chat.Id))
                    {
                        if (!writers.Take(chat.Id) || !EnsureParent(target, chat, undo)) continue;
                    }
                    bool reconnect = chat.ParentFile != null && own?.File != null && own.ParentFile == null;
                    if (reconnect && (own!.File != target.Parents.GetValueOrDefault(chat.Id)
                        || CompareContent(chat.ParentFile!, own.File!).Result is not (Comparison.Same or Comparison.SourceHasMore))) continue;
                    if (own?.File != null && !reconnect)
                    {
                        // A chat it has: the lines another window added since.
                        // A copy made while the source was writing can lack the final line even at the same timestamp.
                        long localFinished = changes.Finished(target, own, own.File);
                        long incomingFinished = changes.Finished(source, chat, sourceFile);
                        bool sameSession = localFinished >= 0 && incomingFinished >= 0 && SessionKey(sourceFile) == SessionKey(own.File);
                        if (sameSession && incomingFinished < localFinished) continue;
                        bool longer = sameSession && incomingFinished > localFinished;
                        bool older = !longer && chat.Updated < own.Updated && chat.Recent <= own.Recent;
                        bool checkSettings = older && (!chat.Paginated || !IsPlainChat(sourceFile) || Size(sourceFile) <= Size(own.File));
                        if (!longer && chat.Updated == own.Updated && chat.Recent <= own.Recent && IsPlainChat(sourceFile) == IsPlainChat(own.File))
                        {
                            long a = new FileInfo(sourceFile).Length, b = new FileInfo(own.File).Length;
                            if (a == b) continue;
                            checkSettings = a < b;
                        }
                        if (!ValidRollout(source.Window, sourceFile) || !ValidRollout(target.Window, own.File)) continue;
                        if (checkSettings && (!IsPlainChat(sourceFile) || !EndsInResumeSettings(own.File))) continue;
                        // Loaded replicas can stay locked for a long time. Don't compare
                        // hundreds of MB on every retry when publication cannot proceed.
                        if (target.Window.Live && IsPlainChat(sourceFile) && IsPlainChat(own.File)
                            && (longer || Size(sourceFile) > Size(own.File)) && !writers.Take(chat.Id))
                        {
                            report.WaitingForHistory.Add((target.Window.Id, chat.Id));
                            continue;
                        }
                        long? checkpoint = null;
                        if ((target.Window.Live || source.Window.Live || chat.Paginated) && !Live.Ready(source.Window, chat, sourceFile))
                        {
                            report.Deferred++;
                            if (older || !writers.Take(chat.Id, retry: false) ||
                                (checkpoint = changes.Checkpoint(source, chat, sourceFile, target, own)) == null) continue;
                        }
                        var compared = CompareContent(sourceFile, own.File);
                        if (compared.Result == Comparison.Different && chat.Paginated && own.Paginated && !older)
                        {
                            if (!writers.Take(chat.Id)) continue;
                            if (changes.RepairTail(source, chat, sourceFile, target, own, checkpoint, stillClosed, EnsureBackup))
                            {
                                installed[chat.Id] = own.File;
                                conflicts.Remove(chat.Id);
                                updated++;
                                continue;
                            }
                        }
                        if (checkpoint is long limit)
                        {
                            if (compared.Result != Comparison.SourceHasMore || compared.TargetLength >= limit ||
                                compared.SourceLength < limit) continue;
                            compared.SourceLength = limit;
                        }
                        if (older && compared.Result != Comparison.Different &&
                            !(chat.Paginated && compared.Result == Comparison.SourceHasMore)) continue;
                        long? resumeOffset = null;
                        if (compared.Result == Comparison.Different)
                        {
                            if (!writers.Take(chat.Id)) continue;
                            if (TryResumedTurn(chat.Id, sourceFile, own.File, older, out var turn))
                            {
                                if (turn.Offset == 0) continue;
                                compared = (Comparison.SourceHasMore, turn.SourceSize, turn.TargetSize);
                                resumeOffset = turn.Offset;
                            }
                        }
                        if (compared.Result == Comparison.Different)
                        {
                            if (conflicts.Add(chat.Id))
                            {
                                report.conflicted.Add(chat.Id);
                                report.Notes.Add($"Left {label}'s chat {own.File} as it is: it and {source.Window.Label}'s copy went different ways, so each window keeps its own");
                            }
                            continue;
                        }
                        if (compared.Result != Comparison.SourceHasMore) continue;
                        if (!writers.Take(chat.Id)) continue;
                        EnsureBackup();
                        if (BringUpToDate(layout, target, own.File, sourceFile, compared, undo, resumeOffset, own.Paginated ? own.Id : null) is not string file) continue;
                        checks.Add(Live.Guard(target, own, chat.Id));
                        if (file != own.File)
                            sql.Add($"UPDATE main.threads SET rollout_path = {Sqlite.Quote(Listed(own.Listed.StartsWith(LongPrefix, StringComparison.Ordinal), file))} WHERE id = {Sqlite.Quote(chat.Id)};");
                        sql.Add(UpdateFrom(target.ThreadColumns, source.ThreadColumns, chat.Id, keepActivity: older));
                        newFiles[chat.Id] = file;
                        sourceUpdated++;
                        continue;
                    }
                    if (removed.Contains(chat.Id) && !wanted.Contains(chat.Id)) continue;
                    if (!ValidRollout(source.Window, sourceFile)) continue;
                    if (own != null && !ValidRollout(target.Window, Strip(own.Listed))) continue;
                    long? initialLimit = null;
                    if ((target.Window.Live || source.Window.Live || chat.Paginated) && !Live.Ready(source.Window, chat, sourceFile))
                    {
                        report.Deferred++;
                        if (own != null || !writers.Take(chat.Id, retry: false) ||
                            (initialLimit = changes.Checkpoint(source, chat, sourceFile, target, null)) == null) continue;
                    }
                    if (!writers.Take(chat.Id)) continue;

                    // A chat it doesn't have: a copy in its own folder, in the same place.
                    string destination = Path.Combine(target.Window.Home, relative);
                    if (!ValidRollout(target.Window, destination)) continue;
                    string? there = Existing(destination);
                    if (there != null && (initialLimit != null || !ValidRollout(target.Window, there))) continue;
                    EnsureBackup();
                    string listedFile;
                    if (there == null)
                    {
                        if (initialLimit is long committed)
                        {
                            WriteContent(sourceFile, destination, committed);
                            sourceBytes += committed;
                        }
                        else sourceBytes += CopyChat(sourceFile, destination);
                        string copiedTo = destination;
                        undo.Add(() => System.IO.File.Delete(copiedTo));
                        listedFile = destination;
                    }
                    else
                    {
                        // Left there earlier (sharing, or a copy whose row didn't make it): used when it fits.
                        var compared = CompareContent(sourceFile, there);
                        if (compared.Result == Comparison.Different)
                        {
                            if (conflicts.Add(chat.Id))
                            {
                                report.conflicted.Add(chat.Id);
                                report.Notes.Add($"Didn't give {label} the chat {sourceFile} of {source.Window.Label}: {there} is a different version of it");
                            }
                            continue;
                        }
                        listedFile = BringUpToDate(layout, target, there, sourceFile, compared, undo) ?? there;
                    }
                    bool prefixed = target.Prefixed ?? chat.Listed.StartsWith(LongPrefix, StringComparison.Ordinal);
                    checks.Add(Live.Guard(target, own, chat.Id));
                    newFiles[chat.Id] = listedFile;
                    if (own != null)
                    {
                        // Restore a missing local file without losing this window's pin, section or project.
                        sql.Add($"UPDATE main.threads SET rollout_path = {Sqlite.Quote(Listed(prefixed, listedFile))} WHERE id = {Sqlite.Quote(chat.Id)};");
                        sql.Add(UpdateFrom(target.ThreadColumns, source.ThreadColumns, chat.Id));
                        sourceUpdated++;
                        continue;
                    }
                    string? project = ProjectFor(chat);
                    sql.Add(InsertFrom("threads", target.ThreadColumns, source.ThreadColumns, $"id = {Sqlite.Quote(chat.Id)}", c => c switch
                    {
                        "rollout_path" => Sqlite.Quote(Listed(prefixed, listedFile)),
                        "project_id" => Sqlite.Quote(project),
                        // Only full sync can assign these, after resolving this window's local IDs.
                        "thread_section_id" or "section_position" or "section_entered_at_ms" => "NULL",
                        "is_pinned" => "0",
                        _ => null,
                    }));
                    sourceCopied++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ZstdException)
                {
                    report.Notes.Add($"Couldn't give {label} the chat {sourceFile} of {source.Window.Label}: {e.Message}");
                }
            }
            if (sql.Count == 0) continue;

            try
            {
                EnsureBackup();
                Sqlite.Write(target.Database, $"ATTACH DATABASE {Sqlite.Quote(source.Copy.File)} AS src;BEGIN IMMEDIATE;"
                    + string.Concat(checks) + string.Concat(sql) + "COMMIT;DETACH DATABASE src;");
            }
            catch (Exception e)
            {
                for (int i = undo.Count - 1; i >= 0; i--)
                    try { undo[i](); } catch { }
                report.Notes.Add($"Couldn't give {label} the chats of {source.Window.Label}: {e.Message}");
                continue;
            }
            foreach (var (key, id) in newProjects) projects[key] = id;
            target.Changed = true;
            target.Received.UnionWith(newFiles.Keys);
            conflicts.ExceptWith(newFiles.Keys);
            foreach (var (id, file) in newFiles) installed[id] = file;
            given += newProjects.Count;
            copied += sourceCopied;
            updated += sourceUpdated;
            bytes += sourceBytes;
        }

        if (wanted.Count > 0 && stillClosed?.Invoke(target.Window) != false)
        {
            try
            {
                var ids = RemoveDuplicates(layout, target, replaced, installed, messages, EnsureBackup, report);
                removed.UnionWith(ids);
                report.Removed += ids.Count;
                if (ids.Count > 0) target.Changed = true;
                if (ids.Count > 0 && copied + updated + given == 0) report.Changed.Add(label);
            }
            catch (Exception e) { report.Notes.Add($"Couldn't remove duplicates from {label}: {e.Message}"); }
        }

        if (copied + updated + given > 0)
        {
            report.Copied += copied;
            report.Updated += updated;
            report.Projects += given;
            report.CopiedBytes += bytes;
            report.Changed.Add(label);
            var parts = new List<string>();
            if (copied > 0) parts.Add($"{copied} chats ({Files.FormatSize(bytes)})");
            if (given > 0) parts.Add($"{given} projects");
            if (updated > 0) parts.Add($"the lines added elsewhere to {updated} chats it had");
            report.Notes.Add($"Gave {label} from the other windows: {AccountManager.List(parts)}");
        }

        // What it has now, so what it removes later stays removed.
        try
        {
            var now = target.Changed ? Read(target.Window, new Report()) : null;
            using (now)
            {
                if (known != null)
                    foreach (var pair in known.Duplicates) aliases[pair.Key] = pair.Value;
                foreach (string id in removed)
                    if (replaced.TryGetValue(id, out var canonical)) aliases[id] = canonical;
                var state = new Known
                {
                    Duplicates = aliases,
                    Threads = (now?.Chats.Keys ?? target.Chats.Keys).Union(removed).OrderBy(k => k, StringComparer.Ordinal).ToList(),
                    Projects = (now?.ProjectKeys.Values ?? target.ProjectKeys.Values).Union(removedProjects, StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
                    Conflicts = conflicts.OrderBy(k => k, StringComparer.Ordinal).ToList(),
                };
                Directory.CreateDirectory(StateFolder(layout));
                string json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
                if (known == null || !File.Exists(stateFile) || File.ReadAllText(stateFile) != json)
                    Files.WriteAtomically(stateFile, json);
            }
        }
        catch (Exception e) { report.Notes.Add($"Couldn't note what {label} has now ({e.Message})"); }
    }

    static string Listed(bool prefixed, string file) => (prefixed ? LongPrefix : "") + Path.GetFullPath(file);

    /// <summary>Copies a row of <paramref name="table"/> from the attached database src: the columns both have, with
    /// the values <paramref name="replace"/> gives (SQL) instead of some.</summary>
    static string InsertFrom(string table, List<string> targetColumns, List<string> sourceColumns, string where, Func<string, string?> replace)
    {
        var columns = targetColumns.Where(c => sourceColumns.Contains(c) || replace(c) != null).ToList();
        return $"INSERT INTO main.{table} ({string.Join(", ", columns.Select(Name))}) SELECT {string.Join(", ", columns.Select(c => replace(c) ?? Name(c)))} FROM src.{table} WHERE {where};";
    }

    /// <summary>What a chat's row says about its progress, as another window's row has it after more was added.</summary>
    static readonly string[] Progress =
    {
        "updated_at", "updated_at_ms", "recency_at", "recency_at_ms", "tokens_used", "preview", "title", "first_user_message",
        "model", "reasoning_effort", "has_user_event", "git_sha", "git_branch", "git_origin_url", "cli_version",
    };

    static string UpdateFrom(List<string> targetColumns, List<string> sourceColumns, string id, bool keepActivity = false)
    {
        var columns = Progress.Where(c => targetColumns.Contains(c) && sourceColumns.Contains(c)).ToList();
        if (keepActivity) columns.RemoveAll(c => c is "updated_at" or "updated_at_ms" or "recency_at" or "recency_at_ms");
        if (columns.Count == 0) return "";
        string Assign(string c)
        {
            string value = $"(SELECT {Name(c)} FROM src.threads WHERE id = {Sqlite.Quote(id)})";
            if (c is "updated_at" or "updated_at_ms")
                value = $"CASE WHEN {Name(c)} > {value} THEN {Name(c)} ELSE {value} END";
            return $"{Name(c)} = {value}";
        }
        return $"UPDATE main.threads SET {string.Join(", ", columns.Select(Assign))} WHERE id = {Sqlite.Quote(id)};";
    }

    static string Name(string column) => "\"" + column.Replace("\"", "\"\"") + "\"";

    static void Backup(Layout layout, Data target, string? database = null)
    {
        database ??= target.Database;
        string folder = Path.Combine(layout.SharingFolder, "backups", target.Window.Id);
        Directory.CreateDirectory(folder);
        string name = Path.GetFileNameWithoutExtension(database);
        string backup = Path.Combine(folder, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}.sqlite");
        if (target.Window.Live) Sqlite.OnlineBackup(database, backup);
        else
            foreach (string part in new[] { "", "-wal", "-shm" }.Where(p => System.IO.File.Exists(database + p)))
                System.IO.File.Copy(database + part, backup + part);
        // The last few are kept.
        foreach (var old in Directory.EnumerateFiles(folder, name + "-*.sqlite").OrderByDescending(f => f, StringComparer.Ordinal).Skip(5))
            foreach (string part in new[] { "", "-wal", "-shm" })
                try { System.IO.File.Delete(old + part); } catch { }
    }

    // MARK: Chat files

    /// <summary>Gives <paramref name="own"/> the lines <paramref name="other"/> has after it, as
    /// <paramref name="compared"/> found. Returns the chat's file then, or null when there was nothing to add. A
    /// compressed copy can't be added to, so the whole chat is written next to it, plain, and the compressed one is kept
    /// in &lt;home&gt;\sharing\backups.</summary>
    static string? BringUpToDate(Layout layout, Data target, string own, string other,
        (Comparison Result, long SourceLength, long TargetLength) compared, List<Action> undo, long? resumeOffset = null,
        string? threadId = null)
    {
        if (compared.Result != Comparison.SourceHasMore) return null;
        long complete = CompleteLength(other, compared.SourceLength);
        long start = resumeOffset ?? compared.TargetLength;
        if (complete <= start) return null;
        if (IsPlainChat(own))
        {
            if (new FileInfo(own).Length != compared.TargetLength) return null;
            // Paginated indexes store byte offsets into the rollout. A settings-only
            // divergence verified by TryResumedTurn must keep the source offsets intact.
            if (threadId != null && resumeOffset != null)
            {
                string folder = Path.Combine(layout.SharingFolder, "backups", target.Window.Id, "resumed");
                Directory.CreateDirectory(folder);
                string saved = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".jsonl");
                string staging = own + "." + Guid.NewGuid().ToString("N") + ".new";
                try
                {
                    WriteContent(other, staging, complete);
                    if (!TryResumedTurn(threadId, other, own, false, out var verified)
                        || verified.Offset != resumeOffset || verified.SourceSize != complete || verified.TargetSize != compared.TargetLength)
                        return null;
                    File.Copy(own, saved);
                    File.Replace(staging, own, null);
                    undo.Add(() => File.Copy(saved, own, overwrite: true));
                    return own;
                }
                finally { if (File.Exists(staging)) File.Delete(staging); }
            }
            // Read whole first, so a failure leaves nothing half-added.
            var tail = new MemoryStream();
            using (var input = OpenContent(other))
            {
                Skip(input, start);
                CopyBytes(input, tail, complete - start);
            }
            long before = compared.TargetLength;
            void Undo()
            {
                using var stream = new FileStream(own, FileMode.Open, FileAccess.Write, FileShare.Read);
                if (stream.Length > before) stream.SetLength(before);
            }
            try
            {
                using var output = new FileStream(own, FileMode.Open, FileAccess.Write, FileShare.Read);
                output.Seek(0, SeekOrigin.End);
                tail.Position = 0;
                tail.CopyTo(output);
                output.Flush(true);
            }
            catch
            {
                try { Undo(); } catch { }
                throw;
            }
            undo.Add(Undo);
            return own;
        }
        string plain = OtherForm(own)!;
        if (System.IO.File.Exists(plain)) return null;
        WriteContent(other, plain, complete);
        string kept = Path.Combine(layout.SharingFolder, "backups", target.Window.Id, "replaced",
            Path.GetRelativePath(target.Window.Home, own));
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        if (File.Exists(kept)) kept += "." + Guid.NewGuid().ToString("N");
        try { File.Move(own, kept); }
        catch
        {
            File.Delete(plain);
            throw;
        }
        undo.Add(() =>
        {
            System.IO.File.Move(kept, own);
            System.IO.File.Delete(plain);
        });
        return plain;
    }

    /// <summary>Copies a chat: a compressed one as it is, a plain one up to its last whole line (its window may be
    /// adding one). Through a temporary name, so no half-written chat ever shows. Returns the bytes written.</summary>
    static long CopyChat(string source, string destination)
    {
        if (!IsPlainChat(source))
        {
            CopyFile(source, destination);
            return new FileInfo(destination).Length;
        }
        long complete = CompleteLength(source, new FileInfo(source).Length);
        if (complete == 0) throw new InvalidDataException("This chat has no complete lines yet.");
        WriteContent(source, destination, complete);
        System.IO.File.SetLastWriteTimeUtc(destination, System.IO.File.GetLastWriteTimeUtc(source));
        return complete;
    }

    /// <summary>Writes the first <paramref name="length"/> bytes of a chat's content (decompressed when it is compressed)
    /// to a new plain file, through a temporary name, and checks it.</summary>
    static void WriteContent(string source, string destination, long length)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".{Path.GetFileName(destination)}.{Environment.ProcessId}.cma-tmp");
        try
        {
            using (var input = OpenContent(source))
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                CopyBytes(input, output, length);
                output.Flush(true);
            }
            var check = CompareContent(source, temporary, targetPlain: true);
            if (check.Result is not (Comparison.Same or Comparison.SourceHasMore) || check.TargetLength != length)
                throw new IOException($"The copy of {source} doesn't match it.");
            System.IO.File.Move(temporary, destination, overwrite: false);
        }
        finally
        {
            if (System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary);
        }
    }

    /// <summary>A chat's content: the file itself, or decompressed when it is compressed (.zst; a temporary file says
    /// which with <paramref name="plain"/>).</summary>
    internal static Stream OpenContent(string file, bool? plain = null)
    {
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        if (plain ?? IsPlainChat(file)) return stream;
        try { return new DecompressionStream(stream); }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>How the content of <paramref name="source"/> relates to that of <paramref name="target"/>, each
    /// decompressed when compressed, and how long each is.</summary>
    internal static (Comparison Result, long SourceLength, long TargetLength) CompareContent(string source, string target, bool? targetPlain = null)
    {
        using var a = OpenContent(source);
        using var b = OpenContent(target, targetPlain);
        var bufferA = new byte[1 << 16];
        var bufferB = new byte[1 << 16];
        long lengthA = 0, lengthB = 0;
        while (true)
        {
            int readA = a.ReadAtLeast(bufferA, bufferA.Length, throwOnEndOfStream: false);
            int readB = b.ReadAtLeast(bufferB, bufferB.Length, throwOnEndOfStream: false);
            int shared = Math.Min(readA, readB);
            if (!bufferA.AsSpan(0, shared).SequenceEqual(bufferB.AsSpan(0, shared))) return (Comparison.Different, lengthA, lengthB);
            lengthA += readA;
            lengthB += readB;
            if (readA == readB)
            {
                if (readA < bufferA.Length) return (Comparison.Same, lengthA, lengthB);
                continue;
            }
            // One of them ended.
            if (readA > readB) return (Comparison.SourceHasMore, lengthA + Drain(a), lengthB);
            return (Comparison.TargetHasMore, lengthA, lengthB + Drain(b));
        }
    }

    /// <summary>How much of a chat is whole lines: a plain chat its window is writing may end in half a line.</summary>
    static long CompleteLength(string file, long length)
    {
        if (!IsPlainChat(file) || length == 0) return length;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[1 << 16];
        long end = Math.Min(length, stream.Length);
        while (end > 0)
        {
            int size = (int)Math.Min(buffer.Length, end);
            stream.Seek(end - size, SeekOrigin.Begin);
            stream.ReadExactly(buffer, 0, size);
            int newline = Array.LastIndexOf(buffer, (byte)'\n', size - 1);
            if (newline >= 0) return end - size + newline + 1;
            end -= size;
        }
        return 0;
    }

    static long Drain(Stream stream)
    {
        var buffer = new byte[1 << 16];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) total += read;
        return total;
    }

    static void Skip(Stream stream, long count)
    {
        if (stream.CanSeek)
        {
            stream.Seek(count, SeekOrigin.Begin);
            return;
        }
        var buffer = new byte[1 << 16];
        while (count > 0)
        {
            int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read == 0) throw new IOException("The chat ended sooner than it did a moment ago.");
            count -= read;
        }
    }

    static void CopyBytes(Stream input, Stream output, long count)
    {
        var buffer = new byte[1 << 16];
        while (count > 0)
        {
            int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read == 0) throw new IOException("The chat ended sooner than it did a moment ago.");
            output.Write(buffer, 0, read);
            count -= read;
        }
    }
}
