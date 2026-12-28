using System.Globalization;

namespace ChatGPTMultiAccounts.Core;

// Cloud replies have no local Codex turn. Match a live renderer update to a
// fresh catalog row from that exact process's profile, never to a local UUID.
internal sealed class CloudCompletionMonitor(DateTimeOffset started)
{
    const string Marker = " info [electron-message-handler] chatgpt_conversation_refetch_completed ";
    readonly Dictionary<(int Pid, string Chat), DateTimeOffset> pending = new();
    readonly Dictionary<(int Pid, string Chat), long> delivered = new();

    internal void Observe(string line, int pid, DateTimeOffset now)
    {
        if (line.Length <= 24 || !line.AsSpan(24).StartsWith(Marker, StringComparison.Ordinal) ||
            !DateTimeOffset.TryParseExact(line.AsSpan(0, 24), "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ||
            time < started || time < now.AddSeconds(-10) || time > now.AddSeconds(1)) return;

        // A background final answer can have statusBefore=idle. Reopening a
        // window also applies a snapshot, but with reason=missed_messages.
        var fields = line[(24 + Marker.Length)..].TrimEnd('\r').Split(' ');
        var id = fields.FirstOrDefault(x => x.StartsWith("conversationId=", StringComparison.Ordinal));
        if (id == null || !Guid.TryParseExact(id["conversationId=".Length..], "D", out var chat) ||
            !fields.Contains("reason=explicit_update") || !fields.Contains("currentNodeApplied=true") ||
            !fields.Contains("asyncStatus=null") || !fields.Contains("statusAfter=idle")) return;
        var key = (pid, chat.ToString("D"));
        if (time > pending.GetValueOrDefault(key)) pending[key] = time;
    }

    internal void Collect(List<DesktopNotice> notices, IReadOnlyDictionary<int, string>? homes,
        IReadOnlyDictionary<int, DateTimeOffset>? starts, DateTimeOffset now, bool previews)
    {
        if (homes == null || starts == null)
        {
            pending.Clear();
            return;
        }
        foreach (var key in delivered.Where(x => x.Value < now.AddMinutes(-2).ToUnixTimeMilliseconds()).Select(x => x.Key).ToArray())
            delivered.Remove(key);
        foreach (var (key, time) in pending.ToArray())
        {
            var (pid, chat) = key;
            if (time < now.AddSeconds(-20) || !starts.TryGetValue(pid, out var launch) || time < launch ||
                !homes.TryGetValue(pid, out var home))
            {
                pending.Remove(key);
                continue;
            }
            try
            {
                string dir = Path.Combine(home, "sqlite");
                var file = new FileInfo(Path.Combine(dir, "codex.db"));
                if (!file.Exists || file.LinkTarget != null || Junction.IsLink(dir)) continue;
                var rows = Sqlite.ReadOnly(file.FullName,
                    $"SELECT CAST(t.source_updated_at*1000 AS INTEGER),{(previews ? "substr(t.display_title,1,160)" : "NULL")} " +
                    "FROM local_thread_catalog t JOIN local_thread_catalog_hosts h ON h.host_id=t.host_id " +
                    $"WHERE t.thread_id={Sqlite.Quote(chat)} AND h.host_kind='chatgpt' AND t.source_kind='chatgpt' " +
                    "AND t.missing_candidate=0 AND t.chatgpt_async_status IS NULL LIMIT 2");
                // The catalog may commit a few polls after the renderer event.
                long at = time.ToUnixTimeMilliseconds();
                if (rows is not [[long stamp, var title]] || stamp < at - 30000 || stamp > at + 5000 ||
                    stamp <= delivered.GetValueOrDefault(key)) continue;
                pending.Remove(key);
                delivered[key] = stamp;
                notices.Add(new(pid, "cloud-complete", time) { CloudThread = chat, CloudTitle = title as string });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Retry a busy catalog without holding up another account.
            }
        }
    }
}
