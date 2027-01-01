using System.Text;
using System.Text.Json;
using static ChatGPTMultiAccounts.Core.SharedChats;

namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    // Codex can resume a paginated conversation in a new rollout after a failed or interrupted turn.
    // The new file is a continuation, not a standalone history or a conflicting branch.
    sealed record SegmentBase(long Offset, long Ordinal, long HeaderLength);

    static SegmentBase? ReadSegment(string path, string id)
    {
        using var stream = OpenContent(path);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false);
        if (reader.ReadLine() is not string line || !line.Contains("\"history_base\"", StringComparison.Ordinal)) return null;
        using var doc = JsonDocument.Parse(line);
        var meta = doc.RootElement.GetProperty("payload");
        if (doc.RootElement.GetProperty("type").GetString() != "session_meta" || meta.GetProperty("id").GetString() != id
            || !meta.TryGetProperty("history_base", out var parent) || parent.ValueKind == JsonValueKind.Null
            || parent.GetProperty("thread_id").GetString() != id) return null;
        return new(parent.GetProperty("end_byte_offset").GetInt64(), parent.GetProperty("end_ordinal_exclusive").GetInt64(),
            Encoding.UTF8.GetByteCount(line) + 1L);
    }

    static string SessionKey(string file) => Path.GetFileName(file).Split(".jsonl", StringSplitOptions.None)[0] is { Length: >= 36 } stem
        ? stem[^36..] : "";

    // A continuation keeps its own physical session ID. Never flatten the files:
    // native pagination reads both indexes and applies the exact cutoff in the header.
    static void ResolveContinuations(List<Data> data, Report report)
    {
        foreach (var group in data.SelectMany(d => d.Chats.Values.Where(c => c.TopLevel && !c.Archived && !c.HasParent &&
            c.File != null && InSessions(d.Window.Home, c.File)).Select(c => (Owner: d, Chat: c))).GroupBy(x => x.Chat.Id))
        {
            string id = group.Key;
            if (!Guid.TryParseExact(id, "D", out _)) continue;
            var segments = group.Where(x => Path.GetFileName(x.Chat.File!).Contains(id + "_", StringComparison.Ordinal)).ToList();
            if (segments.Count == 0) continue;
            foreach (var item in segments) item.Chat.Segment = true;
            try
            {
                var latest = segments.OrderByDescending(x => Size(x.Chat.File!)).First();
                string path = latest.Chat.File!;
                string key = SessionKey(path);
                if (!Guid.TryParseExact(key, "D", out _) || segments.Any(x => SessionKey(x.Chat.File!) != key)
                    || ReadSegment(path, id) is not { Offset: > 0, Ordinal: > 0 } link)
                {
                    report.Deferred++;
                    continue;
                }
                var originals = new List<(Data Owner, string File)>();
                foreach (var (owner, chat) in group)
                {
                    string sessions = Path.Combine(owner.Window.Home, "sessions");
                    if (Junction.IsLink(sessions)) continue;
                    var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                    foreach (string file in Directory.EnumerateFiles(sessions, "rollout-*-" + id + ".jsonl*", opts))
                    {
                        // Codex compresses old parents independently of their active continuations.
                        // Both names can remain after compression. Follow the same preference as
                        // Existing(.jsonl), but never reconnect a thread through an ambiguous pair.
                        if (!InSessions(owner.Window.Home, file) || SessionKey(file) != id ||
                            owner.Chats.Values.Any(c => c.Id != id && (c.File == file || c.File == OtherForm(file)))) continue;
                        if (File.Exists(OtherForm(file)) && (!chat.Segment || !IsPlainChat(file))) continue;
                        originals.Add((owner, file));
                    }
                }
                if (originals.Count == 0) { report.Deferred++; continue; }
                bool missing = group.Count() != data.Count || group.Any(x => !originals.Any(o => o.Owner == x.Owner));
                var waiting = group.Where(x => !x.Chat.Segment).ToList();
                // A loaded chat can stay locked for hours. Don't rescan every byte of
                // every ancestor when none of the remaining receivers can switch.
                // Exclude them for this pass even if the lock is released mid-sync;
                // the next pass must verify the files before changing their paths.
                if (!missing && waiting.Count > 0 && waiting.All(x => x.Owner.Window.Live && Live.Busy(x.Owner.Window, id)))
                {
                    foreach (var item in waiting)
                    {
                        item.Chat.Segment = true;
                        report.WaitingForHistory.Add((item.Owner.Window.Id, id));
                        Live.WatchRelease(item.Owner.Window, id, report);
                    }
                    report.Deferred += waiting.Count;
                    waiting.Clear();
                }
                bool switching = missing || waiting.Count > 0;
                // Compare uncompressed lengths only when switching to a new segment.
                // Already connected replicas need no decompression on each live scan.
                long ParentSize(string file)
                {
                    if (!switching || IsPlainChat(file)) return Size(file);
                    using var stream = OpenContent(file);
                    return Drain(stream);
                }
                var origin = originals.OrderByDescending(x => ParentSize(x.File))
                    .ThenByDescending(x => x.Owner == latest.Owner).First();
                if (switching)
                {
                    if (File.Exists(OtherForm(origin.File))) { report.Deferred++; continue; }
                    using var prior = VerificationStream(origin.File, FileShare.Read);
                    using var input = VerificationStream(path, FileShare.ReadWrite | FileShare.Delete);
                    input.Position = link.HeaderLength - 1;
                    if (prior.Length < link.Offset || !CheckAncestor(prior, id, link, out var interrupted) ||
                        input.ReadByte() != '\n' || !CompleteContinuation(input, link, latest.Owner.Window.Home, key, interrupted) ||
                        (interrupted && origin.Owner != latest.Owner) ||
                        originals.Any(o => o != origin &&
                        CompareContent(origin.File, o.File).Result is not (Comparison.Same or Comparison.SourceHasMore)))
                    {
                        report.Deferred++;
                        continue;
                    }
                }
                foreach (var (owner, chat) in segments)
                {
                    if (ReadSegment(chat.File!, id) != link) continue;
                    chat.Segment = false;
                    chat.ParentFile = origin.File;
                    chat.ParentRelative = Path.GetRelativePath(origin.Owner.Window.Home, origin.File);
                }
                foreach (var (owner, chat) in group)
                {
                    var existing = originals.FirstOrDefault(o => o.Owner == owner);
                    if (existing.File != null) owner.Parents[id] = existing.File;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ZstdSharp.ZstdException
                or KeyNotFoundException or FormatException or ArgumentException)
            {
                report.Deferred++;
                report.Notes.Add($"Couldn't verify a local continuation: {e.Message}");
            }
        }
    }

    // The byte offsets and ordinals in history_base always refer to the uncompressed rollout.
    static FileStream VerificationStream(string file, FileShare share)
    {
        if (IsPlainChat(file)) return new FileStream(file, FileMode.Open, FileAccess.Read, share);
        using var source = OpenContent(file);
        var copy = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
        try
        {
            source.CopyTo(copy);
            copy.Position = 0;
            return copy;
        }
        catch { copy.Dispose(); throw; }
    }

    static bool EnsureParent(Data target, Chat chat, List<Action> undo)
    {
        if (target.Parents.ContainsKey(chat.Id)) return true;
        string file = Path.Combine(target.Window.Home, chat.ParentRelative!);
        if (!InSessions(target.Window.Home, file) || Existing(file) != null) return false;
        CopyChat(chat.ParentFile!, file);
        target.Parents[chat.Id] = file;
        undo.Add(() => { target.Parents.Remove(chat.Id); File.Delete(file); });
        return true;
    }

    static string? TurnId(JsonElement payload) =>
        payload.TryGetProperty("turn_id", out var value) ? value.GetString() : null;

    static bool CheckAncestor(FileStream stream, string id, SegmentBase link, out bool interrupted)
    {
        interrupted = false;
        string? started = null;
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false, 65536, true);
        long offset = 0, ordinal = 0;
        bool boundary = false, inFailedTurn = false;
        while (reader.ReadLine() is string line)
        {
            if (ordinal == 0)
            {
                using var first = JsonDocument.Parse(line);
                var meta = first.RootElement.GetProperty("payload");
                if (first.RootElement.GetProperty("type").GetString() != "session_meta" ||
                    meta.GetProperty("id").GetString() != id ||
                    (meta.TryGetProperty("history_base", out var parent) && parent.ValueKind != JsonValueKind.Null)) return false;
            }
            if (offset >= link.Offset)
            {
                if (!boundary) return false;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.GetProperty("type").GetString() == "event_msg")
                {
                    var p = root.GetProperty("payload");
                    switch (p.GetProperty("type").GetString())
                    {
                        case "task_started" when !inFailedTurn:
                            started = TurnId(p);
                            inFailedTurn = true;
                            break;
                        case "turn_aborted" when inFailedTurn:
                            if (string.IsNullOrEmpty(started) || started != TurnId(p) ||
                                !p.TryGetProperty("reason", out var reason) || reason.GetString() != "interrupted") return false;
                            interrupted = true;
                            inFailedTurn = false;
                            break;
                        case "task_complete" when inFailedTurn:
                            if (started != TurnId(p) || !p.TryGetProperty("error", out var error) || error.ValueKind == JsonValueKind.Null) return false;
                            inFailedTurn = false;
                            break;
                        case "thread_settings_applied" when p.GetProperty("thread_id").GetString() == id: break;
                        case "item_completed" or "token_count" when inFailedTurn: break;
                        default: return false;
                    }
                }
                else if (!inFailedTurn) return false;
            }
            offset += Encoding.UTF8.GetByteCount(line) + 1L;
            ordinal++;
            if (offset == link.Offset && ordinal == link.Ordinal) boundary = true;
        }
        return boundary && !inFailedTurn && offset == stream.Length;
    }

    sealed record SegmentTurn(string? Id, long Ordinal, long Offset, string Status = "inProgress",
        long? EndOrdinal = null, long? EndOffset = null);

    // Suspension or a process exit can leave a turn without its end event. A
    // subsequent start alone is not proof of recovery. Require the physical
    // session's native index to agree with every turn and the entire file.
    static bool IndexedContinuation(string home, string key, long length, long ordinal, List<SegmentTurn> turns)
    {
        if (NewestDatabase(home, "thread_history") is not string file || new FileInfo(file).LinkTarget != null) return false;
        var rows = Sqlite.ReadOnly(file,
            "SELECT t.turn_id,t.rollout_ordinal,t.rollout_byte_offset,t.status,t.rollout_end_ordinal,t.rollout_end_byte_offset " +
            $"FROM thread_turns t JOIN {Projection} p ON p.thread_id=t.thread_id WHERE t.thread_id={Sqlite.Quote(key)} " +
            $"AND p.next_rollout_byte_offset={length} AND p.next_rollout_ordinal={ordinal} ORDER BY t.rollout_ordinal");
        if (rows.Count != turns.Count) return false;
        for (int i = 0; i < turns.Count; i++)
        {
            var t = turns[i];
            if (string.IsNullOrEmpty(t.Id) || !rows[i].SequenceEqual(new object?[]
                { t.Id, t.Ordinal, t.Offset, t.Status, t.EndOrdinal, t.EndOffset })) return false;
        }
        return true;
    }

    static bool CompleteContinuation(FileStream input, SegmentBase link, string home, string key, bool requireIndex)
    {
        long offset = input.Position, ordinal = link.Ordinal; // First record after the header is base + 1.
        var turns = new List<SegmentTurn>();
        using var reader = new StreamReader(input, new UTF8Encoding(false, true), false, 65536, true);
        bool inTurn = false, complete = false;
        while (reader.ReadLine() is string line)
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            long start = offset;
            ordinal++;
            offset += Encoding.UTF8.GetByteCount(line) + 1L;
            string? type = root.GetProperty("type").GetString();
            if (type == "session_meta") return false;
            if (type == "event_msg")
            {
                var p = root.GetProperty("payload");
                switch (p.GetProperty("type").GetString())
                {
                    case "task_started":
                        if (inTurn) requireIndex = true;
                        turns.Add(new(TurnId(p), ordinal, start));
                        inTurn = true;
                        break;
                    case "task_complete" or "turn_aborted" when inTurn:
                        if (turns[^1].Id != TurnId(p)) return false;
                        string status = p.GetProperty("type").GetString() == "turn_aborted" ? "interrupted" :
                            p.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null ? "failed" : "completed";
                        turns[^1] = turns[^1] with { Status = status, EndOrdinal = ordinal, EndOffset = offset };
                        inTurn = false;
                        complete = true;
                        break;
                    case "thread_settings_applied" or "thread_name_updated" or "token_count" or "item_completed": break;
                    case "task_complete" or "turn_aborted" or "thread_rolled_back": return false;
                    default: if (!inTurn) return false; break;
                }
            }
            else if (!inTurn) return false;
        }
        return complete && !inTurn && offset == input.Length &&
            (!requireIndex || IndexedContinuation(home, key, offset, ordinal + 1, turns));
    }
}
