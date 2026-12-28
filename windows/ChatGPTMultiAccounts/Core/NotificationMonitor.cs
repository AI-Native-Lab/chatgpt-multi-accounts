using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ChatGPTMultiAccounts.Core;

internal sealed record DesktopNotice(int Pid, string? Kind, DateTimeOffset Time)
{
    internal string? Thread { get; init; }
    internal string? Turn { get; init; }
    internal string? CloudThread { get; init; }
    internal string? CloudTitle { get; init; }
}

// A Windows toast can activate a different browser process from its sender.
// Join only complete desktop log records on a short-lived digest of the notification ID.
internal sealed class NotificationMonitor
{
    static readonly Regex FileName = new(@"^codex-desktop-[0-9a-fA-F-]{36}-(\d+)-t0-i\d+-\d{6}-\d+\.log$");
    static readonly Regex Show = new(
        @"^(?<time>\S+) info \[desktop-notifications\] show notification actionCount=\d+ kind=(?<kind>permission|question|turn-complete|turn-result-ready) notificationId=(?<id>\S+)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex Open = new(
        @"^(?<time>\S+) info \[desktop-notifications\] (?:notification click open|(?:emit|notification) action actionId=\S+ actionType=open) notificationId=(?<id>\S+)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    readonly Dictionary<string, long> offsets = new();
    // Permission IDs can be opaque. Only accept the sender's immediately preceding
    // local thread record, followed by the forwarding record with this exact ID.
    static readonly Regex PermissionThread = new(
        @"^\S+ info \[electron-message-handler\] \[desktop-notifications\] show notification conversationId=(\S+) kind=permission rendererWebContentsId=",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    const string ForwardPermission = " info [notifications-service] [desktop-notifications] forward show kind=permission notificationId=";
    readonly Dictionary<string, (DateTimeOffset At, Guid Thread, string? Digest)> permissions = new();
    readonly Dictionary<string, DateTimeOffset> seen = new();
    readonly Dictionary<string, (int Pid, DateTimeOffset Time, string? Thread)> origins = new();
    readonly DateTimeOffset started;
    readonly CloudCompletionMonitor cloud;
    readonly string[] roots;
    readonly Dictionary<string, int> paths = new();
    DateTimeOffset refresh, lastOpen;
    (int Pid, DateTimeOffset Start) checkedLaunch;

    // Some releases emit no Electron click callback on Windows. The process
    // and Windows tracking ID must independently identify the same activation.
    internal DesktopNotice? Recover(int foreground, IReadOnlyDictionary<int, DateTimeOffset> sources,
        DateTimeOffset now, Func<int, DateTimeOffset, bool> systemLaunch, Func<DateTimeOffset, DateTimeOffset?> delivery)
    {
        if (!sources.TryGetValue(foreground, out var launch) || launch < started ||
            now < launch.AddSeconds(1) || now > launch.AddSeconds(8) || checkedLaunch == (foreground, launch) ||
            Math.Abs((lastOpen - launch).TotalSeconds) < 2) return null;
        checkedLaunch = (foreground, launch);
        if (!systemLaunch(foreground, launch) || delivery(launch) is not DateTimeOffset sent) return null;
        var near = origins.Where(x => Math.Abs((x.Value.Time - sent).TotalMilliseconds) <= 200).ToList();
        if (near.Count != 1) return null;
        var (key, (pid, shown, thread)) = near[0];
        if (pid == foreground || pid <= 0 || !sources.TryGetValue(pid, out var since) ||
            shown < since || !seen.TryAdd("open/" + key, now)) return null;
        lastOpen = launch;
        return new(pid, null, launch) { Thread = thread };
    }

    public NotificationMonitor(DateTimeOffset started, params string[] roots)
    {
        this.started = started;
        cloud = new(started);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        this.roots = roots.Length > 0 ? roots :
        [
            Path.Combine(local, "Packages", "OpenAI.Codex_2p2nqsd0c76g0", "LocalCache", "Local", "Codex", "Logs"),
            Path.Combine(local, "Codex", "Logs")
        ];
    }

    public List<DesktopNotice> Read(HashSet<int> pids, DateTimeOffset now,
        IReadOnlyDictionary<int, DateTimeOffset>? processStarts = null,
        IReadOnlyDictionary<int, string>? homes = null, bool previews = false)
    {
        var entries = new List<(DesktopNotice Notice, string Key)>();
        var notices = new List<DesktopNotice>();
        if (now >= refresh)
        {
            refresh = now.AddSeconds(3);
            paths.Clear();
            foreach (string key in origins.Where(x => x.Value.Time < now.AddMinutes(-60)).Select(x => x.Key).ToArray())
                origins.Remove(key);
            foreach (var root in roots)
            foreach (var day in new[] { now.Date, now.UtcDateTime.Date, now.Date.AddDays(-1) }.Distinct())
            {
                string dir = Path.Combine(root, day.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture).Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (string path in Directory.EnumerateFiles(dir, "codex-desktop-*-t0-*.log"))
                    {
                        var match = FileName.Match(Path.GetFileName(path));
                        if (match.Success && int.TryParse(match.Groups[1].Value, out int pid) && pids.Contains(pid)
                            && new FileInfo(path).LinkTarget == null) paths[path] = pid;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            foreach (string key in offsets.Keys.Except(paths.Keys).ToArray()) offsets.Remove(key);
            foreach (string key in seen.Where(x => x.Value < now.AddSeconds(-20)).Select(x => x.Key).ToArray()) seen.Remove(key);
        }
        foreach (var (path, pid) in paths)
        {
            if (!pids.Contains(pid)) continue;
            try
            {
                long offset = offsets.GetValueOrDefault(path);
                long size = new FileInfo(path).Length;
                if (size == offset) continue;
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (offset > size) offset = 0;
                long start = Math.Max(offset, size - 128 * 1024);
                input.Position = start;
                byte[] bytes = new byte[size - start];
                input.ReadExactly(bytes);
                int end = Array.LastIndexOf(bytes, (byte)'\n') + 1;
                offsets[path] = start + end;
                foreach (string raw in Encoding.UTF8.GetString(bytes, 0, end).Split('\n').Skip(start > offset ? 1 : 0))
                {
                    if (raw.Length > 4096) continue;
                    if (homes != null && homes.ContainsKey(pid)) cloud.Observe(raw, pid, now);
                    if (!raw.Contains("[desktop-notifications] ", StringComparison.Ordinal)) continue;
                    string line = raw.TrimEnd('\r');
                    bool hasRequest = permissions.Remove(path, out var request);
                    if (PermissionThread.Match(line) is { Success: true } pending &&
                        Guid.TryParseExact(pending.Groups[1].Value, "D", out var local) &&
                        DateTimeOffset.TryParse(line[..24], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                    {
                        permissions[path] = (at, local, null);
                        continue;
                    }
                    if (hasRequest && request.Digest == null && line.Length > 24 &&
                        line.AsSpan(24).StartsWith(ForwardPermission, StringComparison.Ordinal))
                    {
                        string forwarded = line[(24 + ForwardPermission.Length)..];
                        permissions[path] = (request.At, request.Thread, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(forwarded))));
                        continue;
                    }
                    var m = Show.Match(line);
                    if (!m.Success) m = Open.Match(line);
                    if (!m.Success || !DateTimeOffset.TryParseExact(m.Groups["time"].Value, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
                        || time < now.AddMinutes(-60) || time > now.AddSeconds(1)
                        || (processStarts != null && time < processStarts.GetValueOrDefault(pid))) continue;
                    string? kind = m.Groups["kind"].Success ? m.Groups["kind"].Value : null;
                    string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(m.Groups["id"].Value)));
                    var ids = AlertContent.LocalIds(m.Groups["id"].Value);
                    if (kind == "permission" && ids.Thread == null && hasRequest && request.Digest == key &&
                        time >= request.At && time - request.At < TimeSpan.FromMilliseconds(250)) ids.Thread = request.Thread.ToString("D");
                    entries.Add((new DesktopNotice(pid, kind, time) { Thread = ids.Thread, Turn = ids.Turn }, key));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        // A callback may be in a file enumerated before its sender. Process each batch
        // in event order, resolving simultaneous sends before a click. Never replay old clicks.
        foreach (var (notice, key) in entries.OrderBy(x => x.Notice.Time).ThenBy(x => x.Notice.Kind == null))
        {
            var (pid, kind, time) = notice;
            bool fresh = time >= started && time >= now.AddSeconds(-10);
            if (kind != null)
            {
                if (origins.TryGetValue(key, out var prev) && prev.Pid != pid)
                    origins[key] = (0, time, null); // ambiguous, including after an issuer closes
                else origins[key] = (pid, time, notice.Thread);
                if (fresh && seen.TryAdd($"show/{pid}/{key}/{time.Ticks}", time)) notices.Add(notice);
                continue;
            }
            if (!fresh || !seen.TryAdd("open/" + key, time)) continue;
            lastOpen = time;
            if (origins.TryGetValue(key, out var sender))
            {
                if (!pids.Contains(sender.Pid) || sender.Pid <= 0 || time < sender.Time ||
                    (processStarts != null && sender.Time < processStarts.GetValueOrDefault(sender.Pid))) continue;
                pid = sender.Pid;
            }
            // With a rotated log the native callback is the only explicit evidence available.
            notices.Add(notice with { Pid = pid, Thread = sender.Thread ?? notice.Thread });
        }
        cloud.Collect(notices, homes, processStarts, now, previews);
        return notices;
    }
}
