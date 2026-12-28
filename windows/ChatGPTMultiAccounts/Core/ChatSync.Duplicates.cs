using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZstdSharp;

namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    // A junction from old sharing can point into a running window's folder. Never move or append through it.
    static bool InSessions(string home, string path, bool archived = false)
    {
        string sessions = Path.Combine(home, archived ? "archived_sessions" : "sessions");
        if (!Path.IsPathFullyQualified(path) || SharedChats.OtherForm(path) == null || !Files.IsInside(path, sessions)) return false;
        try
        {
            if (new FileInfo(path).LinkTarget != null) return false;
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(path)!); dir != null; dir = dir.Parent)
            {
                if (dir.LinkTarget != null) return false;
                if (dir.FullName.Equals(sessions, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        return false;
    }

    // Independent imports of the same session get different thread ids. The import index is read only.
    // Its source paths identify sessions even when the first user message in the database is empty.
    static Dictionary<string, string> Imports(List<Data> data)
    {
        var imports = new Dictionary<string, string>();
        foreach (var d in data)
        {
            var index = Files.ReadJson(Path.Combine(d.Window.Home, "external_agent_session_imports.json"));
            if (index?["records"] is not JsonArray records) continue;
            foreach (var record in records.OfType<JsonObject>())
                if (record["imported_thread_id"] is JsonValue id && id.TryGetValue<string>(out var key)
                    && record["source_path"] is JsonValue path && path.TryGetValue<string>(out var source)
                    && !string.IsNullOrWhiteSpace(source))
                    imports[key] = CodexProjects.Key(source).ToLowerInvariant();
        }
        return imports;
    }

    static Dictionary<string, string> Duplicates(List<Data> data, MessageCache messages,
        Dictionary<string, string> imports, bool compareArchives = false)
    {
        var replaced = new Dictionary<string, string>();
        var copies = data.SelectMany(d => d.Chats.Values.Where(c => c.TopLevel && c.File != null &&
            (compareArchives ? imports.ContainsKey(c.Id) && ValidRollout(d.Window, c.File)
                             : !c.Archived && InSessions(d.Window.Home, c.File)))).ToLookup(c => c.Id);
        // A native chat with the same prompt is independent. For older databases without source information,
        // compare the full exchange in the same project before treating two ids as one.
        var best = copies.Select(group => group.OrderByDescending(c => c.Updated)
                .ThenByDescending(c => Size(c.File!)).First())
            .Where(c => imports.ContainsKey(c.Id) || (!c.Native && !string.IsNullOrWhiteSpace(c.FirstMessage)
                && !string.IsNullOrWhiteSpace(c.Cwd)));
        foreach (var group in best.GroupBy(c => imports.TryGetValue(c.Id, out var source)
                     ? (Import: source, Cwd: "", First: "")
                     : (Import: (string?)null, Cwd: CodexProjects.Key(c.Cwd!).ToLowerInvariant(), First: Normalize(c.FirstMessage!))))
        {
            if (group.Count() < 2) continue;
            var candidates = new List<(Chat Chat, ulong[] Sequence)>();
            foreach (var chat in group)
            {
                bool imported = group.Key.Import != null;
                var sequence = messages.Read(chat.File!, imported);
                // A different continuation of this id, even in a running window, must remain available.
                if (sequence == null || copies[chat.Id].Any(c => c.HasParent || File.Exists(SharedChats.OtherForm(c.File!)) ||
                    messages.Read(c.File!, imported) is not { } other || !sequence.AsSpan().StartsWith(other))) continue;
                candidates.Add((chat, sequence));
            }
            var kept = new List<(Chat Chat, ulong[] Sequence)>();
            // Archived imports never displace active conversations. Only suppress redundant
            // archive copies during distribution, leaving the original archives intact.
            foreach (var candidate in candidates.OrderBy(c => compareArchives && copies[c.Chat.Id].All(t => t.Archived))
                         .ThenByDescending(c => c.Sequence.Length)
                         .ThenByDescending(c => compareArchives ? copies[c.Chat.Id].Count() : 0)
                         .ThenBy(c => c.Chat.Created).ThenBy(c => c.Chat.Id, StringComparer.Ordinal))
            {
                var match = kept.Find(k => k.Sequence.AsSpan().StartsWith(candidate.Sequence));
                if (match.Chat == null) kept.Add(candidate);
                else if (!compareArchives || copies[candidate.Chat.Id].All(t => t.Archived))
                    replaced[candidate.Chat.Id] = match.Chat.Id;
            }
        }
        return replaced;
    }

    static string Normalize(string message) => message.Replace("\r\n", "\n").Trim();

    // Import rollouts can have only response items, followed by native turns with both kinds of events.
    // Prefer message events per turn so a later native reply doesn't hide the entire imported conversation.
    static ulong[]? Sequence(string file, bool imported)
    {
        using var reader = new StreamReader(OpenContent(file), new UTF8Encoding(false, true));
        var result = new List<ulong>();
        var events = new List<(ulong Hash, bool User)>();
        var responses = new List<(ulong Hash, bool User)>();
        bool user = false, assistant = false;
        void FinishTurn()
        {
            foreach (var message in events.Count > 0 ? events : responses)
            {
                result.Add(message.Hash);
                if (message.User) user = true; else assistant = true;
            }
            events.Clear();
            responses.Clear();
        }
        static string? Field(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static void Add(List<(ulong, bool)> list, bool fromUser, string text)
        {
            text = Normalize(text);
            if (text.Length == 0) return;
            byte[] bytes = Encoding.UTF8.GetBytes((fromUser ? "user\n" : "assistant\n") + text);
            list.Add((BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(bytes)), fromUser));
        }
        while (reader.ReadLine() is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return null;
            string? type = Field(p, "type");
            switch (Field(root, "type"))
            {
                case "session_meta":
                    if (!string.IsNullOrEmpty(Field(p, "forked_from_id")) || !string.IsNullOrEmpty(Field(p, "parent_thread_id"))) return null;
                    break;
                case "event_msg" when type is "task_complete" or "task_started":
                    FinishTurn();
                    break;
                case "event_msg" when type == "thread_rolled_back":
                    return null;
                case "event_msg" when type is "user_message" or "agent_message":
                    if (Field(p, "message") is not string text) return null;
                    Add(events, type == "user_message", text);
                    break;
                case "response_item" when type == "message" && Field(p, "role") is "user" or "assistant":
                    if (!p.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return null;
                    var parts = new StringBuilder();
                    foreach (var part in content.EnumerateArray())
                    {
                        if (Field(part, "text") is not string partText) return null;
                        parts.Append(partText);
                    }
                    string message = Normalize(parts.ToString());
                    bool fromUser = Field(p, "role") == "user";
                    // Some imported sessions contain only a tagged prompt. Keep it when the source is known.
                    if (fromUser && !imported && (message.StartsWith('<') || message.StartsWith("# AGENTS.md", StringComparison.Ordinal))) break;
                    Add(responses, fromUser, message);
                    break;
            }
        }
        FinishTurn();
        return user && assistant ? result.ToArray() : null;
    }

    sealed record CachedMessages(long Length, long Ticks, bool Imported, ulong[]? Hashes);

    sealed class MessageCache : IDisposable
    {
        readonly string file;
        readonly Report report;
        readonly Dictionary<string, CachedMessages> previous;
        readonly Dictionary<string, CachedMessages> used = new(StringComparer.OrdinalIgnoreCase);

        public MessageCache(Layout layout, Report report)
        {
            this.report = report;
            file = Path.Combine(StateFolder(layout), "messages.json");
            try
            {
                if (File.Exists(file)) previous = JsonSerializer.Deserialize<Dictionary<string, CachedMessages>>(File.ReadAllText(file)) ?? new();
                else previous = new();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                previous = new();
                report.Notes.Add("Rebuilding the chat comparison cache.");
            }
        }

        public ulong[]? Read(string path, bool imported)
        {
            try
            {
                var info = new FileInfo(path);
                long length = info.Length, ticks = info.LastWriteTimeUtc.Ticks;
                var entry = used.GetValueOrDefault(path) ?? previous.GetValueOrDefault(path);
                if (entry == null || entry.Length != length || entry.Ticks != ticks || entry.Imported != imported)
                {
                    var hashes = Sequence(path, imported);
                    info.Refresh();
                    if (length != info.Length || ticks != info.LastWriteTimeUtc.Ticks) return null;
                    entry = new(length, ticks, imported, hashes);
                }
                else if (!used.ContainsKey(path)) report.CacheHits++;
                used[path] = entry;
                return entry.Hashes is { Length: >= 2 } ? entry.Hashes : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
                                       or InvalidDataException or DecoderFallbackException or ZstdException)
            {
                report.Notes.Add($"Skipped an unreadable chat during duplicate detection ({e.GetType().Name}).");
                return null;
            }
        }

        public bool Covered(string path, string kept) =>
            used.TryGetValue(path, out var entry) && Read(path, entry.Imported) is { } own &&
            Read(kept, entry.Imported) is { } canonical && canonical.AsSpan().StartsWith(own);

        public void Dispose()
        {
            try
            {
                if (used.Count > 0 || File.Exists(file))
                {
                    string json = JsonSerializer.Serialize(used);
                    if (!File.Exists(file) || File.ReadAllText(file) != json) Files.WriteAtomically(file, json);
                }
            }
            catch (Exception e) { report.Notes.Add($"Couldn't save the chat comparison cache: {e.Message}"); }
        }
    }

    static List<string> RemoveDuplicates(Layout layout, Data target, Dictionary<string, string> replaced,
        Dictionary<string, string> installed, MessageCache messages, Action ensureBackup, Report report)
    {
        var remove = new List<Chat>();
        using var writers = new Writers(target.Window, report);
        var sharedPaths = target.Chats.Values.Where(c => c.File != null).Select(c => c.File!)
            .Concat(installed.Where(p => !target.Chats.ContainsKey(p.Key)).Select(p => p.Value))
            .GroupBy(f => f, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var chat in target.Chats.Values)
        {
            if (!chat.TopLevel || chat.Archived || chat.File == null || !replaced.TryGetValue(chat.Id, out string? id)
                || sharedPaths.Contains(chat.File) || !InSessions(target.Window.Home, chat.File)) continue;
            var canonical = target.Chats.GetValueOrDefault(id);
            if (canonical is { Archived: true } or { TopLevel: false }) continue;
            string? kept = installed.GetValueOrDefault(id) ?? canonical?.File;
            if (kept == null || !InSessions(target.Window.Home, kept) || !writers.Take(chat.Id) ||
                !writers.Take(id) || !messages.Covered(chat.File, kept)) continue;
            remove.Add(chat);
        }
        if (remove.Count == 0) return new();
        ensureBackup();
        string active = target.ThreadColumns.Contains("archived") ? " AND archived = 0" : "";
        // Check the canonical row in the same transaction. An INSERT can be ignored by a trigger without an error.
        string deletes = string.Concat(remove.Select(c =>
            Live.Guard(target, c, c.Id) + $"DELETE FROM main.threads WHERE id = {Sqlite.Quote(c.Id)} AND rollout_path = {Sqlite.Quote(c.Listed)}{active} " +
            $"AND EXISTS (SELECT 1 FROM main.threads WHERE id = {Sqlite.Quote(replaced[c.Id])}{active});"));
        Sqlite.Write(target.Database, $"BEGIN IMMEDIATE;{deletes}COMMIT;");
        // Move only files whose rows actually disappeared, and never overwrite an older backup after a reimport.
        string ids = string.Join(",", remove.Select(c => Sqlite.Quote(c.Id)));
        var left = Sqlite.ReadOnly(target.Database, $"SELECT id FROM threads WHERE id IN ({ids})").Select(r => r[0]).ToHashSet();
        remove.RemoveAll(c => left.Contains(c.Id));
        if (remove.Count == 0) return new();
        string folder = Path.Combine(layout.SharingFolder, "backups", target.Window.Id, "duplicates");
        long bytes = 0;
        foreach (var chat in remove)
        {
            try
            {
                string path = chat.File!;
                string destination = Path.Combine(folder, Path.GetRelativePath(target.Window.Home, path));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination)) destination += "." + Guid.NewGuid().ToString("N");
                long length = new FileInfo(path).Length;
                File.Move(path, destination);
                bytes += length;
            }
            catch (Exception e) { report.Notes.Add($"Couldn't move a duplicate chat file to {folder}: {e.Message}"); }
        }
        report.Notes.Add($"Removed {remove.Count} duplicate chats from {target.Window.Label}. Saved {Files.FormatSize(bytes)} in {folder}.");
        return remove.Select(c => c.Id).ToList();
    }
}
