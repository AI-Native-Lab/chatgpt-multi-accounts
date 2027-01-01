using System.Text.Json;

namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    internal static bool CanSyncLive(Window window) => Live.Supported(window);

    // Codex owns a writer lock for every loaded thread. Take the same nonblocking
    // byte-range lock while publishing a replica. A file's mere existence is not ownership.
    // https://github.com/openai/codex/blob/main/codex-rs/rollout/src/writer_lock.rs
    static class Live
    {
        const string LockDirectory = "thread-writer-locks";
        const string Coordination = ".coordination.lock";
        public static bool Supported(Window w)
        {
            string dir = Path.Combine(w.Home, LockDirectory);
            string file = Path.Combine(dir, Coordination);
            return File.Exists(file) && new DirectoryInfo(w.Home).LinkTarget == null &&
                new DirectoryInfo(dir).LinkTarget == null && new FileInfo(file).LinkTarget == null;
        }

        public static FileStream? TryLock(string path, bool create)
        {
            FileStream? file = null;
            try
            {
                if (new FileInfo(path).LinkTarget != null) return null;
                file = new FileStream(path, create ? FileMode.OpenOrCreate : FileMode.Open,
                    FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                file.Lock(0, 1);
                return file;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                file?.Dispose();
                return null;
            }
        }

        static bool ValidId(string id) => id.Length is > 0 and <= 100 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

        public static void WatchRelease(Window w, string id, Report report)
        {
            if (!ValidId(id)) return;
            string path = Path.Combine(w.Home, LockDirectory, id + ".lock");
            if (File.Exists(path)) report.BusyLocks[path] = w;
        }

        public static FileStream? Acquire(Window w, string id)
        {
            if (!ValidId(id)) return null;
            string dir = Path.Combine(w.Home, LockDirectory);
            using var coordination = TryLock(Path.Combine(dir, Coordination), false);
            return coordination == null ? null : TryLock(Path.Combine(dir, id + ".lock"), true);
        }

        public static bool Busy(Window window, string id)
        {
            if (!File.Exists(Path.Combine(window.Home, LockDirectory, id + ".lock"))) return false;
            using var probe = Acquire(window, id);
            return probe == null;
        }

        // A loaded source can stay locked long after the last reply. Full publication
        // requires a complete turn. Indexed partial turns use a separate bounded path.
        public static bool Ready(Window source, Chat chat, string path)
        {
            if (source.Closed) return true;
            if (!Supported(source)) return false;
            if (!Busy(source, chat.Id)) return true;
            if (!SharedChats.IsPlainChat(path)) return false;
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long length = input.Length;
                if (length == 0) return false;
                // Large command receipts can follow task_complete long after an
                // answer. Only expand the read when all complete records in the
                // previous block were harmless or the last record spans the block.
                for (int capacity = 128 * 1024; capacity <= 8 * 1024 * 1024; capacity *= 4)
                {
                    byte[] tail = new byte[Math.Min(length, capacity)];
                    input.Position = length - tail.Length;
                    input.ReadExactly(tail);
                    if (input.Length != length || tail[^1] != '\n') return false;
                    int end = tail.Length - 1;
                    while (end > 0)
                    {
                        int start = tail.AsSpan(0, end).LastIndexOf((byte)'\n') + 1;
                        if (start == 0 && length > tail.Length) break;
                        if (start == end) { end--; continue; }
                        using var line = JsonDocument.Parse(tail.AsMemory(start, end - start));
                        if (!line.RootElement.TryGetProperty("type", out var type) || type.GetString() != "event_msg") return false;
                        string? kind = line.RootElement.GetProperty("payload").GetProperty("type").GetString();
                        if (kind is "task_complete" or "turn_aborted") return input.Length == length;
                        if (kind is not ("token_count" or "thread_settings_applied" or "thread_name_updated" or "item_completed")) return false;
                        end = start - 1;
                    }
                    if (tail.Length == length) break;
                }
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or KeyNotFoundException) { }
            return false;
        }

        // Check the snapshot again inside BEGIN IMMEDIATE. Even a change made without
        // a writer lock between the read and the commit must cause the batch to roll back.
        public static string Guard(Data d, Chat? c, string id, bool metadataOnly = false)
        {
            if (!d.Window.Live) return "";
            string where = $"id = {Sqlite.Quote(id)}";
            if (c != null)
            {
                if (!metadataOnly) where += $" AND rollout_path = {Sqlite.Quote(c.Listed)}";
                if (d.ThreadColumns.Contains("name")) where += $" AND name IS {Sqlite.Quote(c.Name)}";
                if (d.ThreadColumns.Contains("title")) where += $" AND title IS {Sqlite.Quote(c.Title)}";
                if (d.ThreadColumns.Contains("is_pinned")) where += $" AND is_pinned = {(c.Pinned ? 1 : 0)}";
                if (d.ThreadColumns.Contains("project_id")) where += $" AND project_id IS {Sqlite.Quote(c.ProjectId)}";
                if (d.ThreadColumns.Contains("thread_section_id")) where += $" AND thread_section_id IS {Sqlite.Quote(c.SectionId)}";
                if (d.ThreadColumns.Contains("section_position")) where += $" AND section_position IS {c.Position?.ToString() ?? "NULL"}";
                if (!metadataOnly && d.ThreadColumns.Contains("archived")) where += $" AND archived = {(c.Archived ? 1 : 0)}";
                if (d.ThreadColumns.Contains("updated_at_ms") && d.ThreadColumns.Contains("updated_at"))
                    where += $" AND COALESCE(updated_at_ms, updated_at * 1000, 0) = {c.Updated}";
            }
            return "CREATE TEMP TABLE IF NOT EXISTS cma_guard(ok INTEGER CHECK(ok=1));"
                + $"INSERT INTO temp.cma_guard VALUES ({(c == null ? "NOT " : "")}EXISTS(SELECT 1 FROM main.threads WHERE {where}));";
        }
    }

    sealed class Writers(Window window, Report report) : IDisposable
    {
        readonly Dictionary<string, FileStream> guards = new();
        public bool Take(string id, bool retry = true)
        {
            if (!window.Live || guards.ContainsKey(id)) return true;
            if (Live.Acquire(window, id) is not { } guard)
            {
                Live.WatchRelease(window, id, report);
                if (retry) report.Deferred++;
                return false;
            }
            guards.Add(id, guard);
            return true;
        }

        public void Dispose()
        {
            foreach (var guard in guards.Values) guard.Dispose();
        }
    }
}
