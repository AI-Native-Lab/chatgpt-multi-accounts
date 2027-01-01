using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using ChatGPTMultiAccounts.Core;

namespace ChatGPTMultiAccounts.App;

/// <summary>Account changes and chat sync run on a serial queue. Read-only status checks and
/// limit requests run independently so a large sync cannot delay sign-in detection.</summary>
sealed class AppModel
{
    public Snapshot? Snapshot { get; private set; }
    public string? Problem { get; private set; }
    public string? Busy { get; private set; }
    readonly HashSet<string> opening = new();
    readonly HashSet<string> closing = new();
    public string? PendingAction(string id) => closing.Contains(id) ? "Closing…" : opening.Contains(id) ? "Opening…" : null;
    public bool Pending(string id) => PendingAction(id) != null;
    public bool ChangingWindows => opening.Count > 0 || closing.Count > 0;
    public bool CanAdd => Installed && Busy == null && !Pending("add");
    public Dictionary<string, long> Sizes { get; private set; } = new();
    public event Action? Changed;

    public readonly AccountManager Manager;
    public readonly AppSettings Settings;
    readonly SynchronizationContext ui;
    readonly TaskFactory work = new(new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler);
    bool refreshing;
    readonly ProfileFocus focus = new();
    long nextRefresh;
    readonly Dictionary<string, UsageState> usage = new();
    int readingLimits;
    readonly CancellationTokenSource ending = new();
    long lastMinute = -1;
    readonly Dictionary<string, Color> colors = new();
    public Color? AvatarColor(string id) => Settings.AvatarThemeRing && colors.TryGetValue(id, out var color) ? color : null;

    public void RefreshColors()
    {
        colors.Clear();
        if (Settings.AvatarThemeRing && Snapshot is { } snapshot)
        {
            var homes = snapshot.Accounts.Select(a => (a.Id, Home: Manager.Layout.CodexHome(a.Account)))
                .Prepend((Id: "main", Home: Manager.Layout.MainCodexHome));
            foreach (var (id, home) in homes)
            {
                var (surface, _) = AlertContent.ReadColors(home, Theme.Dark);
                if (surface != null) colors[id] = ColorTranslator.FromHtml(surface);
            }
        }
        Changed?.Invoke();
    }
    int syncing, promptCheck;
    System.Threading.Timer? syncTimer;
    readonly WriterReleaseWatch releases;

    // Run independently of WinForms WM_TIMER, tray visibility, modal dialogs and
    // notification handling. Serialize with account operations, with at most one queued scan.
    public void StartBackground()
    {
        syncTimer ??= new System.Threading.Timer(_ => QueueSync(), null, 1000, 2500);
    }

    void QueueSync()
    {
        if (ending.IsCancellationRequested || Interlocked.Exchange(ref syncing, 1) != 0) return;
        work.StartNew(() =>
        {
            // A release during a long scan must be able to queue a follow-up.
            Interlocked.Exchange(ref syncing, 0);
            try
            {
                if (!ending.IsCancellationRequested && !Manager.ShareChats && Manager.SyncChats)
                    Manager.SyncWhenChanged(Manager.Snapshot(), promptCheck: Interlocked.Exchange(ref promptCheck, 0) != 0);
            }
            catch (Exception e) { AccountManager.AppendLog("Live sync failed. " + e.Message, Manager.Layout.LogFile); }
        });
    }

    public void OnReply()
    {
        if (!Manager.SyncChats || Manager.ShareChats) return;
        Interlocked.Exchange(ref promptCheck, 1);
        QueueSync();
    }

    public void StopBackground()
    {
        ending.Cancel();
        syncTimer?.Dispose();
        Manager.WaitingForLocks -= releases.Update;
        releases.Dispose();
    }

    public string PlanText(string id, SignIn login)
    {
        if (login.Mode != "chatgpt") return login.PlanName ?? "API key";
        string current = UsageReader.Current(login);
        if (!usage.TryGetValue(id, out var u) || u.Login != login)
            return (login.PlanName ?? "ChatGPT") + "  •  Checking limits…";
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var lines = u.Rows.OrderByDescending(r => r.Workspace == current)
            .Select(r => r.Describe(now, r.Workspace == current)).ToList();
        string? status = u.Waiting || u.Schedule.Urgent ? "Checking limits…" : u.Schedule.Failed ? "Refresh pending" : null;
        if (u.Rows.All(r => r.Workspace != current))
            lines.Insert(0, (login.PlanName ?? "ChatGPT") + "  •  " + (status ?? "Limits unavailable"));
        else if (status != null) lines[0] += "  •  " + status;
        return string.Join(Environment.NewLine, lines);
    }

    sealed class UsageState(string id, string home)
    {
        public readonly string Id = id, Home = home;
        public readonly UsageRefresh Schedule = new();
        public SignIn? Login;
        public List<PlanUsage> Rows = new();
        public CancellationTokenSource? Request;
        public bool Waiting;
    }

    void ObserveUsage(Snapshot snapshot, IReadOnlyDictionary<string, long> stamps)
    {
        long now = Environment.TickCount64;
        var keep = new HashSet<string>();
        void Observe(string id, string home, SignIn? login, int? pid)
        {
            keep.Add(id);
            if (!usage.TryGetValue(id, out var entry)) usage[id] = entry = new(id, home);
            if (login?.Mode != "chatgpt") login = null;
            if (entry.Login != login)
            {
                entry.Login = login;
                entry.Rows = login == null ? new() : UsageReader.Cached(Manager.Layout, id, login);
            }
            entry.Schedule.Observe(login, pid, stamps.GetValueOrDefault(id), now);
            if (entry.Schedule.Urgent || login == null) entry.Request?.Cancel();
        }
        Observe("main", Manager.Layout.MainCodexHome, snapshot.Main.SignIn, snapshot.Main.Pid);
        foreach (var a in snapshot.Accounts) Observe(a.Id, Manager.Layout.CodexHome(a.Account), a.SignIn, a.Pid);
        foreach (string id in usage.Keys.Except(keep).ToArray())
        {
            usage[id].Request?.Cancel();
            usage.Remove(id);
        }
        RefreshLimits(now);
    }

    void RefreshLimits(long now)
    {
        if (ending.IsCancellationRequested || Snapshot == null || Snapshot.OpenCount == 0) return;
        // Reserve capacity for a sign-in even while another account is doing a routine refresh.
        foreach (var entry in usage.Values.Where(x => x.Schedule.Due(now)).OrderByDescending(x => x.Schedule.Urgent))
        {
            if (readingLimits >= (entry.Schedule.Urgent ? 3 : 2)) break;
            if (entry.Login is SignIn login) ReadLimits(entry, login, now);
        }
    }

    async void ReadLimits(UsageState entry, SignIn login, long now)
    {
        entry.Waiting = entry.Schedule.Urgent || entry.Rows.Count == 0;
        long request = entry.Schedule.Begin(now);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ending.Token);
        entry.Request = cancel;
        readingLimits++;
        bool success = false;
        void Publish(List<PlanUsage> rows)
        {
            if (cancel.IsCancellationRequested || !entry.Schedule.Current(request)) return;
            entry.Rows = rows;
            entry.Waiting = false;
            success = true;
            Changed?.Invoke();
        }
        try
        {
            var rows = await Task.Run(() => UsageReader.Read(Manager.Layout, entry.Id, entry.Home, login, cancel.Token,
                partial => ui.Post(_ => Publish(partial), null)));
            Publish(rows);
        }
        catch (Exception e) { Debug.WriteLine(e.GetType().Name); }
        finally
        {
            readingLimits--;
            entry.Request = null;
            entry.Waiting = false;
            entry.Schedule.Finish(request, Environment.TickCount64, success);
            if (!ending.IsCancellationRequested)
            {
                RefreshLimits(Environment.TickCount64);
                Changed?.Invoke();
            }
        }
    }

    public AppModel(AccountManager manager, AppSettings settings)
    {
        Manager = manager;
        Settings = settings;
        releases = new WriterReleaseWatch(QueueSync);
        Manager.WaitingForLocks += releases.Update;
        ui = SynchronizationContext.Current as WindowsFormsSynchronizationContext
             ?? throw new InvalidOperationException("AppModel must be made on the UI thread, after WinForms is set up.");
    }

    public List<AccountStatus> Statuses => Snapshot?.Accounts ?? new();
    public int OpenCount => Snapshot?.OpenCount ?? 0;
    public bool Installed => Snapshot?.Main.Installed == true;

    public bool CanOpenAll => !ChangingWindows && Snapshot is { } s && (s.ReadyToOpen.Count > 0 || (!s.Main.Running && s.Main.Installed));

    public string Headline
    {
        get
        {
            if (Snapshot == null) return Problem == null ? "ChatGPT Multi-Accounts" : "Something is wrong";
            if (!Snapshot.Main.Installed) return "ChatGPT isn't installed";
            return Snapshot.OpenCount switch
            {
                0 => "No ChatGPT account open",
                1 => "1 ChatGPT account open",
                var n => $"{n} ChatGPT accounts open at once",
            };
        }
    }

    public string Subheadline
    {
        get
        {
            if (Snapshot == null) return Problem ?? "";
            if (!Snapshot.Main.Installed) return "Install the ChatGPT desktop app from the Microsoft Store, then open it once.";
            var parts = new List<string> { $"Main: {Snapshot.Main.SignIn?.Email ?? "signed out"}{(Snapshot.Main.Running ? "" : " (not open)")}" };
            int open = Snapshot.OpenAccounts.Count;
            if (open > 0) parts.Add(open == 1 ? "1 other open" : $"{open} others open");
            int closed = Snapshot.Accounts.Count - open;
            if (closed > 0) parts.Add($"{closed} closed");
            return string.Join(" · ", parts);
        }
    }

    void Post(Action action) => ui.Post(_ => { action(); Changed?.Invoke(); }, null);

    public void Poll()
    {
        long now = Environment.TickCount64;
        RefreshLimits(now);
        long minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        if (Snapshot != null && minute != lastMinute)
        {
            lastMinute = minute;
            RefreshColors();
        }
        int pid = Native.ForegroundPid();
        if (focus.Entered(Snapshot, pid, now))
        {
            string? id = Snapshot!.Main.Pid == pid ? "main" : Snapshot.Accounts.Find(a => a.Pid == pid)?.Id;
            if (id != null && usage.TryGetValue(id, out var entry)) entry.Schedule.Activated(now);
            Refresh(Settings.SyncCodexChats && !Settings.ShareCodexChats ? pid : null);
        }
        else if (now >= nextRefresh) Refresh();
    }

    int maintenancePending;
    int? pendingActivation;
    bool refreshAfterClose;
    public async void Refresh(int? activatedPid = null)
    {
        if (ending.IsCancellationRequested) return;
        if (refreshing)
        {
            // A focus change during a status read used to get lost until the next tick.
            if (activatedPid.HasValue) pendingActivation = activatedPid;
            return;
        }
        refreshing = true;
        nextRefresh = Environment.TickCount64 + 1000;
        var previous = Snapshot;
        try
        {
            var stamps = new Dictionary<string, long>();
            var snapshot = await Task.Run(() =>
            {
                var current = Manager.Snapshot();
                void Stamp(string id, string home)
                {
                    try { stamps[id] = File.GetLastWriteTimeUtc(Path.Combine(home, SignIn.File)).Ticks; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                Stamp("main", Manager.Layout.MainCodexHome);
                foreach (var a in current.Accounts) Stamp(a.Id, Manager.Layout.CodexHome(a.Account));
                return current;
            });
            if (ending.IsCancellationRequested) return;
            Snapshot = snapshot;
            Problem = null;
            ObserveUsage(snapshot, stamps);
            bool closed = previous != null && !Manager.ShareChats &&
                ((previous.Main.Running && !snapshot.Main.Running)
                || previous.OpenAccounts.Any(old => snapshot.Accounts.Any(a => a.Id == old.Id && !a.IsOpen)));
            if (maintenancePending == 0 || closed || activatedPid.HasValue)
            {
                maintenancePending++;
                _ = work.StartNew(() =>
                {
                    try
                    {
                        if (ending.IsCancellationRequested) return;
                        if (closed) Manager.OnWindowClosed();
                        else if (activatedPid != null || !Manager.SyncChats) Manager.SyncWhenChanged(snapshot, activatedPid);
                        if (snapshot.OpenAccounts.Count > 0) Manager.KeepBrowserExtensionWithMain();
                    }
                    catch (Exception e) { Post(() => Problem = e.Message); }
                    finally { ui.Post(_ => maintenancePending--, null); }
                });
            }
        }
        catch (Exception e) { Problem = e.Message; }
        finally
        {
            refreshing = false;
            if (!ending.IsCancellationRequested) Changed?.Invoke();
            if (pendingActivation.HasValue || refreshAfterClose)
            {
                var pid = pendingActivation;
                pendingActivation = null;
                refreshAfterClose = false;
                Refresh(pid);
            }
        }
    }

    /// <summary>Read the account list for initial layout. Only screenshots need to wait for folder sizes.</summary>
    public void RefreshNow(bool includeSizes = true)
    {
        try { Snapshot = Manager.Snapshot(); Problem = null; }
        catch (Exception e) { Snapshot = null; Problem = e.Message; }
        if (includeSizes) Sizes["main"] = Files.FolderSize(Manager.Layout.MainCodexHome);
        if (includeSizes)
            foreach (var status in Snapshot?.Accounts ?? new())
                if (Manager.FolderSize(status) is long size) Sizes[status.Id] = size;
        Changed?.Invoke();
    }

    public void RefreshSizes()
    {
        Task.Run(() =>
        {
            var sizes = new Dictionary<string, long> { ["main"] = Files.FolderSize(Manager.Layout.MainCodexHome) };
            foreach (var status in Snapshot?.Accounts ?? new())
                if (Manager.FolderSize(status) is long size) sizes[status.Id] = size;
            Post(() => Sizes = sizes);
        });
    }

    // MARK: Actions

    public void Add()
    {
        if (!CanAdd) return;
        if (Prompt.Text("Add a ChatGPT account",
                "A new ChatGPT window opens at its sign-in screen, next to your main ChatGPT, which keeps running. Sign in there with the other account; it then stays signed in, in its own window, as long as you like.\n\nIf the sign-in page goes straight to an account you already use here, log out on that page and sign in with the other one.\n\nName (optional; it is named after its email otherwise):",
                "For example: Work", "Open Sign-In Window", allowEmpty: true) is not string name) return;
        OpenWindows(["add"], () => Manager.Add(name.Length == 0 ? null : name));
    }

    // Keep profile preparation serialized with sync. Raising a verified running
    // window doesn't modify a profile and need not wait for another launch.
    async void OpenWindows(string[] ids, Action launch, int? running = null, Account? account = null)
    {
        if (Busy != null || ending.IsCancellationRequested || ids.Length == 0 || ids.Any(Pending)) return;
        opening.UnionWith(ids);
        Changed?.Invoke();
        Exception? failure = null;
        try
        {
            if (running is int destination && Manager.SyncChats && !Manager.ShareChats)
            {
                // Give a fast sync a head start before ChatGPT loads the selected
                // thread. A long scan continues in the background without blocking Show.
                var check = work.StartNew(() =>
                {
                    if (ending.IsCancellationRequested || !Manager.SyncChats || Manager.ShareChats) return;
                    try { Manager.SyncWhenChanged(Manager.Snapshot(), destination); }
                    catch (Exception e) { AccountManager.AppendLog("Show sync failed. " + e.Message, Manager.Layout.LogFile); }
                });
                await Task.WhenAny(check, Task.Delay(350)).ConfigureAwait(false);
                if (ending.IsCancellationRequested) return;
            }
            // A process can exit between the last snapshot and a Show click.
            // In that case re-resolve the account on the normal launch queue.
            if (running is not int pid || !await Task.Run(() => Manager.FocusNotification(pid, account)).ConfigureAwait(false))
                await work.StartNew(() => { if (!ending.IsCancellationRequested) launch(); }).ConfigureAwait(false);
        }
        catch (Exception e) { failure = e; }
        if (ending.IsCancellationRequested) return;
        Post(() =>
        {
            opening.ExceptWith(ids);
            Refresh();
            if (failure != null) Prompt.Error(failure);
        });
    }

    public void Open(AccountStatus status) =>
        OpenWindows([status.Id], () => Manager.Open(status.Id), status.Pid, status.Account);

    public void OpenAll()
    {
        if (!CanOpenAll || Snapshot is not { } s) return;
        var ids = s.ReadyToOpen.Select(a => a.Id).ToList();
        if (!s.Main.Running && s.Main.Installed) ids.Add("main");
        OpenWindows(ids.ToArray(), () => Manager.OpenAll());
    }

    // Waiting for Electron to exit does not modify any profile files. Keep it
    // off the launch/sync queue and let Refresh schedule post-close maintenance.
    async void CloseWindow(string id, Action quit)
    {
        if (Busy != null || ending.IsCancellationRequested || Pending(id)) return;
        closing.Add(id);
        Changed?.Invoke();
        Exception? failure = null;
        try { await Task.Run(quit).ConfigureAwait(false); }
        catch (Exception e) { failure = e; }
        if (ending.IsCancellationRequested) return;
        Post(() =>
        {
            closing.Remove(id);
            if (refreshing) refreshAfterClose = true;
            else Refresh();
            if (failure != null) Prompt.Error(failure);
        });
    }

    public void Close(AccountStatus status) => CloseWindow(status.Id, () => Manager.CloseAccount(status));
    public void CloseMain(int pid) => CloseWindow("main", () => Manager.CloseMain(pid));

    public void CloseAll()
    {
        if (ChangingWindows) return;
        foreach (var status in Statuses.Where(s => s.IsOpen).ToArray()) Close(status);
    }

    public void OpenMain() => OpenWindows(["main"], Manager.OpenMain, Snapshot?.Main.Pid);

    public void SyncNow(Action done)
    {
        if (Busy != null) { done(); return; }
        PerformThen("Syncing local chats…", Manager.SyncNow, (message, _) =>
        {
            if (message != null) Prompt.Info("Local chat sync", message);
            done();
        });
    }

    public void Rename(AccountStatus status)
    {
        if (Prompt.Text($"Rename “{status.DisplayName}”", "New name:", status.DisplayName,
                initial: status.Account.Name ?? "") is not string name) return;
        Perform(null, _ => Manager.Rename(status.Id, name));
    }

    public void Remove(AccountStatus status)
    {
        if (!Prompt.Confirm($"Remove “{status.DisplayName}”?",
                "Its folders go to the Recycle Bin, with its sign-in, chats and settings on this PC. The ChatGPT account itself is not touched; to use it here again, add it again and sign in.",
                "Move to Recycle Bin")) return;
        Perform(null, _ => Manager.Remove(status.Id));
    }

    /// <summary>Turns sharing local Codex projects and chats on or off, closing the accounts' windows first when the
    /// person agrees. <paramref name="done"/> hears, on the UI thread, whether the setting is now as asked.</summary>
    public void SetSharing(bool on, Action<bool> done)
    {
        // Sharing can't work with ChatGPT 26.1215 and later, so it can only be turned off.
        if (Busy != null || Settings.ShareCodexChats == on || on)
        {
            done(Settings.ShareCodexChats == on);
            return;
        }
        var open = Snapshot?.OpenAccounts ?? new();
        string text = on
            ? "Every account's window and the main ChatGPT will show the same local Codex projects and chats, and can continue them.\n\n"
              + $"Every account's chats are moved into the main ChatGPT's folder ({Manager.Layout.MainCodexHome}\\sessions), which this app then writes to; the accounts' own chat folders go to the Recycle Bin. Projects and trusted folders are shared when each window opens.\n\n"
              + "Don't continue one chat in two windows at once. A chat started with another ChatGPT account may be refused by OpenAI when continued."
            : "Each account gets its own chats back: the chat folders it had before sharing, from the Recycle Bin, and the chats its window lists that aren't in them (those it started or continued while sharing was on), copied from the main ChatGPT's folder. "
              + "Don't empty the Recycle Bin before this. The main ChatGPT keeps its own chats.";
        if (open.Count > 0)
            text += $"\n\n{AccountManager.List(open.Select(s => $"“{s.DisplayName}”").ToList())} {(open.Count == 1 ? "is" : "are")} open and will be closed first. The main ChatGPT keeps running.";
        string button = (open.Count > 0 ? "Close Windows and " : "") + (on ? "Share" : "Stop Sharing");
        if (!Prompt.Confirm(on ? "Share local Codex projects and chats?" : "Stop sharing chats?", text, button))
        {
            done(false);
            return;
        }
        bool before = Settings.ShareCodexChats;
        int sharingBefore = Manager.SharingAccounts();
        Settings.ShareCodexChats = on;
        Settings.Save();
        Manager.ShareChats = on;
        PerformThen(on ? "Sharing chats…" : "Separating chats…", progress =>
        {
            if (open.Count > 0) Manager.CloseAll(progress);
            return on ? Manager.EnableSharing(progress) : Manager.DisableSharing(progress);
        }, (message, failure) =>
        {
            // Nothing changed yet (an account's window wouldn't close): the setting goes back. Otherwise it stays, and
            // opening each account finishes the change.
            if (failure != null && Manager.SharingAccounts() == sharingBefore)
            {
                Settings.ShareCodexChats = before;
                Settings.Save();
                Manager.ShareChats = before;
            }
            if (message != null) Prompt.Info(on ? "Chats are shared" : "Chats are no longer shared", message);
            done(Settings.ShareCodexChats == on);
        });
    }

    /// <summary>Turns sharing chats (by copying them, see <see cref="ChatSync"/>) on or off. <paramref name="done"/>
    /// hears, on the UI thread, whether the setting is now as asked.</summary>
    public void SetSync(bool on, Action<bool> done)
    {
        if (Busy != null || Settings.SyncCodexChats == on)
        {
            done(Settings.SyncCodexChats == on);
            return;
        }
        if (!on)
        {
            if (!Prompt.Confirm("Stop sharing local chats?", "This turns off both optional sync settings. The manager will try to undo archive changes and restore copies it removed. Busy chats are retried automatically. Shared chats, names, pins, sections and project assignments stay. Original deletions can be permanent.", "Stop Sharing"))
            {
                done(false);
                return;
            }
            ChangeSharing(false, false, false, done);
            return;
        }
        if (Settings.ShareCodexChats)
        {
            Prompt.Info("Turn off the old sharing first", "Chats are still shared the old way, in the main ChatGPT's folder. Turn that off first (the checkbox below), then turn this on.");
            done(false);
            return;
        }
        string text = "All windows, including the main ChatGPT, share local Codex chats and projects while this manager runs. "
            + "Each window keeps its own copies, so its chat list is in its own database (state_5.sqlite), which this app then changes, after a backup in "
            + $"{Path.Combine(Manager.Layout.SharingFolder, "backups")}.\n\n"
            + "• Live sync updates open profiles every few seconds. Busy conversations wait until Codex releases them.\n"
            + "• Repeated imports are combined. Duplicate files are kept in the backups folder.\n"
            + "• Continue a chat in one window at a time. If the same prompt got different answers, the longer verified history can replace the shorter one after a backup.\n"
            + "• Names sync automatically. Archive and deletion sync are separate options, off by default.\n"
            + "• A chat started with another ChatGPT account may be refused by OpenAI when continued.\n"
            + "• Each window holds a copy of every chat, so this takes disk space.\n\n"
            + "Turning this off keeps what each window got.";
        if (!Prompt.Confirm("Share local Codex projects and chats?", text, "Share"))
        {
            done(false);
            return;
        }
        ChangeSharing(true, false, false, done);
    }

    public void SetOptions(bool archives, bool deletions, Action<bool> done)
    {
        if (Busy != null || !Settings.SyncCodexChats || Settings.ShareCodexChats) { done(false); return; }
        bool archive = archives != Settings.SyncArchives;
        bool enabling = archive ? archives : deletions;
        string text = !enabling
            ? "The manager will try to reverse changes it made in other profiles. Local actions in the original window stay in place. Busy chats are retried automatically. Later edits, missing backups or an original deletion can prevent recovery."
            : archive
                ? "Archived chats will be copied between profiles. Archiving or unarchiving a conversation here will also change it in other windows. Existing differences are resolved using the latest archive or activity time. Turning this off tries to restore previous states. Newly copied chats stay."
                : "Deleting a chat removes its copies in other profiles, including open windows, even if they contain different replies. In open windows, the manager checks twice for the missing chat and its file. Turning this off tries to recover the copies the manager removed. ChatGPT's original deletion may be permanent. Backups keep chat content on disk.";
        if (archives && deletions) text += "\n\nAll three options also sync pins, project assignments and sections. Those changes stay when you turn an option off.";
        if (!Prompt.Confirm(enabling ? (archive ? "Sync archived chats?" : "Sync chat deletions?") : "Stop syncing and try to undo changes?",
            text, enabling ? "Enable Sync" : "Stop and Restore")) { done(false); return; }
        ChangeSharing(true, archives, deletions, done);
    }

    void ChangeSharing(bool share, bool archives, bool deletions, Action<bool> done)
    {
        var old = (Settings.SyncCodexChats, Settings.SyncArchives, Settings.SyncDeletions);
        PerformThen("Updating chat sharing…", progress =>
        {
            (Settings.SyncCodexChats, Settings.SyncArchives, Settings.SyncDeletions) = (share, archives, deletions);
            Settings.SaveChecked();
            Manager.SyncArchives = archives;
            Manager.SyncDeletions = deletions;
            if (!share) return Manager.DisableSync();
            return old.SyncCodexChats ? Manager.SyncNow(progress) : Manager.EnableSync(progress);
        }, (message, failure) =>
        {
            if (failure != null)
            {
                (Settings.SyncCodexChats, Settings.SyncArchives, Settings.SyncDeletions) = old;
                (Manager.SyncChats, Manager.SyncArchives, Manager.SyncDeletions) = old;
                Settings.Save();
            }
            if (message != null) Prompt.Info(share ? "Chat sharing updated" : "Chats are no longer shared", message);
            done(failure == null);
        });
    }

    /// <summary>Tidies up what sharing chats left behind, closing the accounts' windows first when the person agrees.
    /// <paramref name="done"/> hears, on the UI thread, whether it ran to the end.</summary>
    public void CleanUpAfterSharing(Action<bool> done)
    {
        if (Busy != null)
        {
            AccountManager.AppendLog($"Didn't clean up after sharing chats: busy ({Busy})", Manager.Layout.LogFile);
            Prompt.Info("Wait a moment", $"The app is busy ({Busy.TrimEnd('…')}). Click Clean Up again when it is done.");
            done(false);
            return;
        }
        // As last seen; the manager checks again before changing anything.
        if (Snapshot?.Main.Pid is int mainPid)
        {
            AccountManager.AppendLog($"Didn't clean up after sharing chats: the main ChatGPT runs (process {mainPid})", Manager.Layout.LogFile);
            Prompt.Info("Quit the main ChatGPT first",
                $"The main ChatGPT runs (process {mainPid}). Cleaning up changes the main ChatGPT's chat folders, so it must not be running. Closing its window only hides it in the notification area: quit it from its icon there, then click Clean Up again.");
            done(false);
            return;
        }
        var open = Snapshot?.OpenAccounts ?? new();
        string text = "This tidies up what sharing chats left behind:\n\n"
            + "• A chat the main ChatGPT or an account lists, that another window moved away (archiving moves a chat), is put back where it looks for it.\n"
            + "• The accounts' chats in the main ChatGPT's folder, which it doesn't list, go to the Recycle Bin, each only once an account's own folder is checked to hold all of it. One that differs from every account's copy is set aside instead.\n"
            + "• A second copy of a chat a window lists elsewhere, left by archiving, goes to the Recycle Bin too, once checked the same way.\n\n"
            + "An account's chats its ChatGPT lists in the main ChatGPT's folder are first pointed at its own folder, after a backup of its database. Other chats a window lists stay where they are, other accounts' chats it lists too.";
        if (open.Count > 0)
            text += $"\n\n{AccountManager.List(open.Select(s => $"“{s.DisplayName}”").ToList())} {(open.Count == 1 ? "is" : "are")} open and will be closed first.";
        if (!Prompt.Confirm("Clean up after sharing chats?", text, open.Count > 0 ? "Close Windows and Clean Up" : "Clean Up"))
        {
            AccountManager.AppendLog("Didn't clean up after sharing chats: cancelled", Manager.Layout.LogFile);
            done(false);
            return;
        }
        PerformThen("Cleaning up…", progress =>
        {
            if (open.Count > 0) Manager.CloseAll(progress);
            return Manager.CleanUpAfterSharing(progress);
        }, (message, failure) =>
        {
            if (message != null) Prompt.Info("Cleaned up after sharing chats", message);
            done(failure == null);
        });
    }

    /// <summary>Finishes sharing chats that was cut short and shares projects among the closed windows, in the
    /// background.</summary>
    public void Reconcile() => work.StartNew(() =>
    {
        try { Manager.Reconcile(); }
        catch (Exception e) { AccountManager.AppendLog($"Couldn't finish sharing chats: {e.Message}", Manager.Layout.LogFile); }
    });

    public void ShowFolder(AccountStatus status) => Reveal(status.Folder);

    public void ShowAccountsFolder()
    {
        Directory.CreateDirectory(Manager.Layout.Home);
        Reveal(Manager.Layout.Home);
    }

    public void ShowMainFolder() => Reveal(Manager.Layout.MainCodexHome);

    public void OpenLog()
    {
        if (File.Exists(Manager.Layout.LogFile))
            Process.Start(new ProcessStartInfo(Manager.Layout.LogFile) { UseShellExecute = true });
        else
            Prompt.Info("No activity yet", "The log starts when the first account is added or opened.");
    }

    static void Reveal(string path)
    {
        if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
    }

    void Perform(string? label, Action<Action<string>> action) =>
        PerformThen(label, progress => { action(progress); return null; }, null);

    /// <summary>Runs <paramref name="action"/> on the background queue, then hands its message (or failure, already
    /// shown) to <paramref name="finished"/> on the UI thread.</summary>
    void PerformThen(string? label, Func<Action<string>, string?> action, Action<string?, Exception?>? finished)
    {
        if (Busy != null) return;
        Busy = label ?? "Working…";
        Changed?.Invoke();
        work.StartNew(() =>
        {
            Exception? failure = null;
            string? message = null;
            try { message = action(text => Post(() => Busy = text)); }
            catch (Exception e) { failure = e; }
            Post(() =>
            {
                Busy = null;
                Refresh();
                RefreshSizes();
                if (failure != null) Prompt.Error(failure);
                finished?.Invoke(message, failure);
            });
        });
    }
}
