using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ChatGPTMultiAccounts.Core;

/// <summary>What, besides the chat files (see <see cref="SharedChats"/>), makes every window show the same local Codex
/// projects and chats: the project list in the sidebar and which chat belongs to which project
/// (<c>.codex-global-state.json</c>), the project folders Codex trusts (<c>[projects."…"]</c> in <c>config.toml</c>) and
/// the chats' titles (<c>session_index.jsonl</c>).
///
/// Each copy of ChatGPT keeps these in its own CODEX_HOME and rewrites them while it runs, so they are only written in
/// a copy that is closed: an account's just before it opens, the main ChatGPT's only while it isn't running. A project
/// added in any window is added to every other; one removed is removed from every other (a window that lost every
/// project at once was reset, and gets them back). Trusted folders and titles are only ever added. ChatGPT doesn't
/// document these files: a file or a key that doesn't look as expected is left as it is, with a line in the log, and
/// every file rewritten is backed up first in <c>&lt;home&gt;\sharing\backups</c>.</summary>
public static class CodexProjects
{
    /// <summary>A CODEX_HOME taking part: "main" for the main ChatGPT's, else an account's id. Only a home whose copy of
    /// ChatGPT is closed is <paramref name="Writable"/>.</summary>
    public sealed record Home(string Id, string Label, string CodexHome, bool Writable);

    public const string StateFile = ".codex-global-state.json";
    public const string ConfigFile = "config.toml";
    public const string TitlesFile = "session_index.jsonl";

    /// <summary>Gives every writable home the projects (unless <paramref name="projects"/> is false: since ChatGPT
    /// 26.1215 they are in its database, see <see cref="ChatSync"/>), trusted folders and chat titles of all of them.
    /// Returns what it changed and what it left alone, a line each. Never throws.</summary>
    public static List<string> Sync(Layout layout, IReadOnlyList<Home> homes, bool projects = true, bool titles = true)
    {
        var log = new List<string>();
        void Step(string what, Action<Layout, IReadOnlyList<Home>, List<string>> step)
        {
            try { step(layout, homes, log); }
            catch (Exception e) { log.Add($"Couldn't share {what}: {e.Message}"); }
        }
        if (projects) Step("the projects", SyncProjects);
        Step("trusted project folders", SyncTrust);
        if (titles) Step("chat titles", SyncTitles);
        return log;
    }

    // MARK: Projects

    // ChatGPT's keys in .codex-global-state.json.
    const string SavedRoots = "electron-saved-workspace-roots";
    const string RootLabels = "electron-workspace-root-labels";
    const string LocalProjects = "local-projects";
    const string ProjectOrder = "project-order";
    const string ThreadProjects = "thread-project-assignments";
    const string ThreadRoots = "thread-workspace-root-hints";
    /// <summary>Where a local project's entry may name its folder.</summary>
    static readonly string[] PathFields =
        { "path", "root", "rootPath", "root_path", "workspaceRoot", "workspace_root", "folder", "folderPath", "directory", "dir", "cwd" };

    /// <summary>One home's global state and the project folders in it.</summary>
    sealed class State
    {
        public required Home Home { get; init; }
        public required string File { get; init; }
        public required JsonObject Json { get; init; }
        /// <summary>Every project folder, by <see cref="Key"/>, as it is written.</summary>
        public Dictionary<string, string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>local-projects, when it is a map (or list) of entries that name their folder: id → entry.</summary>
        public Dictionary<string, (string Path, JsonObject Entry)>? Entries { get; set; }
        public bool EntriesAsList { get; set; }
        /// <summary>local-projects is there but looks unlike what this app knows: it is left alone.</summary>
        public bool EntriesUnknown { get; set; }
    }

    static void SyncProjects(Layout layout, IReadOnlyList<Home> homes, List<string> log)
    {
        var states = homes.Select(h => ReadState(h, log)).OfType<State>().ToList();
        string baselineFile = Path.Combine(layout.SharingFolder, "projects.json");
        var baseline = Baseline.Load(baselineFile);

        // What each window added or removed since it was last shared.
        var added = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var state in states)
        {
            var seen = baseline.Seen.GetValueOrDefault(state.Home.Id) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, path) in state.Paths)
                if (!seen.Contains(key)) added.TryAdd(key, path);
            // A window that lost every project at once was reset (ChatGPT has done that after updates), not emptied.
            if (state.Paths.Count > 0)
                foreach (string key in seen)
                    if (!state.Paths.ContainsKey(key)) removed.Add(key);
        }
        var agreed = new Dictionary<string, string>(baseline.Projects, StringComparer.OrdinalIgnoreCase);
        foreach (string key in removed)
            if (!added.ContainsKey(key)) agreed.Remove(key);
        foreach (var (key, path) in added) agreed.TryAdd(key, path);

        foreach (var state in states.Where(s => s.Home.Writable))
        {
            string before = state.Json.ToJsonString();
            int had = state.Paths.Count;
            var notes = new List<string>();
            Apply(state, agreed, states.Where(s => s != state).ToList(), notes);
            notes.ForEach(n => log.Add($"{n} ({state.File})"));
            if (state.Json.ToJsonString() == before) continue;
            Backup(layout, state.Home, state.File);
            string text = state.Json.ToJsonString(JsonOptions);
            Files.WriteAtomically(state.File, text);
            // ChatGPT keeps a second copy, which it reads when the first is damaged.
            if (File.Exists(state.File + ".bak")) Files.WriteAtomically(state.File + ".bak", text);
            log.Add($"Shared the projects with {state.Home.Label}: {state.Paths.Count} projects (had {had})");
        }

        baseline.Projects = agreed;
        baseline.Seen.Clear();
        foreach (var state in states)
            baseline.Seen[state.Home.Id] = new HashSet<string>(state.Paths.Keys, StringComparer.OrdinalIgnoreCase);
        baseline.Save(baselineFile);
    }

    static State? ReadState(Home home, List<string> log)
    {
        string file = Path.Combine(home.CodexHome, StateFile);
        JsonObject json = new();
        if (File.Exists(file))
        {
            if (Files.ReadJson(file) is not JsonObject parsed)
            {
                log.Add($"Left {file} alone: it isn't the JSON ChatGPT writes");
                return null;
            }
            json = parsed;
        }
        var state = new State { Home = home, File = file, Json = json };
        ReadPaths(state);
        return state;
    }

    /// <summary>Reads the project folders of <paramref name="state"/> from its saved roots and local projects.</summary>
    static void ReadPaths(State state)
    {
        state.Paths.Clear();
        if (state.Json[SavedRoots] is JsonArray roots)
            foreach (var root in roots)
                if (Str(root) is string path && IsPath(path)) state.Paths.TryAdd(Key(path), path);
        state.Entries = null;
        state.EntriesUnknown = false;
        var node = state.Json[LocalProjects];
        if (node == null) return;
        var entries = new Dictionary<string, (string, JsonObject)>(StringComparer.Ordinal);
        if (node is JsonObject map)
        {
            foreach (var (name, value) in map)
            {
                if (value is not JsonObject entry || (PathOf(entry) ?? (IsPath(name) ? name : null)) is not string path)
                {
                    state.EntriesUnknown = true;
                    return;
                }
                entries[name] = (path, entry);
            }
        }
        else if (node is JsonArray list)
        {
            state.EntriesAsList = true;
            foreach (var value in list)
            {
                if (value is not JsonObject entry || PathOf(entry) is not string path)
                {
                    state.EntriesUnknown = true;
                    return;
                }
                entries[Str(entry["id"]) ?? Key(path)] = (path, entry);
            }
        }
        else
        {
            state.EntriesUnknown = true;
            return;
        }
        state.Entries = entries;
        foreach (var (path, _) in entries.Values) state.Paths.TryAdd(Key(path), path);
    }

    /// <summary>Makes <paramref name="target"/>'s project folders those of <paramref name="agreed"/>, taking the entries
    /// it lacks from <paramref name="sources"/>, and gives it the other windows' chat-to-project assignments.</summary>
    static void Apply(State target, Dictionary<string, string> agreed, List<State> sources, List<string> notes)
    {
        var json = target.Json;
        var adding = agreed.Where(p => !target.Paths.ContainsKey(p.Key)).ToList();
        var removing = target.Paths.Keys.Where(k => !agreed.ContainsKey(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var addedIds = new List<string>();
        var removedIds = new HashSet<string>(StringComparer.Ordinal);

        // The saved workspace roots: a list of folders.
        if (json[SavedRoots] is JsonArray || (json[SavedRoots] == null && sources.Any(s => s.Json[SavedRoots] is JsonArray)))
        {
            var roots = json[SavedRoots] as JsonArray ?? new JsonArray();
            foreach (var root in roots.ToList())
                if (Str(root) is string path && removing.Contains(Key(path))) roots.Remove(root);
            var present = roots.Select(Str).OfType<string>().Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, path) in adding)
                if (present.Add(key)) roots.Add(JsonValue.Create(path));
            if (json[SavedRoots] == null && roots.Count > 0) json[SavedRoots] = roots;
        }
        else if (json[SavedRoots] != null) notes.Add($"Left {SavedRoots} alone: it isn't a list");

        // Their labels: folder → name.
        if (json[RootLabels] is JsonObject || (json[RootLabels] == null && sources.Any(s => s.Json[RootLabels] is JsonObject)))
        {
            var labels = json[RootLabels] as JsonObject ?? new JsonObject();
            foreach (var name in labels.Select(p => p.Key).Where(n => removing.Contains(Key(n))).ToList()) labels.Remove(name);
            var present = labels.Select(p => Key(p.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, _) in adding)
            {
                if (present.Contains(key)) continue;
                var label = sources.Select(s => s.Json[RootLabels] as JsonObject).OfType<JsonObject>()
                    .SelectMany(l => l).FirstOrDefault(p => Key(p.Key).Equals(key, StringComparison.OrdinalIgnoreCase));
                if (label.Key == null) continue;
                labels[label.Key] = label.Value?.DeepClone();
                present.Add(key);
            }
            if (json[RootLabels] == null && labels.Count > 0) json[RootLabels] = labels;
        }

        // The local projects: id → entry naming its folder.
        var entrySources = sources.Where(s => s.Entries != null).ToList();
        if (target.EntriesUnknown)
        {
            notes.Add($"Left {LocalProjects} alone: its entries don't look as expected");
        }
        else if (target.Entries != null || entrySources.Count > 0)
        {
            bool asList = target.Entries != null ? target.EntriesAsList : entrySources[0].EntriesAsList;
            JsonNode node = json[LocalProjects] ?? (asList ? new JsonArray() : new JsonObject());
            var entries = target.Entries ?? new Dictionary<string, (string Path, JsonObject Entry)>(StringComparer.Ordinal);
            foreach (var (id, (path, entry)) in entries.ToList())
            {
                if (!removing.Contains(Key(path))) continue;
                if (node is JsonArray list) list.Remove(entry);
                else ((JsonObject)node).Remove(id);
                entries.Remove(id);
                removedIds.Add(id);
            }
            foreach (var (key, _) in adding)
            {
                if (entries.Values.Any(e => Key(e.Path).Equals(key, StringComparison.OrdinalIgnoreCase))) continue;
                var found = entrySources.SelectMany(s => s.Entries!.Select(e => (Source: s, Id: e.Key, e.Value.Path, e.Value.Entry)))
                    .FirstOrDefault(e => Key(e.Path).Equals(key, StringComparison.OrdinalIgnoreCase));
                if (found.Source == null) continue;
                if (found.Source.EntriesAsList != asList)
                {
                    notes.Add($"Couldn't add the project {found.Path}: {LocalProjects} is written differently in another window");
                    continue;
                }
                if (entries.ContainsKey(found.Id))
                {
                    notes.Add($"Couldn't add the project {found.Path}: its id {found.Id} names another project here");
                    continue;
                }
                var copy = found.Entry.DeepClone().AsObject();
                if (node is JsonArray list) list.Add(copy);
                else ((JsonObject)node)[found.Id] = copy;
                entries[found.Id] = (found.Path, copy);
                addedIds.Add(found.Id);
            }
            if (json[LocalProjects] == null && entries.Count > 0) json[LocalProjects] = node;
        }

        // The projects' order: their ids (or, in some versions, their folders).
        if (json[ProjectOrder] is JsonArray order && order.All(o => Str(o) != null))
        {
            bool byFolder = order.Count > 0 && order.All(o => IsPath(Str(o)!));
            if (byFolder)
            {
                foreach (var item in order.ToList())
                    if (removing.Contains(Key(Str(item)!))) order.Remove(item);
                var present = order.Select(o => Key(Str(o)!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, path) in adding)
                    if (present.Add(key)) order.Add(JsonValue.Create(path));
            }
            else
            {
                foreach (var item in order.ToList())
                    if (removedIds.Contains(Str(item)!)) order.Remove(item);
                var present = order.Select(o => Str(o)!).ToHashSet(StringComparer.Ordinal);
                foreach (string id in addedIds)
                    if (present.Add(id)) order.Add(JsonValue.Create(id));
            }
        }

        // Which folder each chat belongs to: chat id → folder. Only chats this window doesn't place yet.
        if (json[ThreadRoots] is JsonObject || (json[ThreadRoots] == null && sources.Any(s => s.Json[ThreadRoots] is JsonObject)))
        {
            var hints = json[ThreadRoots] as JsonObject ?? new JsonObject();
            foreach (var source in sources)
                if (source.Json[ThreadRoots] is JsonObject theirs)
                    foreach (var (thread, value) in theirs)
                        if (!hints.ContainsKey(thread)) hints[thread] = value?.DeepClone();
            if (json[ThreadRoots] == null && hints.Count > 0) json[ThreadRoots] = hints;
        }

        // Which project each chat belongs to: chat id → project id, translated to this window's ids through the folder.
        if (target.Entries is { } mine && !target.EntriesUnknown
            && (json[ThreadProjects] is JsonObject || (json[ThreadProjects] == null && sources.Any(s => s.Json[ThreadProjects] is JsonObject))))
        {
            var assignments = json[ThreadProjects] as JsonObject ?? new JsonObject();
            var idByFolder = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, (path, _)) in mine) idByFolder.TryAdd(Key(path), id);
            foreach (var source in sources.Where(s => s.Entries != null))
            {
                if (source.Json[ThreadProjects] is not JsonObject theirs) continue;
                foreach (var (thread, value) in theirs)
                {
                    if (assignments.ContainsKey(thread) || Str(value) is not string theirId) continue;
                    if (!source.Entries!.TryGetValue(theirId, out var project)) continue;
                    if (idByFolder.TryGetValue(Key(project.Path), out var ourId)) assignments[thread] = ourId;
                }
            }
            if (json[ThreadProjects] == null && assignments.Count > 0) json[ThreadProjects] = assignments;
        }

        ReadPaths(target);
    }

    /// <summary>The projects last shared, and what each window had then: <c>&lt;home&gt;\sharing\projects.json</c>.</summary>
    sealed class Baseline
    {
        public Dictionary<string, string> Projects = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, HashSet<string>> Seen = new(StringComparer.Ordinal);

        public static Baseline Load(string file)
        {
            var baseline = new Baseline();
            if (Files.ReadJson(file) is not JsonObject json) return baseline;
            foreach (var path in (json["projects"] as JsonArray ?? new JsonArray()).Select(Str).OfType<string>())
                baseline.Projects.TryAdd(Key(path), path);
            if (json["seen"] is JsonObject seen)
                foreach (var (id, list) in seen)
                    baseline.Seen[id] = (list as JsonArray ?? new JsonArray()).Select(Str).OfType<string>().Select(Key)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return baseline;
        }

        public void Save(string file)
        {
            var seen = new JsonObject();
            foreach (var (id, keys) in Seen)
                seen[id] = new JsonArray(keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
            var json = new JsonObject
            {
                ["version"] = 1,
                ["projects"] = new JsonArray(Projects.Values.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
                ["seen"] = seen,
            };
            Files.WriteJson(json, file);
        }
    }

    // MARK: Trusted folders

    static readonly Regex AnyHeader = new(@"^\s*\[", RegexOptions.Compiled);
    static readonly Regex ProjectHeader = new(@"^\s*\[\s*projects\s*\.\s*(?<key>""(?:[^""\\]|\\.)*""|'[^']*')\s*\]\s*(#.*)?$", RegexOptions.Compiled);
    static readonly Regex ProjectsHeader = new(@"^\s*\[\s*projects\s*\]\s*(#.*)?$", RegexOptions.Compiled);
    static readonly Regex InlineProject = new(@"^\s*(?<key>""(?:[^""\\]|\\.)*""|'[^']*')\s*=\s*\{(?<body>.*)\}\s*(#.*)?$", RegexOptions.Compiled);
    static readonly Regex TrustValue = new(@"(^|[\s,{])trust_level\s*=\s*(?<value>""[^""]*""|'[^']*')", RegexOptions.Compiled);
    static readonly Regex TopLevelProjects = new(@"^\s*projects\s*[.=]", RegexOptions.Compiled);

    static void SyncTrust(Layout layout, IReadOnlyList<Home> homes, List<string> log)
    {
        var configs = new List<(Home Home, string File, string Text, Dictionary<string, (string Path, string? Trust)>? Projects)>();
        foreach (var home in homes)
        {
            string file = Path.Combine(home.CodexHome, ConfigFile);
            string text = File.Exists(file) ? File.ReadAllText(file) : "";
            configs.Add((home, file, text, ReadProjects(text)));
        }
        var trusted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var config in configs)
            foreach (var (key, (path, trust)) in config.Projects ?? new())
                if (trust == "trusted") trusted.TryAdd(key, path);
        foreach (var config in configs.Where(c => c.Home.Writable))
        {
            if (config.Projects == null)
            {
                log.Add($"Left {config.File} alone: its projects aren't written as [projects.\"…\"] tables");
                continue;
            }
            var missing = trusted.Where(t => !config.Projects.ContainsKey(t.Key)).Select(t => t.Value).ToList();
            if (missing.Count == 0) continue;
            Backup(layout, config.Home, config.File);
            Files.WriteAtomically(config.File, AddTrusted(config.Text, missing));
            log.Add($"Trusted {Count(missing.Count, "project folder", "project folders")} in {config.Home.Label}, as in the other windows");
        }
    }

    /// <summary>The project folders a config.toml names, with their trust_level (null when it has none). Null when it
    /// writes its projects in a way this can't add to.</summary>
    internal static Dictionary<string, (string Path, string? Trust)>? ReadProjects(string text)
    {
        var found = new Dictionary<string, (string Path, string? Trust)>(StringComparer.OrdinalIgnoreCase);
        bool topLevel = true, inProjects = false;
        string? current = null;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (AnyHeader.IsMatch(line))
            {
                topLevel = false;
                current = null;
                inProjects = ProjectsHeader.IsMatch(line);
                if (ProjectHeader.Match(line) is { Success: true } header)
                {
                    string path = Unquote(header.Groups["key"].Value);
                    current = Key(path);
                    found.TryAdd(current, (path, null));
                }
                continue;
            }
            if (topLevel && TopLevelProjects.IsMatch(line)) return null;
            if (current != null && TrustValue.Match(line) is { Success: true } trust)
            {
                found[current] = (found[current].Path, Unquote(trust.Groups["value"].Value));
            }
            else if (inProjects && InlineProject.Match(line) is { Success: true } inline)
            {
                string path = Unquote(inline.Groups["key"].Value);
                var value = TrustValue.Match(inline.Groups["body"].Value);
                found.TryAdd(Key(path), (path, value.Success ? Unquote(value.Groups["value"].Value) : null));
            }
        }
        return found;
    }

    /// <summary><paramref name="text"/> with a trusted <c>[projects.'…']</c> table added for each folder; every other
    /// line stays as it was.</summary>
    internal static string AddTrusted(string text, IEnumerable<string> paths)
    {
        string newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var result = new StringBuilder(text);
        if (result.Length > 0 && !text.EndsWith('\n')) result.Append(newline);
        foreach (string path in paths)
        {
            if (result.Length > 0) result.Append(newline);
            result.Append($"[projects.{QuoteKey(path)}]{newline}trust_level = \"trusted\"{newline}");
        }
        return result.ToString();
    }

    static string QuoteKey(string path) =>
        path.Contains('\'') || path.Any(char.IsControl)
            ? "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
            : "'" + path + "'";

    /// <summary>A TOML key or string's value: a literal '…' as it is, a basic "…" with its escapes read.</summary>
    static string Unquote(string quoted)
    {
        if (quoted.Length < 2) return quoted;
        string inner = quoted[1..^1];
        if (quoted[0] == '\'') return inner;
        var result = new StringBuilder();
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c != '\\' || i + 1 >= inner.Length) { result.Append(c); continue; }
            char e = inner[++i];
            switch (e)
            {
                case 'n': result.Append('\n'); break;
                case 't': result.Append('\t'); break;
                case 'r': result.Append('\r'); break;
                case 'b': result.Append('\b'); break;
                case 'f': result.Append('\f'); break;
                case 'u' when i + 4 < inner.Length:
                    result.Append((char)Convert.ToInt32(inner.Substring(i + 1, 4), 16));
                    i += 4;
                    break;
                case 'U' when i + 8 < inner.Length:
                    result.Append(char.ConvertFromUtf32(Convert.ToInt32(inner.Substring(i + 1, 8), 16)));
                    i += 8;
                    break;
                default: result.Append(e); break;
            }
        }
        return result.ToString();
    }

    // MARK: Titles

    internal sealed record Title(string Line, DateTimeOffset? Updated, string? Name);

    static void SyncTitles(Layout layout, IReadOnlyList<Home> homes, List<string> log)
    {
        var titles = homes.Select(h => (Home: h, File: Path.Combine(h.CodexHome, TitlesFile), Latest: ReadTitles(Path.Combine(h.CodexHome, TitlesFile))))
            .ToList();
        var best = new Dictionary<string, Title>(StringComparer.Ordinal);
        foreach (var (_, _, latest) in titles)
            foreach (var (id, title) in latest)
                if (!best.TryGetValue(id, out var known) || Newer(title, known)) best[id] = title;
        foreach (var (home, file, latest) in titles.Where(t => t.Home.Writable))
        {
            var lines = best.Where(b => !latest.TryGetValue(b.Key, out var mine) || Newer(b.Value, mine)).Select(b => b.Value.Line).ToList();
            if (lines.Count == 0) continue;
            bool endsWithNewline = !File.Exists(file) || new FileInfo(file).Length == 0 || ReadLastByte(file) == '\n';
            File.AppendAllText(file, (endsWithNewline ? "" : "\n") + string.Join("\n", lines) + "\n", new UTF8Encoding(false));
            log.Add($"Gave {home.Label} the titles of {Count(lines.Count, "chat", "chats")}");
        }
    }

    /// <summary>The latest title of each chat in a session_index.jsonl: the newest updated_at, else the last line.</summary>
    internal static Dictionary<string, Title> ReadTitles(string file)
    {
        var latest = new Dictionary<string, Title>(StringComparer.Ordinal);
        if (!File.Exists(file)) return latest;
        foreach (string raw in File.ReadLines(file))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            JsonObject? json;
            try { json = JsonNode.Parse(line) as JsonObject; }
            catch { continue; }
            if (Str(json?["id"]) is not string id) continue;
            DateTimeOffset? updated = DateTimeOffset.TryParse(Str(json!["updated_at"]), out var when) ? when : null;
            var title = new Title(line, updated, Str(json["thread_name"]));
            if (!latest.TryGetValue(id, out var known) || !Newer(known, title)) latest[id] = title;
        }
        return latest;
    }

    /// <summary>Whether <paramref name="a"/> was set after <paramref name="b"/>; unknown times are never newer.</summary>
    static bool Newer(Title a, Title b) => a.Updated is { } x && (b.Updated is not { } y || x > y);

    static int ReadLastByte(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(-1, SeekOrigin.End);
        return stream.ReadByte();
    }

    // MARK: Helpers

    static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A folder as compared: without a \\?\ prefix, with backslashes and no trailing one. Compare ignoring
    /// case.</summary>
    public static string Key(string path)
    {
        string p = path.Trim();
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
        p = p.Replace('/', '\\');
        return p.Length > 3 ? p.TrimEnd('\\') : p;
    }

    /// <summary>Whether a string is an absolute folder: C:\…, \\server\… or /….</summary>
    static bool IsPath(string value) => Regex.IsMatch(value, @"^([A-Za-z]:[\\/]|\\\\|/)");

    /// <summary>The folder a local project's entry names.</summary>
    static string? PathOf(JsonObject entry)
    {
        foreach (string field in PathFields)
            if (Str(entry[field]) is string path && IsPath(path)) return path;
        var paths = entry.Select(p => Str(p.Value)).OfType<string>().Where(IsPath).ToList();
        return paths.Count == 1 ? paths[0] : null;
    }

    /// <summary>Copies a file about to be rewritten to <c>&lt;home&gt;\sharing\backups\&lt;window&gt;</c>, keeping the
    /// last three copies of each.</summary>
    internal static void Backup(Layout layout, Home home, string file)
    {
        if (!File.Exists(file)) return;
        string folder = Path.Combine(layout.SharingFolder, "backups", home.Id);
        Directory.CreateDirectory(folder);
        string name = Path.GetFileName(file);
        File.Copy(file, Path.Combine(folder, $"{name}.{DateTime.Now:yyyyMMdd-HHmmss-fff}"), overwrite: true);
        foreach (var old in new DirectoryInfo(folder).EnumerateFiles(name + ".*").OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(3))
            old.Delete();
    }

    static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    static string? Str(JsonNode? node)
    {
        try { return node?.GetValue<string>(); }
        catch { return null; }
    }
}
