using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatGPTMultiAccounts.Core;

internal sealed record QuotaWindow(double Used, long? Reset)
{
    internal string Describe(long now)
    {
        if (Reset is long reset && reset <= now) return "awaiting refresh";
        string text = $"{Math.Clamp(100 - Used, 0, 100):0.#}%";
        if (Reset == null) return text;
        long mins = (Reset.Value - now + 59) / 60;
        string time = mins >= 1440 ? $"{mins / 1440}d {mins / 60 % 24}h {mins % 60}m" :
            mins >= 60 ? $"{mins / 60}h {mins % 60}m" : $"{mins}m";
        return $"{text} (resets in {time})";
    }
}

internal sealed record PlanUsage(string Workspace, string Label, QuotaWindow? Short, QuotaWindow? Week, long Checked)
{
    internal string Describe(long now, bool active)
    {
        var fields = new List<string> { Label };
        if (Short != null) fields.Add("5-hour " + Short.Describe(now));
        if (Week != null) fields.Add("Weekly " + Week.Describe(now));
        if (Short == null && Week == null) fields.Add(active ? "Limits unavailable" : "Switch workspace to load limits");
        // A workspace listed before its first reading has no timestamp.
        if (Checked > 0 && Checked <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            fields.Add("as of " + DateTimeOffset.FromUnixTimeSeconds(Checked).ToLocalTime().ToString("dd MMM HH:mm"));
        return string.Join("  •  ", fields);
    }
}

// Read only through the installed app server. Shared rollouts contain several
// users' quota snapshots and are never a source of account-specific usage.
internal static class UsageReader
{
    internal static string Hash(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
    internal static string Owner(SignIn login) => Hash(login.Email?.ToLowerInvariant() ?? login.UserId ?? "");
    internal static string Current(SignIn login) => Hash(login.WorkspaceId ?? "");
    static string Cache(Layout layout, string profile, SignIn login) =>
        Path.Combine(layout.Home, "usage", Hash(profile + "/" + Owner(login)) + ".json");

    public static List<PlanUsage> Cached(Layout layout, string profile, SignIn login)
    {
        try
        {
            string file = Cache(layout, profile, login);
            if (File.Exists(file) && new FileInfo(file).Length <= 65536)
                return JsonSerializer.Deserialize<List<PlanUsage>>(File.ReadAllText(file)) ?? new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    internal static List<PlanUsage> Parse(SignIn login, JsonNode sessions, JsonNode usage, List<PlanUsage> old, long now)
    {
        string? id = login.WorkspaceId;
        if (string.IsNullOrEmpty(id) || usage["accountId"]?.ToString() is string account && account != id)
            throw new InvalidDataException("Workspace changed.");
        var selected = (sessions["sessions"] as JsonArray)?.FirstOrDefault(s => s?["isActive"]?.GetValue<bool>() == true);
        if (selected?["selectedWorkspaceAccountId"]?.ToString() is string selection && selection != id)
            throw new InvalidDataException("Workspace changed.");
        var limits = usage["rateLimitsByLimitId"]?["codex"] ?? usage["rateLimits"];
        if (limits == null) throw new InvalidDataException("No quota response.");
        QuotaWindow? Window(int duration)
        {
            foreach (var w in new[] { limits["primary"], limits["secondary"] })
                if (w?["windowDurationMins"]?.GetValue<int>() == duration && w["usedPercent"]?.GetValue<double>() is double used
                    && used >= 0 && used <= 100) return new(used, w["resetsAt"]?.GetValue<long>());
            return null;
        }
        string label = limits["planType"]?.ToString() is { Length: > 0 } plan
            ? char.ToUpperInvariant(plan[0]) + plan[1..] : login.PlanName ?? "ChatGPT";
        var rows = new List<PlanUsage> { new(Current(login), label, Window(300), Window(10080), now) };
        if (selected?["workspaces"] is JsonArray workspaces && workspaces.Count > 0)
        {
            foreach (var ws in workspaces)
            {
                if (ws?["accountId"]?.ToString() is not string wid || wid == id || ws["isDeactivated"]?.GetValue<bool>() == true) continue;
                string hash = Hash(wid);
                if (rows.Any(r => r.Workspace == hash)) continue;
                string kind = ws["kind"]?.ToString() == "personal" ? "Personal" : "Workspace";
                rows.Add(old.Find(r => r.Workspace == hash) ?? new(hash, kind, null, null, 0));
            }
        }
        else rows.AddRange(old.Where(r => r.Workspace != Current(login)));
        return rows;
    }

    static string? BundledServer()
    {
        string store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps") + "\\";
        foreach (var process in Process.GetProcessesByName("ChatGPT"))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is not string exe || !exe.StartsWith(store + "OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)
                        || !exe.EndsWith(@"__2p2nqsd0c76g0\app\ChatGPT.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    string path = Path.Combine(Path.GetDirectoryName(exe)!, "resources", "codex.exe");
                    if (File.Exists(path)) return path;
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
        return null;
    }

    public static async Task<List<PlanUsage>> Read(Layout layout, string profile, string home, SignIn login,
        CancellationToken stop, Action<List<PlanUsage>>? onLimits = null)
    {
        var old = Cached(layout, profile, login);
        if (login.Mode != "chatgpt" || login.Identity == null || string.IsNullOrEmpty(login.WorkspaceId) || BundledServer() is not string exe)
            throw new IOException("ChatGPT is not ready to supply limits.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(28));
        var token = timeout.Token;
        var start = new ProcessStartInfo(exe)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        foreach (var k in start.Environment.Keys.Where(k => k.StartsWith("CODEX_") || k.StartsWith("CMA_") || k.StartsWith("ELECTRON_")).ToArray())
            start.Environment.Remove(k);
        start.Environment["CODEX_HOME"] = home;
        foreach (string arg in new[] { "app-server", "--listen", "stdio://", "-c", "analytics.enabled=false" }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new IOException("App server unavailable.");
        child.BeginErrorReadLine();
        try
        {
            async Task<JsonNode> Call(int id, string method, object parameters)
            {
                await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { method, id, @params = parameters }));
                while (await child.StandardOutput.ReadLineAsync(token) is string line)
                {
                    var msg = JsonNode.Parse(line);
                    if (msg?["id"]?.ToString() == id.ToString() && msg["method"] == null)
                        return msg["result"] ?? throw new IOException("App server could not read limits.");
                }
                throw new EndOfStreamException();
            }
            await Call(1, "initialize", new { clientInfo = new { name = "multi_accounts", version = "0.1.1" }, capabilities = new { experimentalApi = true } });
            await child.StandardInput.WriteLineAsync("{\"method\":\"initialized\",\"params\":{}}");
            var limits = await Call(2, "account/rateLimits/read", new { excludeResetCreditDetails = true });
            long checkedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string file = Cache(layout, profile, login);
            void Save(List<PlanUsage> rows)
            {
                token.ThrowIfCancellationRequested();
                if (SignIn.Read(home)?.Identity != login.Identity) throw new IOException("Account changed during the limit request.");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                Files.WriteAtomically(file, JsonSerializer.Serialize(rows));
            }
            // A user can switch back as soon as the percentages appear. Keep a
            // verified reading even if that switch cancels workspace discovery.
            List<PlanUsage>? early = null;
            if (limits["accountId"]?.ToString() == login.WorkspaceId)
            {
                early = Parse(login, new JsonObject(), limits, old, checkedAt);
                Save(early);
                onLimits?.Invoke(early);
            }
            JsonNode sessions;
            try { sessions = await Call(3, "accountSession/list", new { refreshWorkspaceMetadata = true }); }
            catch (IOException) { sessions = new JsonObject(); }
            token.ThrowIfCancellationRequested();
            if (SignIn.Read(home)?.Identity != login.Identity) throw new IOException("Account changed during the limit request.");
            var results = Parse(login, sessions, limits, old, checkedAt);
            if (early == null || !results.SequenceEqual(early)) Save(results);
            return results;
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(2000)) child.Kill();
        }
    }
}
