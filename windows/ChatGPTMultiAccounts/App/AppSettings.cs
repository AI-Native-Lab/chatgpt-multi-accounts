using System.Text.Json;
using Microsoft.Win32;

namespace ChatGPTMultiAccounts.App;

/// <summary>The app's own preferences, kept next to the accounts in settings.json.</summary>
public sealed class AppSettings
{
    /// <summary>Closing the window leaves the app running in the notification area.</summary>
    public bool KeepInTray { get; set; } = true;
    public bool AccountAlerts { get; set; } = true;
    public bool AlertPreviews { get; set; } = true;
    public bool AvatarThemeRing { get; set; }
    /// <summary>When Windows starts the app, it opens every signed-in account too.</summary>
    public bool OpenAllAtStartup { get; set; }
    /// <summary>Legacy shared folders. Users can only disable this option.</summary>
    public bool ShareCodexChats { get; set; }
    /// <summary>Sync local Codex chats and projects across profiles. Defaults to off.</summary>
    public bool SyncCodexChats { get; set; }
    public bool SyncArchives { get; set; }
    public bool SyncDeletions { get; set; }

    string path = "";

    public static AppSettings Load(string path)
    {
        AppSettings settings;
        try { settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new(); }
        catch { settings = new(); }
        if (!settings.SyncCodexChats || settings.ShareCodexChats)
            settings.SyncArchives = settings.SyncDeletions = false;
        settings.path = path;
        return settings;
    }

    public void Save()
    {
        try { SaveChecked(); }
        catch { }
    }

    public void SaveChecked() =>
        Core.Files.WriteAtomically(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "ChatGPT Multi-Accounts";

    /// <summary>Starts with Windows, in the notification area.</summary>
    public static bool StartWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --background");
            else key.DeleteValue(RunName, throwOnMissingValue: false);
        }
    }
}
