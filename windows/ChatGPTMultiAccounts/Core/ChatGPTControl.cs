using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ChatGPTMultiAccounts.Core;

/// <summary>Everything the account manager needs from the running system. Tests swap in a pretend ChatGPT.</summary>
public interface IChatGPTControl
{
    bool Installed { get; }
    /// <summary>The main ChatGPT: the copy running on ChatGPT's own folders.</summary>
    int? MainPid();
    /// <summary>The copy of ChatGPT running on an account's window data folder, if one runs.</summary>
    int? PidUsing(string dataFolder);
    /// <summary>Check again before changing local sessions. A null folder denotes the main ChatGPT.</summary>
    bool ClosedForSync(string? folder) => (folder == null ? MainPid() : PidUsing(folder)) == null;
    /// <summary>Whether any copy of ChatGPT runs, the main one or an account's.</summary>
    bool AnyInstanceRunning();
    /// <summary>Asks one copy of ChatGPT to quit, as Windows does when it signs out, and waits until it and its
    /// helpers have. False when it is still running after <paramref name="timeout"/>. Never force-quits.</summary>
    bool Quit(int pid, TimeSpan timeout);
    /// <summary>Starts the main ChatGPT, or brings it forward when it runs.</summary>
    void LaunchMain(bool newChat = false);
    /// <summary>Starts another copy of ChatGPT on an account's folders, or brings that copy forward when it runs.</summary>
    void LaunchAccount(string codexHome, string dataFolder, bool newChat = false);
    /// <summary>Raises an interactive window. False means the profile launcher must ask ChatGPT to reopen it.</summary>
    bool BringForward(int pid);
    bool NavigateLocal(int pid, string home, string? folder, Guid thread) => false;
    bool OwnsProcess(int pid, string? folder) => (folder == null ? MainPid() : PidUsing(folder)) == pid;
}

/// <summary>The real ChatGPT on this PC.
///
/// ChatGPT takes a single-instance lock in its window data folder. It runs on other folders when told so with
/// <c>CODEX_HOME</c>, <c>CODEX_ELECTRON_USER_DATA_PATH</c> and Chromium's <c>--user-data-dir</c>, so the main
/// ChatGPT is the copy started without <c>--user-data-dir</c>, and an account's copy is the one whose switch names
/// that account's folder.</summary>
public sealed class SystemChatGPTControl : IChatGPTControl
{
    readonly Layout layout;
    readonly string mainData;

    public SystemChatGPTControl(Layout layout)
    {
        this.layout = layout;
        mainData = Files.Normalize(layout.MainData);
    }

    public bool Installed => layout.Launcher != null && File.Exists(layout.Launcher);

    sealed record ChatGPTProcess(int Pid, string? DataFolder, bool IsHelper, DateTimeOffset Started, int Parent, bool BareLaunch)
    {
        public bool IsMainIn(string mainData) => DataFolder == null || DataFolder.Equals(mainData, StringComparison.OrdinalIgnoreCase);
    }

    // Quoted as a whole ("--user-data-dir=C:\a b"), quoted after the = (--user-data-dir="C:\a b"), or plain.
    static readonly Regex[] DataDirArgs =
    {
        new(@"""--user-data-dir=([^""]+)""", RegexOptions.Compiled),
        new(@"--user-data-dir=""([^""]+)""", RegexOptions.Compiled),
        new(@"--user-data-dir=(\S+)", RegexOptions.Compiled),
    };

    public static string? DataFolderIn(string commandLine)
    {
        foreach (var regex in DataDirArgs)
            if (regex.Match(commandLine) is { Success: true } m) return m.Groups[1].Value;
        return null;
    }

    // Reading every process's command line takes a moment; answers within half a second are reused.
    List<ChatGPTProcess>? cache;
    DateTime cachedAt;
    readonly object gate = new();

    List<ChatGPTProcess> Processes(bool fresh = false)
    {
        lock (gate)
        {
            if (!fresh && cache != null && DateTime.UtcNow - cachedAt < TimeSpan.FromMilliseconds(500)) return cache;
            var list = new List<ChatGPTProcess>();
            using var searcher = new ManagementObjectSearcher(
                $"SELECT ProcessId, ParentProcessId, CreationDate, ExecutablePath, CommandLine FROM Win32_Process WHERE Name = '{ChatGPTApp.Executable}'");
            foreach (ManagementObject p in searcher.Get())
            {
                using (p)
                {
                    string exe = p["ExecutablePath"] as string ?? "";
                    string cmd = p["CommandLine"] as string ?? "";
                    // Only the ChatGPT app that includes Codex (the older ChatGPT app has another package).
                    if (!exe.Contains($@"\{ChatGPTApp.PackageName}_", StringComparison.OrdinalIgnoreCase)) continue;
                    string? raw = DataFolderIn(cmd);
                    list.Add(new ChatGPTProcess(Convert.ToInt32(p["ProcessId"]), raw == null ? null : Files.Normalize(raw),
                        cmd.Contains("--type=", StringComparison.Ordinal),
                        p["CreationDate"] is string date ? ManagementDateTimeConverter.ToDateTime(date) : DateTimeOffset.MinValue,
                        Convert.ToInt32(p["ParentProcessId"]), cmd.Trim().Trim('"').Equals(exe, StringComparison.OrdinalIgnoreCase)));
                }
            }
            cache = list;
            cachedAt = DateTime.UtcNow;
            return list;
        }
    }

    public int? MainPid() => Processes().Where(p => !p.IsHelper && p.IsMainIn(mainData)).MinBy(p => p.Started)?.Pid;

    // chatgpt-desktop.exe and a packaged toast activation can both be running on
    // the default profile. Keep the extra browser visible to the notification reader.
    internal Dictionary<int, DateTimeOffset> NoticeSources(HashSet<int> managed) =>
        Processes().Where(p => !p.IsHelper && (managed.Contains(p.Pid) || p.IsMainIn(mainData)))
            .ToDictionary(p => p.Pid, p => p.Started);

    internal DefaultActivation IdentifyDefault(int pid, DateTimeOffset clicked, bool requireBareLaunch = false)
    {
        var p = Processes(fresh: true).Find(x => x.Pid == pid && !x.IsHelper && x.IsMainIn(mainData));
        if (p == null || (requireBareLaunch && !p.BareLaunch)) return DefaultActivation.Other;
        if (p.Started < clicked.AddSeconds(-1)) return DefaultActivation.Existing;
        if (p.Started > clicked.AddSeconds(2) || p.Parent <= 0) return DefaultActivation.Other;
        // A newly started default browser only qualifies if Windows' notification
        // service actually launched it. An ordinary manual start never qualifies.
        using var search = new ManagementObjectSearcher(
            $"SELECT Name FROM Win32_Service WHERE ProcessId = {p.Parent} AND Name LIKE 'WpnUserService%'");
        using var services = search.Get();
        return services.Count > 0 ? DefaultActivation.SystemToast : DefaultActivation.Other;
    }

    public int? PidUsing(string dataFolder)
    {
        string folder = Files.Normalize(dataFolder);
        if (folder.Equals(mainData, StringComparison.OrdinalIgnoreCase)) return MainPid();
        return Processes().FirstOrDefault(p => !p.IsHelper && folder.Equals(p.DataFolder, StringComparison.OrdinalIgnoreCase))?.Pid;
    }

    public bool AnyInstanceRunning() => Processes().Count > 0;

    public bool ClosedForSync(string? folder)
    {
        string? normalized = folder == null ? null : Files.Normalize(folder);
        return !Processes(fresh: true).Any(p => normalized == null ? p.IsMainIn(mainData)
            : normalized.Equals(p.DataFolder, StringComparison.OrdinalIgnoreCase));
    }

    public bool Quit(int pid, TimeSpan timeout)
    {
        var processes = Processes(fresh: true);
        var target = processes.FirstOrDefault(p => p.Pid == pid && !p.IsHelper);
        if (target == null) return true;
        bool isMain = target.IsMainIn(mainData);
        bool SameProfile(ChatGPTProcess p) => isMain ? p.IsMainIn(mainData)
            : target.DataFolder!.Equals(p.DataFolder, StringComparison.OrdinalIgnoreCase);
        // Chromium quits like File > Exit when Windows says the session ends for this app. Closing the window would
        // only hide ChatGPT in the notification area. A Windows toast can have
        // started a second browser for the same profile. Include only the ones
        // present when Close was requested, never a later replacement process.
        var windows = processes.Where(p => !p.IsHelper && SameProfile(p))
            .SelectMany(p => Native.TopLevelWindows(p.Pid))
            .Where(h => Native.ClassName(h) == "Chrome_WidgetWin_1").ToList();
        if (windows.Count == 0) return false;
        foreach (var h in windows)
            Native.SendMessageTimeout(h, Native.WM_QUERYENDSESSION, IntPtr.Zero, (IntPtr)Native.ENDSESSION_CLOSEAPP, Native.SMTO_ABORTIFHUNG, 5000, out _);
        foreach (var h in windows)
            Native.SendMessageTimeout(h, Native.WM_ENDSESSION, (IntPtr)1, (IntPtr)Native.ENDSESSION_CLOSEAPP, Native.SMTO_ABORTIFHUNG, 5000, out _);
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var all = Processes(fresh: true);
            // Wait for this profile's browsers and their GPU/network/render helpers.
            if (!all.Any(SameProfile)) return true;
            Thread.Sleep(300);
        }
        return false;
    }

    public void LaunchMain(bool newChat = false) => Start(LaunchInfo(newChat));

    public void LaunchAccount(string codexHome, string dataFolder, bool newChat = false) =>
        Start(AccountLaunch(codexHome, dataFolder, newChat));

    internal ProcessStartInfo AccountLaunch(string codexHome, string dataFolder, bool newChat = false)
    {
        var info = LaunchInfo();
        info.Environment[ChatGPTApp.CodexHomeVariable] = codexHome;
        info.Environment[ChatGPTApp.UserDataVariable] = dataFolder;
        info.Environment[ChatGPTApp.UpdaterVariable] = "false";
        info.ArgumentList.Add(ChatGPTApp.UserDataSwitch + dataFolder);
        if (newChat) info.ArgumentList.Add(NewChatRoute);
        return info;
    }

    // A pending navigation at startup suppresses restoration of the last route.
    // Keep this prompt-free URI on the profile's own command line, after Chromium flags.
    const string NewChatRoute = "codex://threads/new";

    // Keep the deep link as an argument to the exact profile's launcher. Passing
    // it to ShellExecute would send it to the default Windows protocol handler.
    public bool NavigateLocal(int pid, string home, string? folder, Guid thread)
    {
        if (thread == Guid.Empty || !OwnsProcess(pid, folder)) return false;
        if (folder == null && MainPid() != pid) return false;
        var info = folder == null ? LaunchInfo() : AccountLaunch(home, folder);
        info.ArgumentList.Add($"codex://threads/{thread:D}?hostId=local");
        Start(info);
        return true;
    }

    /// <summary>ChatGPT hands its environment to its terminals and tools. Keep out this tool's own variables,
    /// ChatGPT's (when this runs in one of its terminals, they name that copy's folders) and Electron's
    /// (ELECTRON_RUN_AS_NODE, set in an editor's terminal, would stop ChatGPT from opening a window).</summary>
    internal ProcessStartInfo LaunchInfo(bool newChat = false)
    {
        var info = new ProcessStartInfo(Launcher())
        {
            UseShellExecute = false,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        foreach (var key in info.Environment.Keys.ToList())
            if (new[] { "CMA_", "CODEX_", "ELECTRON_" }.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                info.Environment.Remove(key);
        if (newChat) info.ArgumentList.Add(NewChatRoute);
        return info;
    }

    public bool OwnsProcess(int pid, string? folder) =>
        Processes(fresh: true).Any(p => p.Pid == pid && !p.IsHelper && (folder == null ? p.IsMainIn(mainData)
            : Files.Normalize(folder).Equals(p.DataFolder, StringComparison.OrdinalIgnoreCase)));

    public bool BringForward(int pid)
    {
        // After X, Electron can keep a hidden native window with its last frame.
        // Forcing it visible bypasses ChatGPT's own restore and input handling.
        var h = Native.TopLevelWindows(pid).FirstOrDefault(Native.InteractiveChatWindow);
        if (h == IntPtr.Zero) return false;
        if (!Native.SetForegroundWindow(h) && Native.ForegroundPid() != pid) Native.FlashWindow(h, true);
        return true;
    }

    string Launcher()
    {
        if (!Installed) throw new MultiException("ChatGPT for Windows isn't installed. Install the ChatGPT desktop app from the Microsoft Store (chatgpt.com/download) and open it once.");
        return layout.Launcher!;
    }

    void Start(ProcessStartInfo info)
    {
        try { using var _ = Process.Start(info); }
        catch (Exception e) { throw new MultiException($"Couldn't open ChatGPT: {e.Message}"); }
        lock (gate) cache = null;
    }
}

static class Native
{
    public const uint WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016, SMTO_ABORTIFHUNG = 0x0002;
    public const int ENDSESSION_CLOSEAPP = 0x00000001;
    const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    const uint GW_OWNER = 4;

    delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    // Sample only the foreground process ID. No window text, keyboard hook or input events.
    public static int ForegroundPid()
    {
        var window = GetForegroundWindow();
        return window != IntPtr.Zero && GetWindowThreadProcessId(window, out uint pid) != 0 ? (int)pid : 0;
    }

    internal static IntPtr ForegroundChat(int pid)
    {
        var window = GetForegroundWindow();
        return window != IntPtr.Zero && GetWindowThreadProcessId(window, out uint owner) != 0 &&
            owner == pid && InteractiveChatWindow(window) ? window : IntPtr.Zero;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct LastInputInfo { public uint Size, Tick; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInputInfo info);
    // Only the timestamp, to avoid overriding a subsequent user switch.
    internal static uint? LastInputTick()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? info.Tick : null;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr hwnd, int index);
    public static bool InteractiveChatWindow(IntPtr h) =>
        IsWindowVisible(h) && !IsIconic(h) && IsWindowEnabled(h) && GetWindow(h, GW_OWNER) == IntPtr.Zero &&
        (GetWindowLong(h, GWL_EXSTYLE) & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) == 0 && ClassName(h) == "Chrome_WidgetWin_1";
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool FlashWindow(IntPtr hwnd, bool invert);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")]
    public static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    public static List<IntPtr> TopLevelWindows(int pid)
    {
        var found = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint owner);
            if (owner == pid) found.Add(h);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static string ClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }
}
