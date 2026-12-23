using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChatGPTMultiAccounts.Core;

internal sealed record AlertContent(string Title, string Body, string? Surface = null, string? Ink = null)
{
    internal static (string? Thread, string? Turn) LocalIds(string identifier)
    {
        // IDs include authentication context. Extract only the local conversation
        // and turn UUIDs for the lifetime of the on-screen alert.
        int index = identifier.IndexOf('[');
        if (index >= 0)
        {
            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(identifier[index..]));
                using var doc = JsonDocument.ParseValue(ref reader);
                var a = doc.RootElement;
                if (a.ValueKind == JsonValueKind.Array && a.GetArrayLength() >= 5 &&
                    a[2].ValueKind == JsonValueKind.String && a[2].GetString() == "local" &&
                    a[3].ValueKind == JsonValueKind.String && a[3].TryGetGuid(out var thread))
                    return (thread.ToString("D"), a[4].ValueKind == JsonValueKind.String && a[4].TryGetGuid(out var turn)
                        ? turn.ToString("D") : null);
            }
            catch (JsonException) { }
        }
        return (null, null);
    }

    internal static (string? Surface, string? Ink) Colors(IEnumerable<string> lines, bool dark)
    {
        string section = "";
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            string s = line.Trim();
            if (s.StartsWith('[')) { section = s.Split('#')[0].Trim().Trim('[', ']'); continue; }
            if (!section.StartsWith("desktop", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = s.Split('=', 2);
            if (parts.Length != 2) continue;
            string name = section + "." + parts[0].Trim();
            string value = parts[1].Trim().Trim('"', '\'');
            if (name == "desktop.appearanceTheme" || Regex.IsMatch(value, "^#[0-9a-fA-F]{6}$")) values[name] = value;
        }
        dark = values.GetValueOrDefault("desktop.appearanceTheme") switch { "dark" => true, "light" => false, _ => dark };
        string theme = dark ? "desktop.appearanceDarkChromeTheme." : "desktop.appearanceLightChromeTheme.";
        return (values.GetValueOrDefault(theme + "surface"), values.GetValueOrDefault(theme + "ink"));
    }

    static string Short(string value, int limit)
    {
        var words = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return words.Length <= limit ? words : words[..(char.IsHighSurrogate(words[limit - 1]) ? limit - 1 : limit)] + "…";
    }

    internal static (string? Surface, string? Ink) ReadColors(string home, bool dark)
    {
        try
        {
            var config = new FileInfo(Path.Combine(home, "config.toml"));
            if (config.Exists && config.LinkTarget == null && config.Length <= 2 * 1024 * 1024)
                return Colors(File.ReadLines(config.FullName), dark);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return (null, null);
    }

    internal static AlertContent Read(string home, DesktopNotice notice, bool dark)
    {
        var (title, body) = notice.Kind switch
        {
            "test" => ("Test account alert", "Click to bring this account forward."),
            "permission" => ("Approval required", "Open ChatGPT to review the request."),
            "question" => ("Need your input", "Answer a question to proceed."),
            "turn-result-ready" => ("Result ready", "Open ChatGPT to view the result."),
            "cloud-complete" => (string.IsNullOrWhiteSpace(notice.CloudTitle) ? "Response ready" : Short(notice.CloudTitle, 140),
                "ChatGPT finished responding."),
            _ => ("Turn complete", "ChatGPT finished a turn.")
        };
        var (surface, ink) = ReadColors(home, dark);
        try
        {
            if (notice.Thread is string id && Guid.TryParseExact(id, "D", out _) &&
                SharedChats.NewestDatabase(home, "state") is string state && new FileInfo(state).LinkTarget == null)
            {
                var name = Sqlite.ReadOnly(state, $"SELECT name,rollout_path FROM threads WHERE id={Sqlite.Quote(id)} AND archived=0");
                if (name.FirstOrDefault() is [string label, _] && !string.IsNullOrWhiteSpace(label)) title = Short(label, 140);
                // Never infer an answer from another account, the most recent thread or an unfinished turn.
                if (name is [[_, string path]] && CompletionMonitor.HistoryKey(id, path) is string session &&
                    notice.Kind == "turn-complete" && notice.Turn is string turn &&
                    Guid.TryParseExact(turn, "D", out _) && SharedChats.NewestDatabase(home, "thread_history") is string history &&
                    new FileInfo(history).LinkTarget == null)
                {
                    var item = Sqlite.ReadOnly(history, "SELECT i.item_json FROM thread_items i JOIN thread_turns t ON " +
                        "i.thread_id=t.thread_id AND i.turn_id=t.turn_id AND i.item_id=t.final_agent_item_id " +
                        $"WHERE t.thread_id={Sqlite.Quote(session)} AND t.turn_id={Sqlite.Quote(turn)} AND t.status='completed' " +
                        "AND i.item_type='agentMessage' AND length(i.item_json)<1048576 LIMIT 1");
                    if (item.FirstOrDefault() is [string json])
                    {
                        using var msg = JsonDocument.Parse(json);
                        if (msg.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String &&
                            text.GetString() is string content && !string.IsNullOrWhiteSpace(content)) body = Short(content, 260);
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new(title, body, surface, ink);
    }
}
