namespace ChatGPTMultiAccounts.Core;

/// <summary>An extra account and what it is doing now.</summary>
public sealed record AccountStatus(Account Account, int Number, int? Pid, SignIn? SignIn, string Folder)
{
    /// <summary>Where the same ChatGPT account is also signed in: "the main ChatGPT" or another account's name.
    /// Signing in twice to one account works, but is rarely what was meant.</summary>
    public string? SameAs { get; init; }
    public string Id => Account.Id;
    public bool IsOpen => Pid != null;
    public bool IsSignedIn => SignIn != null;
    /// <summary>The chosen name, else the email it signed in with.</summary>
    public string DisplayName => Account.Name ?? SignIn?.Email ?? $"New account {Number}";
}

/// <summary>The main ChatGPT: whether it runs and who it is signed in to.</summary>
public sealed record MainState(int? Pid, SignIn? SignIn, bool Installed)
{
    public bool Running => Pid != null;
    public string DisplayName => SignIn?.Email ?? "Main ChatGPT";
}

public sealed record Snapshot(MainState Main, List<AccountStatus> Accounts)
{
    internal Dictionary<int, DateTimeOffset> NoticeSources { get; init; } = new();
    /// <summary>How many ChatGPT accounts are open right now, the main one included.</summary>
    public int OpenCount => (Main.Running ? 1 : 0) + Accounts.Count(a => a.IsOpen);
    public List<AccountStatus> OpenAccounts => Accounts.Where(a => a.IsOpen).ToList();
    /// <summary>Accounts that can be opened with one click: signed in, and not open yet.</summary>
    public List<AccountStatus> ReadyToOpen => Accounts.Where(a => a.IsSignedIn && !a.IsOpen).ToList();
}

/// <summary>Adds, opens and closes ChatGPT accounts, each in its own copy of ChatGPT, all at the same time.
///
/// Rules that keep every sign-in and the main ChatGPT safe:
/// - The main ChatGPT's folders are only read (unless the person turns on sharing chats, or cleans up after the old
///   way of sharing them). Only the main row's explicit Close can quit it. Live sharing respects Codex writer locks.
/// - Each account signs in once, in its own copy of ChatGPT, on its own folders. Sign-ins are never copied between
///   folders, so no two copies ever share (and fight over) one set of tokens.
/// - Nothing is force-quit. The separate usage reader requests account limits through Codex.</summary>
public sealed class AccountManager
{
    public Layout Layout { get; }
    public TimeSpan QuitTimeout { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>How long a new copy may take to show up as a running process.</summary>
    public TimeSpan LaunchTimeout { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>Time between starting two copies with Open All, so they don't all load at once.</summary>
    public TimeSpan LaunchSpacing { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>Legacy sharing through directory junctions to the main profile (see <see cref="SharedChats"/>).</summary>
    public bool ShareChats { get; set; }
    /// <summary>Opt-in synchronization of local Codex chats and projects (see <see cref="ChatSync"/>).</summary>
    public bool SyncChats { get; set; }
    public bool SyncArchives { get; set; }
    public bool SyncDeletions { get; set; }
    bool SyncOrRestore => !ShareChats && (SyncChats || ChatSync.NeedsRestore(Layout));

    readonly IChatGPTControl chatgpt;
    readonly LiveSyncMonitor monitor = new();
    internal event Action<IReadOnlyCollection<string>>? WaitingForLocks;
    public string? SyncStatus { get; private set; }
    // Replace the snapshot as a unit. The UI can read it while the sync queue is working.
    volatile IReadOnlyDictionary<string, int> waitingForHistory = new Dictionary<string, int>();
    public int WaitingChats(string profile) => waitingForHistory.GetValueOrDefault(profile);

    void RecordSync(ChatSync.Report report)
    {
        waitingForHistory = report.WaitingForHistory.GroupBy(x => x.Profile).ToDictionary(g => g.Key, g => g.Count());
        bool error = report.Notes.Any(n => n.StartsWith("Couldn't", StringComparison.Ordinal));
        var pending = report.Deferred + report.Pending;
        string status = error ? "Check Activity Log" : report.Conflicts > 0 ? "Conflicting versions kept" :
            pending > 0 ? "Busy chats will retry automatically" : "Local chats checked";
        SyncStatus = $"Live sync  •  {DateTime.Now:HH:mm}  •  {status}";
        if (pending > 0 || error) monitor.Retry(Environment.TickCount64, report.BusyLocks);
        WaitingForLocks?.Invoke(pending > 0 || error ? report.BusyLocks.Keys : Array.Empty<string>());
    }

    public AccountManager(Layout layout, IChatGPTControl? chatgpt = null)
    {
        Layout = layout;
        this.chatgpt = chatgpt ?? new SystemChatGPTControl(layout);
    }

    // MARK: Reading

    public List<Account> Accounts()
    {
        try { return Registry.Load(Layout.AccountsFile); }
        catch { return new(); }
    }

    public MainState MainState() => new(chatgpt.MainPid(), SignIn.Read(Layout.MainCodexHome), chatgpt.Installed);

    /// <summary>The main ChatGPT and every account, at once.</summary>
    public Snapshot Snapshot()
    {
        var main = MainState();
        var statuses = Accounts().Select((account, index) => new AccountStatus(account, index + 1,
            chatgpt.PidUsing(Layout.DataFolder(account)), SignIn.Read(Layout.CodexHome(account)), Layout.Folder(account))).ToList();
        for (int i = 0; i < statuses.Count; i++)
        {
            if (statuses[i].SignIn?.Identity is not string identity) continue;
            if (identity == main.SignIn?.Identity) statuses[i] = statuses[i] with { SameAs = "the main ChatGPT" };
            else if (statuses.Take(i).FirstOrDefault(s => s.SignIn?.Identity == identity) is AccountStatus earlier)
                statuses[i] = statuses[i] with { SameAs = $"“{earlier.DisplayName}”" };
        }
        var managed = statuses.Where(a => a.IsOpen).Select(a => a.Pid!.Value).ToHashSet();
        if (main.Pid is int pid) managed.Add(pid);
        return new Snapshot(main, statuses)
        {
            NoticeSources = chatgpt is SystemChatGPTControl system ? system.NoticeSources(managed)
                : managed.ToDictionary(p => p, _ => DateTimeOffset.MinValue)
        };
    }

    /// <summary>Finds an account by list number, name or email (ignoring case), or folder name.</summary>
    public AccountStatus Find(string query)
    {
        var statuses = Snapshot().Accounts;
        if (int.TryParse(query, out int number) && number >= 1 && number <= statuses.Count) return statuses[number - 1];
        var match = statuses.FirstOrDefault(s => new[] { s.Account.Name, s.SignIn?.Email, s.Account.Id, s.DisplayName }
            .Any(v => v != null && string.Equals(v, query, StringComparison.OrdinalIgnoreCase)));
        if (match != null) return match;
        string names = string.Join(", ", statuses.Select(s => $"{s.Number}. {s.DisplayName}"));
        throw new MultiException($"No account matches “{query}”. Accounts: {(names.Length == 0 ? "none yet" : names)}.");
    }

    public long? FolderSize(AccountStatus status) => Directory.Exists(status.Folder) ? Files.FolderSize(status.Folder) : null;

    // MARK: Opening and closing

    /// <summary>Adds an account: makes its folders and opens its own ChatGPT window at the sign-in screen, next to
    /// the main ChatGPT and any account already open. It is named after the email it signs in with unless
    /// <paramref name="name"/> is given.</summary>
    public Account Add(string? name) => WithLock(() =>
    {
        var accounts = Accounts();
        string? clean = string.IsNullOrWhiteSpace(name) ? null : ValidName(name, ignoring: null);
        RequireChatGPT();
        Directory.CreateDirectory(Layout.Home);
        var account = new Account { Id = Account.NewId(Layout.Home), Name = clean, AddedAt = Registry.Now() };
        Directory.CreateDirectory(Layout.CodexHome(account));
        Directory.CreateDirectory(Layout.DataFolder(account));
        accounts.Add(account);
        Registry.Save(accounts, Layout.AccountsFile);
        Log($"Added {(clean != null ? $"“{clean}”" : "a new account")} in {Layout.Folder(account)}");
        Launch(account, clean != null ? $"“{clean}”" : "The new account", signedIn: false);
        return account;
    });

    /// <summary>Opens an account in its own ChatGPT window, or brings that window forward.</summary>
    public string Open(string query) => WithLock(() =>
    {
        var status = Find(query);
        if (status.Pid is int pid)
        {
            BringForward(status.Account, pid);
            return $"Brought “{status.DisplayName}” forward.";
        }
        Launch(status.Account, $"“{status.DisplayName}”", status.IsSignedIn);
        return status.IsSignedIn
            ? $"Opened “{status.DisplayName}” in its own ChatGPT window."
            : $"Opened “{status.DisplayName}” at ChatGPT's sign-in screen.";
    });

    /// <summary>Opens every signed-in account, and the main ChatGPT, so they all run at once.</summary>
    public string OpenAll(Action<string>? progress = null) => WithLock(() =>
    {
        var snapshot = Snapshot();
        var opened = new List<string>();
        if (!snapshot.Main.Running && snapshot.Main.Installed)
        {
            progress?.Invoke("Opening the main ChatGPT…");
            if (ShareChats) ShareProjects();
            if (SyncOrRestore) GiveChats(new[] { MainId }, progress, live: true);
            Log("Opening the main ChatGPT");
            chatgpt.LaunchMain(newChat: StartOnNewChat(null));
            opened.Add("the main ChatGPT");
            Pause();
        }
        var ready = snapshot.ReadyToOpen;
        for (int i = 0; i < ready.Count; i++)
        {
            progress?.Invoke($"Opening “{ready[i].DisplayName}”…");
            Launch(ready[i].Account, $"“{ready[i].DisplayName}”", signedIn: true);
            opened.Add($"“{ready[i].DisplayName}”");
            if (i < ready.Count - 1) Pause();
        }
        if (opened.Count == 0) return "Every signed-in account is already open.";
        return $"Opened {List(opened)}. {Snapshot().OpenCount} ChatGPT accounts are open at once.";
    });

    /// <summary>Quits an account's own ChatGPT window. Its sign-in stays in its folder.</summary>
    public string Close(string query) => CloseAccount(Find(query));

    internal string CloseAccount(AccountStatus status)
    {
        if (status.Pid is not int pid) return $"“{status.DisplayName}” isn't open.";
        QuitProfile(pid, Layout.DataFolder(status.Account), $"“{status.DisplayName}”");
        return $"Closed “{status.DisplayName}”. It stays signed in, ready to open again.";
    }

    internal void CloseMain(int pid) => QuitProfile(pid, null, "the main ChatGPT");

    // A row can outlive the process it represented. Never close its replacement.
    void QuitProfile(int pid, string? folder, string label)
    {
        if (!chatgpt.OwnsProcess(pid, folder)) return;
        if (!chatgpt.Quit(pid, QuitTimeout) || !chatgpt.ClosedForSync(folder)) throw DidNotQuit(label);
        Log($"Closed {label}");
    }

    /// <summary>Closes every account's window. The main ChatGPT keeps running.</summary>
    public string CloseAll(Action<string>? progress = null)
    {
        var open = Snapshot().OpenAccounts;
        if (open.Count == 0) return "No account is open besides the main ChatGPT.";
        var stuck = new List<string>();
        foreach (var status in open)
        {
            progress?.Invoke($"Closing “{status.DisplayName}”…");
            if (status.Pid is int pid && !chatgpt.Quit(pid, QuitTimeout)) stuck.Add($"“{status.DisplayName}”");
        }
        Log($"Closed {open.Count - stuck.Count} account windows");
        if (stuck.Count > 0) throw DidNotQuit(List(stuck));
        return $"Closed {(open.Count == 1 ? "1 account" : $"{open.Count} accounts")}. The main ChatGPT keeps running.";
    }

    /// <summary>Brings the main ChatGPT forward, or opens it.</summary>
    public void OpenMain()
    {
        RequireChatGPT();
        if (chatgpt.MainPid() is int pid)
        {
            // After X the hidden process still owns its view and any unsent draft.
            if (!chatgpt.BringForward(pid)) chatgpt.LaunchMain();
            return;
        }
        if (ShareChats) ShareProjects();
        if (SyncOrRestore) WithLock(() => GiveChats(new[] { MainId }, null, live: true));
        Log("Opening the main ChatGPT");
        chatgpt.LaunchMain(newChat: StartOnNewChat(null));
    }

    /// <summary>Brings an open account's window forward.</summary>
    public void Show(AccountStatus status)
    {
        if (status.Pid is int pid) BringForward(status.Account, pid);
    }

    // MARK: The list

    public void Rename(string query, string name) => WithLock(() =>
    {
        var status = Find(query);
        var accounts = Accounts();
        int index = accounts.FindIndex(a => a.Id == status.Account.Id);
        if (index < 0) return 0;
        accounts[index].Name = ValidName(name, ignoring: status.Account.Id);
        Registry.Save(accounts, Layout.AccountsFile);
        return 0;
    });

    /// <summary>Forgets an account: its folders, with its sign-in, chats and settings on this PC, go to the Recycle
    /// Bin. The ChatGPT account itself is untouched.</summary>
    public string Remove(string query) => WithLock(() =>
    {
        var status = Find(query);
        if (status.IsOpen) throw new MultiException($"“{status.DisplayName}” is open. Close its ChatGPT window first.");
        // Its links to the main ChatGPT's chats go first: the Recycle Bin gets the account's folder, never those chats.
        SharedChats.Unlink(Layout, status.Account);
        if (Directory.Exists(status.Folder)) MoveToTrash(status.Folder);
        Registry.Save(Accounts().Where(a => a.Id != status.Account.Id).ToList(), Layout.AccountsFile);
        try { File.Delete(Path.Combine(ChatSync.StateFolder(Layout), status.Account.Id + ".json")); } catch { }
        try { ChatSync.ForgetProfile(Layout, status.Account.Id); }
        catch (Exception e) { Log($"Couldn't clear the account's sync history: {e.Message}"); }
        KeepBrowserExtensionWithMain();
        Log($"Removed “{status.DisplayName}”");
        return $"Removed “{status.DisplayName}”. Its folder is in the Recycle Bin; the ChatGPT account itself is untouched.";
    });

    /// <summary>Puts the main ChatGPT back in charge of the browser extension after an account's copy took it over
    /// (see <see cref="BrowserExtension"/>). Returns what changed.</summary>
    public List<string> KeepBrowserExtensionWithMain()
    {
        var changes = BrowserExtension.KeepWithMain(Layout);
        changes.ForEach(Log);
        return changes;
    }

    public string Describe(SignIn signIn) => signIn.Label + (signIn.PlanName is string plan ? $" ({plan})" : "");

    // MARK: Sharing chats

    /// <summary>Start sharing, then let the background queue handle changes and retries.</summary>
    public string EnableSync(Action<string>? progress = null) => WithLock(() =>
    {
        if (ShareChats) throw new MultiException("Turn off the old way of sharing chats first.");
        var snapshot = Snapshot();
        SyncChats = true;
        monitor.Reset();
        Log("Turned on sharing chats");
        return SyncSummary(snapshot, GiveChats(null, progress), enabling: true);
    });

    /// <summary>Refresh profiles without starting or quitting any window.</summary>
    public string SyncNow(Action<string>? progress = null) => WithLock(() =>
    {
        if (!SyncChats || ShareChats) throw new MultiException("Turn on sharing local Codex projects and chats first.");
        var snapshot = Snapshot();
        monitor.Reset();
        var report = GiveChats(null, progress, live: true);
        RecordSync(report);
        return SyncSummary(snapshot, report, enabling: false);
    });

    public void SyncWhenChanged(Snapshot snapshot, int? activatedPid = null, bool promptCheck = false)
    {
        if (ShareChats || (!SyncChats && !ChatSync.NeedsRestore(Layout))) return;
        long now = Environment.TickCount64;
        try
        {
            var homes = snapshot.Accounts.Select(a => Layout.CodexHome(a.Account)).Prepend(Layout.MainCodexHome);
            string? first = !SyncChats || activatedPid is null ? null : snapshot.Main.Pid == activatedPid
                ? MainId : snapshot.Accounts.FirstOrDefault(a => a.Pid == activatedPid)?.Id;
            if (!monitor.Due(homes, now, activated: first != null || promptCheck)) return;
            first = monitor.ReleasedDestination ?? first;
            var report = WithLock(() => GiveChats(null, null, live: true, first: first));
            RecordSync(report);
        }
        catch (Exception e)
        {
            SyncStatus = "Live sync  •  Retrying automatically";
            monitor.Retry(now);
            Log($"Couldn't refresh live chats: {e.Message}");
        }
    }

    public void OnWindowClosed()
    {
        if (!SyncOrRestore) return;
        // A sender just exited. Publish to eligible open profiles too, without
        // waiting for another file change or for the recipient to close.
        monitor.Reset();
        RecordSync(WithLock(() => GiveChats(null, null, live: true)));
    }

    static string SyncSummary(Snapshot snapshot, ChatSync.Report report, bool enabling)
    {
        var message = new List<string>();
        if (report.Copied + report.Projects + report.Updated + report.Removed > 0)
        {
            message.Add($"Synced {List(report.Changed)}. Copied {Count(report.Copied, "chat", "chats")} ({Files.FormatSize(report.CopiedBytes)}) and {Count(report.Projects, "project", "projects")}. Updated {Count(report.Updated, "chat", "chats")}.");
            if (report.Removed > 0)
                message.Add($"Moved {Count(report.Removed, "duplicate chat", "duplicate chats")} to the backups folder.");
        }
        else if (report.Renamed + report.ArchiveChanges + report.Deleted + report.Restored + report.Pins + report.Moved + report.Histories + report.Layouts == 0)
            message.Add("No chats or projects were changed.");
        if (report.Histories > 0) message.Add($"Repaired {report.Histories} local turn indexes.");
        if (report.Layouts > 0) message.Add("Aligned the local project layout.");
        if (report.Renamed + report.Pins > 0) message.Add($"Updated {report.Renamed} chat names and {report.Pins} pins.");
        if (report.Moved > 0) message.Add($"Updated project or section assignments for {Count(report.Moved, "chat", "chats")}.");
        if (report.ArchiveChanges > 0) message.Add($"Changed the archive status of {Count(report.ArchiveChanges, "chat", "chats")}.");
        if (report.Deleted > 0) message.Add($"Backed up and removed {Count(report.Deleted, "local copy", "local copies")}.");
        if (report.Restored > 0) message.Add($"Restored {Count(report.Restored, "local copy", "local copies")}.");
        if (report.Pending > 0) message.Add($"{report.Pending} changes are still waiting for recovery. See Activity Log.");
        if (report.Deferred > 0)
        {
            var labels = report.BusyLocks.Values.DistinctBy(w => w.Id).Select(w => w.Label).ToList();
            message.Add(labels.Count == 0 ? "Some chats are busy or unavailable. The manager will retry automatically."
                : $"Waiting for {List(labels)} to release busy chats. The manager will retry automatically.");
        }
        if (report.SidebarAdded + report.SidebarUpdated + report.SidebarRemoved > 0)
            message.Add($"Added {report.SidebarAdded} sidebar entries, updated {report.SidebarUpdated} and removed {report.SidebarRemoved}.");
        if (report.Notes.Any(n => n.StartsWith("Couldn't") || n.StartsWith("Skipped") || n.StartsWith("Didn't")))
            message.Add("Some items could not be synced. See Activity Log in Settings.");
        if (enabling) message.Add("Live sync checks open profiles in the background while this manager runs.");
        if (snapshot.OpenCount > 0) message.Add("ChatGPT checks the sidebar when its window regains focus. A cached conversation may need to be reopened.");
        if (report.Conflicts > 0)
            message.Add($"{Count(report.Conflicts, "chat went", "chats went")} different ways in two windows, so each keeps its own; the activity log names {(report.Conflicts == 1 ? "it" : "them")}.");
        return string.Join(" ", message);
    }

    /// <summary>Turns sharing chats off. What the windows got stays theirs.</summary>
    public string DisableSync() => WithLock(() =>
    {
        SyncChats = SyncArchives = SyncDeletions = false;
        waitingForHistory = new Dictionary<string, int>();
        monitor.Reset();
        WaitingForLocks?.Invoke(Array.Empty<string>());
        var report = GiveChats(null, null, live: true);
        Log("Turned off sharing chats");
        return "Each window keeps the chats it has, including names, pins, sections and project assignments. Sharing has stopped."
            + $" Reverted {report.ArchiveChanges} archive changes and restored {report.Restored} copies."
            + (ChatSync.NeedsRestore(Layout) ? " The manager will retry pending changes automatically." : "")
            + " Original deletions may be permanent.";
    });

    const string MainId = "main";

    /// <summary>Gives the closed windows in <paramref name="targets"/> (all of them when null) the chats and projects of
    /// the others, with their trusted folders and titles. The lock is held by the caller. Problems are logged, never
    /// thrown: a window always opens.</summary>
    ChatSync.Report GiveChats(IReadOnlyCollection<string>? targets, Action<string>? progress, bool live = false, string? first = null)
    {
        try
        {
            var windows = new List<ChatSync.Window> { new(MainId, "the main ChatGPT", Layout.MainCodexHome, chatgpt.MainPid() == null) };
            var homes = new List<CodexProjects.Home> { new(MainId, "the main ChatGPT", Layout.MainCodexHome, windows[0].Closed) };
            foreach (var (account, index) in Accounts().Select((a, i) => (a, i)))
            {
                string home = Layout.CodexHome(account);
                if (!Directory.Exists(home)) continue;
                string label = account.Name is string name ? $"“{name}”" : SignIn.Read(home)?.Email is string email ? $"“{email}”" : $"account {index + 1}";
                bool closed = chatgpt.PidUsing(Layout.DataFolder(account)) == null;
                windows.Add(new(account.Id, label, home, closed));
                homes.Add(new(account.Id, label, home, closed && (targets == null || targets.Contains(account.Id))));
            }
            if (targets != null && !targets.Contains(MainId)) homes[0] = homes[0] with { Writable = false };
            bool Closed(string id) => chatgpt.ClosedForSync(id == MainId ? null : Path.Combine(Layout.Home, id, "data"));
            var report = ChatSync.Run(Layout, windows, targets, progress, w => w.Live ? ChatSync.CanSyncLive(w) : Closed(w.Id),
                new(SyncArchives, SyncDeletions, SyncChats, live) { FirstDestination = first });
            report.Notes.ForEach(Log);
            if (!SyncChats) return report;
            var checkedHomes = homes.Select(h => h with { Writable = h.Writable && Closed(h.Id) }).ToList();
            CodexProjects.Sync(Layout, checkedHomes, projects: false, titles: false).ForEach(Log);
            return report;
        }
        catch (Exception e)
        {
            string note = $"Couldn't share chats: {e.Message}";
            Log(note);
            return new ChatSync.Report { Notes = { note } };
        }
    }

    /// <summary>Turns sharing on: every account's own chats are copied into the main ChatGPT's folders, its folders
    /// become links to those, and every window that is closed gets the projects of all of them. Every account's window
    /// must be closed; the main ChatGPT may keep running.</summary>
    public string EnableSharing(Action<string>? progress = null) => WithLock(() =>
    {
        var snapshot = Snapshot();
        RequireClosed(snapshot, "share their chats");
        ShareChats = true;
        var report = new SharedChats.Report();
        foreach (var status in snapshot.Accounts)
        {
            progress?.Invoke($"Sharing the chats of “{status.DisplayName}”…");
            SharedChats.Share(Layout, status.Account, report, MoveToTrash);
        }
        report.Notes.ForEach(Log);
        progress?.Invoke("Sharing the projects…");
        ShareProjects();
        Log($"Turned on sharing chats: {report.Copied} copied to the main ChatGPT's folder, {report.Extended} brought up to date, {report.Conflicts} kept aside");
        var message = new List<string> { "Every account's window and the main ChatGPT now show the same local Codex projects and chats." };
        if (report.Copied + report.Extended > 0)
            message.Add($"{Count(report.Copied + report.Extended, "chat file", "chat files")} of the accounts went into the main ChatGPT's folder; the accounts' own folders are in the Recycle Bin.");
        if (report.Conflicts > 0)
            message.Add($"{Count(report.Conflicts, "chat was", "chats were")} different from the main ChatGPT's copy and kept in {Path.Combine(Layout.SharingFolder, "conflicts")}.");
        if (snapshot.Main.Running)
            message.Add("The main ChatGPT shows the accounts' chats after it reloads its list, and their projects once it is next opened from here.");
        return string.Join(" ", message);
    });

    /// <summary>Turns sharing off: each account gets its own chats back, the folders it had before (from the Recycle
    /// Bin) and the chats it started while sharing was on. Every account's window must be closed.</summary>
    public string DisableSharing(Action<string>? progress = null) => WithLock(() =>
    {
        var snapshot = Snapshot();
        RequireClosed(snapshot, "stop sharing their chats");
        ShareChats = false;
        var report = new SharedChats.Report();
        foreach (var status in snapshot.Accounts.Where(s => SharedChats.HasTraces(Layout, s.Account)))
        {
            progress?.Invoke($"Giving “{status.DisplayName}” its chats back…");
            SharedChats.Separate(Layout, status.Account, report, RestoreFromTrash);
        }
        foreach (var status in snapshot.Accounts) Repoint(status.Account, $"“{status.DisplayName}”");
        report.Notes.ForEach(Log);
        Log($"Turned off sharing chats: {report.Restored} chat folders back from the Recycle Bin, {report.Copied} chat files copied to the accounts, {report.Missing} not found");
        var message = new List<string> { "Each account has its own chats back and keeps its new chats to itself." };
        if (report.Restored > 0) message.Add($"{Count(report.Restored, "chat folder", "chat folders")} came back from the Recycle Bin.");
        if (report.Copied > 0) message.Add($"{Count(report.Copied, "chat file", "chat files")} the accounts' windows list came from the main ChatGPT's folder.");
        if (report.Missing > 0) message.Add($"{Count(report.Missing, "chat an account lists wasn't", "chats the accounts list weren't")} found; the activity log names them.");
        message.Add("Copies of the accounts' chats stay in the main ChatGPT's folder, which doesn't list them: to remove them, quit the main ChatGPT and click Clean Up in Settings.");
        return string.Join(" ", message);
    });

    /// <summary>Whether sharing chats was used here, is off now, and what it left wasn't tidied up yet.</summary>
    public bool CleanupOffered => !ShareChats && SharingCleanup.Needed(Layout);

    /// <summary>Tidies up what sharing chats left once it is off (see <see cref="SharingCleanup"/>): puts back chats
    /// a window lists that another window moved, and removes the copies of the accounts' chats from the main ChatGPT's
    /// folder. Every window must be closed, the main ChatGPT's too.</summary>
    public string CleanUpAfterSharing(Action<string>? progress = null)
    {
        // A clean-up that doesn't happen is logged too, so the activity log tells what became of it.
        try { return WithLock(() => CleanUp(progress)); }
        catch (Exception e)
        {
            Log($"Didn't clean up after sharing chats: {e.Message}");
            throw;
        }
    }

    string CleanUp(Action<string>? progress)
    {
        if (ShareChats) throw new MultiException("Turn off sharing chats first.");
        var snapshot = Snapshot();
        if (snapshot.Main.Pid is int mainPid)
            throw new MultiException($"Quit the main ChatGPT first (it runs as process {mainPid}), then clean up. Closing its window only hides it in the notification area: quit it from its icon there.");
        RequireClosed(snapshot, "clean up", mainCanStay: false);
        // Turning sharing off is finished first, as opening each account would.
        var separated = new SharedChats.Report();
        foreach (var status in snapshot.Accounts.Where(s => SharedChats.HasTraces(Layout, s.Account)))
            SharedChats.Separate(Layout, status.Account, separated, RestoreFromTrash);
        separated.Notes.ForEach(Log);
        foreach (var status in snapshot.Accounts) Repoint(status.Account, $"“{status.DisplayName}”");
        var windows = snapshot.Accounts.Select(s => new SharingCleanup.Window(s.Id, $"“{s.DisplayName}”", Layout.CodexHome(s.Account))).ToList();
        var report = SharingCleanup.Run(Layout, windows, MoveToTrash, progress);
        report.Notes.ForEach(Log);
        Log($"Cleaned up after sharing chats: {report.Recovered} chats put back, {report.Extended} brought up to date, "
            + $"{report.Removed} chat files removed ({Files.FormatSize(report.RemovedBytes)}), {report.SetAside} set aside, "
            + $"{report.Kept + report.InUse} left in the main ChatGPT's folder, {report.StillMissing} not found, {report.Failed} failed");
        if (report.Failed == 0) Files.WriteAtomically(SharingCleanup.DoneFile(Layout), Registry.Now() + "\n");

        var message = new List<string>();
        if (report.Recovered > 0)
            message.Add($"{Count(report.Recovered, "chat another window had moved is", "chats other windows had moved are")} back where the window that lists {(report.Recovered == 1 ? "it" : "them")} looks.");
        if (report.Extended > 0)
            message.Add($"{Count(report.Extended, "chat got", "chats got")} back the lines added while sharing was on.");
        if (report.Removed > 0)
            message.Add($"{Count(report.Removed, "copy of a chat", "copies of chats")} ({Files.FormatSize(report.RemovedBytes)}) went to the Recycle Bin: "
                + "the accounts' chats from the main ChatGPT's folder, each kept in an account's own folder, and second copies left by archiving.");
        if (report.SetAside > 0)
            message.Add($"{Count(report.SetAside, "chat file differed", "chat files differed")} from every account's copy, so {(report.SetAside == 1 ? "it was" : "they were")} set aside in {Path.Combine(Layout.SharingFolder, "set-aside")}.");
        if (report.Kept > 0)
            message.Add($"{Count(report.Kept, "chat file no account has stays", "chat files no account has stay")} in the main ChatGPT's folder.");
        if (report.InUse > 0)
            message.Add($"{Count(report.InUse, "chat file an account's ChatGPT lists in the main ChatGPT's folder stays", "chat files accounts' ChatGPT lists in the main ChatGPT's folder stay")} there: its own copy differs; the activity log names {(report.InUse == 1 ? "it" : "them")}.");
        if (report.StillMissing > 0)
            message.Add($"{Count(report.StillMissing, "listed chat wasn't", "listed chats weren't")} found anywhere.");
        if (report.Failed > 0)
            message.Add($"{Count(report.Failed, "file", "files")} couldn't be changed, perhaps in use: try again later.");
        if (report.NotTrashed != null)
            message.Add($"The Recycle Bin didn't take what was removed; it is in {report.NotTrashed}.");
        if (message.Count == 0) message.Add("There was nothing to clean up.");
        message.Add("Chats a window lists stay where they are, other accounts' chats it lists included. The activity log names every change.");
        return string.Join(" ", message);
    }

    /// <summary>How many accounts' chats are linked to the main ChatGPT's (or half-way there).</summary>
    public int SharingAccounts() => Accounts().Count(a => SharedChats.HasTraces(Layout, a));

    /// <summary>Brings every closed account in line with <see cref="ShareChats"/>, finishing a change that was cut short,
    /// and shares the projects of the closed windows, or (sharing off) points their chats at their own folders. Does
    /// nothing when sharing is off and was never used.</summary>
    public void Reconcile()
    {
        var accounts = Accounts();
        if (!ShareChats && !SyncChats && !accounts.Any(a => SharedChats.HasTraces(Layout, a)) && !Directory.Exists(Layout.SharingFolder)) return;
        WithLock(() =>
        {
            foreach (var account in accounts)
                if (chatgpt.PidUsing(Layout.DataFolder(account)) == null) PrepareChats(account, $"“{account.Name ?? account.Id}”", give: false);
            if (ShareChats) ShareProjects();
            if (SyncOrRestore) GiveChats(null, null);
            return 0;
        });
    }

    /// <summary>Before an account's copy starts: links its chats to the main ChatGPT's and gives it every window's
    /// projects while the old sharing is on, or gives it its own chats back when that was turned off; then, while
    /// sharing chats is on (and <paramref name="give"/>), gives it the other windows' chats.</summary>
    void PrepareChats(Account account, string label, bool give = true)
    {
        try
        {
            if (ShareChats)
            {
                if (!SharedChats.IsShared(Layout, account))
                {
                    var report = new SharedChats.Report();
                    SharedChats.Share(Layout, account, report, MoveToTrash);
                    report.Notes.ForEach(Log);
                    Log($"Shared the chats of {label}: {report.Copied} copied to the main ChatGPT's folder, {report.Extended} brought up to date, {report.Conflicts} kept aside");
                }
                ShareProjects();
            }
            else
            {
                if (SharedChats.HasTraces(Layout, account))
                {
                    var report = new SharedChats.Report();
                    SharedChats.Separate(Layout, account, report, RestoreFromTrash);
                    report.Notes.ForEach(Log);
                    Log($"Gave {label} its own chats back ({report.Restored} folders from the Recycle Bin, {report.Copied} chat files copied, {report.Missing} not found)");
                }
                if (Directory.Exists(Layout.SharingFolder)) Repoint(account, label);
                if (give && SyncOrRestore) GiveChats(new[] { account.Id }, null, live: true);
            }
        }
        catch (Exception e) when (e is not MultiException)
        {
            throw new MultiException($"Couldn't {(ShareChats ? "share the chats of" : "separate the chats of")} {label}: {e.Message} To open it as it is, turn {(ShareChats ? "off" : "on")} sharing chats in Settings.");
        }
    }

    /// <summary>Points the chats an account's ChatGPT lists in the main ChatGPT's folder (from while sharing was on) at
    /// its own copies (see <see cref="SharedChats.Repoint"/>). Problems are logged, never thrown: the window opens
    /// as it is.</summary>
    void Repoint(Account account, string label)
    {
        try
        {
            var report = new SharedChats.Report();
            SharedChats.Repoint(Layout, account, report);
            report.Notes.ForEach(Log);
            if (report.Repointed > 0)
                Log($"Pointed {report.Repointed} chats of {label} at its own folder instead of the main ChatGPT's ({report.Copied} copied there first, {report.Extended} brought up to date)");
        }
        catch (Exception e)
        {
            Log($"Couldn't point the chats of {label} at its own folder: {e.Message}");
        }
    }

    /// <summary>Gives every closed window, the main ChatGPT's included, the projects, trusted folders and chat titles of
    /// all of them. Problems are logged, never thrown: a window always opens.</summary>
    void ShareProjects()
    {
        var homes = new List<CodexProjects.Home> { new("main", "the main ChatGPT", Layout.MainCodexHome, chatgpt.MainPid() == null) };
        var statuses = Accounts().Select((account, index) => (account, index)).ToList();
        foreach (var (account, index) in statuses)
        {
            string home = Layout.CodexHome(account);
            if (!Directory.Exists(home)) continue;
            string label = account.Name is string name ? $"“{name}”" : SignIn.Read(home)?.Email is string email ? $"“{email}”" : $"account {index + 1}";
            homes.Add(new(account.Id, label, home, chatgpt.PidUsing(Layout.DataFolder(account)) == null));
        }
        CodexProjects.Sync(Layout, homes).ForEach(Log);
    }

    void RequireClosed(Snapshot snapshot, string what, bool mainCanStay = true)
    {
        if (snapshot.OpenAccounts.Count == 0) return;
        string names = List(snapshot.OpenAccounts.Select(s => $"“{s.DisplayName}”").ToList());
        throw new MultiException($"Close every account's window first ({names} {(snapshot.OpenAccounts.Count == 1 ? "is" : "are")} open), then {what}.{(mainCanStay ? " The main ChatGPT can stay open." : "")}");
    }

    static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
    static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // MARK: Helpers

    // Recheck after sync: the user may have started the profile during a long copy.
    bool StartOnNewChat(string? folder) => SyncChats && !ShareChats && chatgpt.ClosedForSync(folder);

    /// <summary>Starts an account's own copy of ChatGPT and waits until its process shows. The lock is held by the
    /// caller.</summary>
    void Launch(Account account, string label, bool signedIn)
    {
        RequireChatGPT();
        string codexHome = Layout.CodexHome(account), data = Layout.DataFolder(account);
        Directory.CreateDirectory(codexHome);
        Directory.CreateDirectory(data);
        PrepareChats(account, label);
        chatgpt.LaunchAccount(codexHome, data, newChat: signedIn && StartOnNewChat(data));
        var deadline = DateTime.UtcNow + LaunchTimeout;
        while (chatgpt.PidUsing(data) == null)
        {
            if (DateTime.UtcNow > deadline)
                throw new MultiException($"{label} didn't start. ChatGPT's own log is in %LOCALAPPDATA%\\Codex\\Logs.");
            Thread.Sleep(200);
        }
        Log($"Opened {label} ({account.Id})");
    }

    internal bool IsNotificationLaunch(int pid, DateTimeOffset clicked) =>
        chatgpt is SystemChatGPTControl system && system.IdentifyDefault(pid, clicked, true) == DefaultActivation.SystemToast;

    internal DefaultActivation IdentifyDefault(int pid, DateTimeOffset clicked) =>
        chatgpt is SystemChatGPTControl system ? system.IdentifyDefault(pid, clicked) : DefaultActivation.Other;

    // Revalidate the PID and profile even if the
    // manager was busy and the account was closed while the notification was visible.
    internal bool FocusNotification(int pid, Account? account, bool allowReopen = true)
    {
        string? folder = account == null ? null : Layout.DataFolder(account);
        if (pid <= 0 || !chatgpt.OwnsProcess(pid, folder)) return false;
        if (chatgpt.BringForward(pid)) return true;
        // A hidden issuer needs one activation, never another on a focus retry.
        if (!allowReopen || !chatgpt.OwnsProcess(pid, folder)) return false;
        if (account == null)
        {
            if (chatgpt.MainPid() != pid) return false;
            chatgpt.LaunchMain();
        }
        else chatgpt.LaunchAccount(Layout.CodexHome(account), folder!);
        return true;
    }

    internal bool OpenNotificationChat(int pid, Account? account, string? thread)
    {
        if (pid <= 0 || !Guid.TryParseExact(thread, "D", out var id) || id == Guid.Empty) return false;
        string? folder = account == null ? null : Layout.DataFolder(account);
        string home = account == null ? Layout.MainCodexHome : Layout.CodexHome(account);
        if (!chatgpt.OwnsProcess(pid, folder) || SharedChats.NewestDatabase(home, "state") is not string database ||
            new FileInfo(database).LinkTarget != null) return false;
        var matches = Sqlite.ReadOnly(database, $"SELECT id FROM threads WHERE id={Sqlite.Quote(id.ToString("D"))} AND archived=0");
        return matches.Count == 1 && chatgpt.NavigateLocal(pid, home, folder, id);
    }

    void BringForward(Account account, int pid)
    {
        if (!chatgpt.BringForward(pid)) chatgpt.LaunchAccount(Layout.CodexHome(account), Layout.DataFolder(account));
    }

    void Pause()
    {
        if (LaunchSpacing > TimeSpan.Zero) Thread.Sleep(LaunchSpacing);
    }

    void RequireChatGPT()
    {
        if (!chatgpt.Installed)
            throw new MultiException("ChatGPT for Windows isn't installed. Install the ChatGPT desktop app from the Microsoft Store (chatgpt.com/download) and open it once.");
    }

    static MultiException DidNotQuit(string names) =>
        new($"{names} didn't quit. If ChatGPT asked to confirm quitting, confirm and try again.");

    string ValidName(string name, string? ignoring)
    {
        string clean = name.Trim();
        if (clean.Length == 0) throw new MultiException("The name is empty.");
        if (Snapshot().Accounts.Any(s => s.Account.Id != ignoring && string.Equals(s.DisplayName, clean, StringComparison.OrdinalIgnoreCase)))
            throw new MultiException($"Another account is already called “{clean}”.");
        return clean;
    }

    void MoveToTrash(string folder)
    {
        if (!Directory.Exists(folder)) return;
        if (Layout.Trash != null)
        {
            // A pretend Recycle Bin (the tests'): a file next to each item names where it came from.
            Directory.CreateDirectory(Layout.Trash);
            string item = Path.Combine(Layout.Trash, $"{Path.GetFileName(folder)}-{Guid.NewGuid().ToString("N")[..8]}");
            Directory.Move(folder, item);
            File.WriteAllText(item + TrashOrigin, Path.GetFullPath(folder));
        }
        else
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(folder,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
    }

    const string TrashOrigin = ".from";

    /// <summary>Moves the folder last sent to the Recycle Bin from <paramref name="original"/> to
    /// <paramref name="destination"/>. False when it isn't there.</summary>
    bool RestoreFromTrash(string original, string destination)
    {
        if (Layout.Trash == null) return RecycleBin.Restore(original, destination);
        if (!Directory.Exists(Layout.Trash)) return false;
        var found = Directory.EnumerateFiles(Layout.Trash, "*" + TrashOrigin)
            .Where(f => File.ReadAllText(f) == Path.GetFullPath(original) && Directory.Exists(f[..^TrashOrigin.Length]))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (found == null) return false;
        Directory.Move(found[..^TrashOrigin.Length], destination);
        File.Delete(found);
        return true;
    }

    /// <summary>Runs <paramref name="body"/> holding &lt;home&gt;\.lock, so two copies of this app never change
    /// things at once.</summary>
    T WithLock<T>(Func<T> body)
    {
        Directory.CreateDirectory(Layout.Home);
        FileStream handle;
        try { handle = new FileStream(Layout.LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new MultiException("Another change is already running. Try again in a moment."); }
        using (handle) return body();
    }

    void Log(string message) => AppendLog(message, Layout.LogFile);

    public static void AppendLog(string message, string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream);
            writer.WriteLine($"[{Registry.Now()}] {message}");
        }
        catch { }
    }

    /// <summary>"A", "A and B", "A, B and C".</summary>
    public static string List(List<string> items) =>
        items.Count <= 1 ? items.FirstOrDefault() ?? "" : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];
}
