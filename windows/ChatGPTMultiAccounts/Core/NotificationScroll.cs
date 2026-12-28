using System.Text.Json;

namespace ChatGPTMultiAccounts.Core;

// Accept the route shown by the issuing profile, never a UUID mentioned in
// another tab, the query string or a different workspace's saved selection.
internal sealed record NotificationScroll(Guid Thread, bool Cloud)
{
    internal static NotificationScroll? Target(DesktopNotice notice)
    {
        if (notice.Thread != null && notice.CloudThread != null) return null;
        return Guid.TryParseExact(notice.Thread ?? notice.CloudThread, "D", out var id) && id != Guid.Empty
            ? new(id, notice.CloudThread != null) : null;
    }

    internal bool Matches(string value)
    {
        try
        {
            using var doc = JsonDocument.Parse(value);
            var route = doc.RootElement;
            if (route.ValueKind == JsonValueKind.Object && !route.TryGetProperty("route", out route)) return false;
            if (route.ValueKind != JsonValueKind.String) return false;
            string path = route.GetString()!.Split('?', '#')[0].TrimEnd('/');
            string[] parts = path.Split('/');
            if (parts.Length < 3 || parts[0] != "" || !Guid.TryParseExact(parts[^1], "D", out var id) || id != Thread)
                return false;
            return Cloud ? parts is ["", "c", _] or ["", "g", { Length: > 0 }, "c", _]
                : parts is ["", "local", _];
        }
        catch (JsonException) { return false; }
    }

    internal bool IsSelected(string home)
    {
        var db = new FileInfo(Path.Combine(home, ".codex-global-state.sqlite"));
        if (!db.Exists || db.LinkTarget != null) return false;
        var rows = Sqlite.ReadOnly(db.FullName, "SELECT scope,value FROM settings WHERE key='desktop-last-route-v1' " +
            "AND scope LIKE 'electron-owner-atoms:%' AND length(value)<8192");
        if (rows is [[_, string only]]) return Matches(only);
        if (rows.Count == 0 || SignIn.Read(home) is not { UserId: string user, WorkspaceId: string workspace }) return false;
        var active = Sqlite.ReadOnly(db.FullName, "SELECT scope FROM settings WHERE key=" +
            Sqlite.Quote($"chatgpt-work-models-v1/{user}/{workspace}"));
        return active is [[string scope]] &&
            rows.Any(row => row is [string owner, string value] && owner == scope && Matches(value));
    }
}
