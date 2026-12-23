using System.Text;
using System.Text.Json;

namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    // A settings record can be larger than an entire short turn. Inspect the last line before
    // discarding a continuation based on length or time. This is only a cheap candidate check.
    static bool EndsInResumeSettings(string file)
    {
        if (!SharedChats.IsPlainChat(file)) return false;
        using var input = OpenContent(file);
        byte[] tail = new byte[Math.Min(input.Length, 128 * 1024)];
        if (tail.Length == 0) return false;
        input.Position = input.Length - tail.Length;
        input.ReadExactly(tail);
        if (tail[^1] != '\n') return false;
        var records = tail.AsSpan(0, tail.Length - 1);
        return records[(records.LastIndexOf((byte)'\n') + 1)..].IndexOf("\"thread_settings_applied\""u8) >= 0;
    }

    // Resuming an idle chat can append a different thread_settings_applied event in each profile.
    // Keep the receiver's own settings. Never relax the byte checks used by backups, deletion or undo.
    static bool TryResumedTurn(string id, string source, string target, bool older,
        out (long Offset, long SourceSize, long TargetSize) tail)
    {
        tail = default;
        if (!SharedChats.IsPlainChat(source) || !SharedChats.IsPlainChat(target)) return false;
        using var a = OpenContent(source);
        using var b = OpenContent(target);
        long sourceSize = a.Length, targetSize = b.Length;
        var utf8 = new UTF8Encoding(false, true);
        using var left = new StreamReader(a, utf8, false);
        using var right = new StreamReader(b, utf8, false);
        bool skipped = false;

        bool Matches(string line, string kind)
        {
            if (!line.Contains(kind, StringComparison.Ordinal)) return false;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)
                || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return false;
            bool SameId(string field) => payload.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String && value.ValueEquals(id);
            if (kind == "session_meta") return type.ValueEquals(kind) && SameId("id");
            if (!type.ValueEquals("event_msg") || !payload.TryGetProperty("type", out var evt) || !evt.ValueEquals(kind)) return false;
            return kind != "thread_settings_applied" || (SameId("thread_id")
                && payload.TryGetProperty("thread_settings", out var settings) && settings.ValueKind == JsonValueKind.Object);
        }

        string? Next(StreamReader reader, ref long position, out long start)
        {
            while (true)
            {
                start = position;
                string? line = reader.ReadLine();
                if (line == null) return null;
                position += utf8.GetByteCount(line) + 1L;
                if (!Matches(line, "thread_settings_applied")) return line;
                skipped = true;
            }
        }

        try
        {
            long x = 0, y = 0;
            string? last = null;
            while (true)
            {
                var from = Next(left, ref x, out long start);
                long before = y;
                var own = Next(right, ref y, out _);
                if (own == null || from == null)
                {
                    if (!skipped || last == null) return false;
                    if (from == null) return true; // No new messages to deliver.
                    // Opening a replica can give it a later timestamp than the actual answer.
                    // Only accept an older source if the receiver ends in settings alone.
                    if (older && before == y) return false;
                    bool Ended(string line) => Matches(line, "task_complete") || Matches(line, "turn_aborted");
                    if (!Ended(last) || !Matches(from, "task_started")) return false;
                    last = from;
                    while (Next(left, ref x, out _) is string line) last = line;
                    // Accept only whole, stable UTF-8/LF records at a completed turn boundary.
                    if (x != sourceSize || y != targetSize || a.Length != x || b.Length != y || !Ended(last)) return false;
                    tail = (start, x, y);
                    return true;
                }
                if (from != own || last == null && !Matches(from, "session_meta")) return false;
                last = from;
            }
        }
        catch (Exception e) when (e is JsonException or DecoderFallbackException or InvalidOperationException) { return false; }
    }
}
