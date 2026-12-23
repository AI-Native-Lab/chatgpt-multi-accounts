using System.Text.RegularExpressions;

namespace ChatGPTMultiAccounts.Core;

// ChatGPT may complete a turn without issuing a desktop notification. History
// is shared across accounts, so require evidence of execution in this profile's
// own runtime log before looking up the exact completed turn in its index.
internal sealed class CompletionMonitor(DateTimeOffset started)
{
    static readonly Regex Execution = new(
        @"^session_loop\{thread_id=(?<thread>[0-9a-f-]+)\}:submission_dispatch\{[^}]*\}:" +
        @"codex\.turn_input\{conversation\.id=(?<conversation>[0-9a-f-]+) turn\.id=""(?<turn>[0-9a-f-]+)""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    readonly Dictionary<(string Thread, string Turn), DateTimeOffset> delivered = new();
    DateTimeOffset nextScan;

    internal void Merge(List<DesktopNotice> notices, IReadOnlyDictionary<int, string> homes,
        IReadOnlyDictionary<int, DateTimeOffset> starts, DateTimeOffset now, bool enabled)
    {
        if (!enabled)
        {
            started = now;
            delivered.Clear();
            return;
        }
        // Prefer the normal notification. A delayed native event can still supply
        // the click callback, but should not display a second banner.
        notices.RemoveAll(n => n is { Kind: "turn-complete", Thread: string thread, Turn: string turn } &&
            !delivered.TryAdd((thread, turn), now));
        if (now < nextScan) return;
        nextScan = now.AddSeconds(1.5);
        foreach (var key in delivered.Where(p => p.Value < now.AddMinutes(-2)).Select(p => p.Key).ToArray())
            delivered.Remove(key);
        foreach (var (pid, home) in homes)
        {
            if (!starts.TryGetValue(pid, out var launch)) continue;
            try
            {
                var since = launch > started ? launch : started;
                // completed_at is in whole seconds. Exclude a partial second
                // at startup so a pre-launch completion cannot be replayed.
                long first = since.AddTicks(TimeSpan.TicksPerSecond - 1).ToUnixTimeSeconds();
                Scan(notices, pid, home, Math.Max(first, now.ToUnixTimeSeconds() - 30), now);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A busy or incompatible profile must not suppress the other accounts' alerts.
                System.Diagnostics.Debug.WriteLine(e.GetType().Name);
            }
        }
    }

    static string? Database(string home, string name) =>
        SharedChats.NewestDatabase(home, name) is string file && new FileInfo(file).LinkTarget == null ? file : null;

    void Scan(List<DesktopNotice> notices, int pid, string home, long since, DateTimeOffset now)
    {
        if (Database(home, "logs") is not string logs) return;
        // The timestamp index bounds the scan. Read only the execution prefix,
        // never the logged response body or tool arguments.
        var records = Sqlite.ReadOnly(logs, $"SELECT thread_id,substr(feedback_log_body,1,384) FROM logs WHERE ts BETWEEN {since} " +
            $"AND {now.ToUnixTimeSeconds()} AND target='codex_core::session::turn' AND thread_id IS NOT NULL ORDER BY ts DESC LIMIT 100");
        var checkedTurns = new HashSet<(string, string)>();
        foreach (var row in records)
        {
            if (row is not [string thread, string prefix] || !Guid.TryParseExact(thread, "D", out _)) continue;
            var m = Execution.Match(prefix);
            if (!m.Success || m.Groups["thread"].Value != thread || m.Groups["conversation"].Value != thread ||
                !Guid.TryParseExact(m.Groups["turn"].Value, "D", out var id)) continue;
            string turn = id.ToString("D");
            if (delivered.ContainsKey((thread, turn)) || !checkedTurns.Add((thread, turn))) continue;
            if (Database(home, "state") is not string state || Database(home, "thread_history") is not string history) return;
            var chat = Sqlite.ReadOnly(state, $"SELECT rollout_path FROM threads WHERE id={Sqlite.Quote(thread)} " +
                "AND archived=0 AND (source IS NULL OR substr(ltrim(source),1,1)<>'{')");
            if (chat is not [[string path]] || HistoryKey(thread, path) is not string session) continue;
            // Give the desktop log time to arrive. Only a successful turn with
            // a committed final answer qualifies, even after long-running work.
            var done = Sqlite.ReadOnly(history, "SELECT completed_at FROM thread_turns WHERE " +
                $"thread_id={Sqlite.Quote(session)} AND turn_id={Sqlite.Quote(turn)} AND status='completed' " +
                $"AND completed_at BETWEEN {since} AND {now.ToUnixTimeSeconds() - 2} AND final_agent_item_id IS NOT NULL");
            if (done is not [[long timestamp]]) continue;
            delivered[(thread, turn)] = now;
            notices.Add(new(pid, "turn-complete", DateTimeOffset.FromUnixTimeSeconds(timestamp)) { Thread = thread, Turn = turn });
        }
    }

    // A resumed conversation has a logical thread UUID and a separate physical
    // session UUID in thread_history. Clicks always use the logical UUID.
    internal static string? HistoryKey(string thread, string path)
    {
        string file = Path.GetFileName(path);
        if (file.EndsWith(".zst", StringComparison.Ordinal)) file = file[..^4];
        if (!file.EndsWith(".jsonl", StringComparison.Ordinal)) return null;
        string stem = file[..^6];
        if (stem.EndsWith("-" + thread, StringComparison.Ordinal)) return thread;
        if (stem.Length > 36 && stem[..^36].EndsWith("-" + thread + "_", StringComparison.Ordinal) &&
            Guid.TryParseExact(stem[^36..], "D", out var session)) return session.ToString("D");
        return null;
    }
}
