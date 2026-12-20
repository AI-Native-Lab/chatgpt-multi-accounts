using System.Diagnostics;
using ChatGPTMultiAccounts.Core;

namespace ChatGPTMultiAccounts.App;

/// <summary>The state the window and the tray menu show, and every action they offer. Anything that reads the
/// accounts or starts and quits ChatGPT runs on one background queue, one thing at a time; the UI hears about it on
/// its thread.</summary>
sealed class AppModel
{
    public Snapshot? Snapshot { get; private set; }
    public string? Problem { get; private set; }
    public string? Busy { get; private set; }
    public Dictionary<string, long> Sizes { get; private set; } = new();
    public event Action? Changed;

    public readonly AccountManager Manager;
    public readonly AppSettings Settings;
    readonly SynchronizationContext ui;
    readonly TaskFactory work = new(new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler);
    bool refreshing;
    readonly ProfileFocus focus = new();
    long nextRefresh;

    public AppModel(AccountManager manager, AppSettings settings)
    {
        Manager = manager;
        Settings = settings;
        ui = SynchronizationContext.Current as WindowsFormsSynchronizationContext
             ?? throw new InvalidOperationException("AppModel must be made on the UI thread, after WinForms is set up.");
    }

    public List<AccountStatus> Statuses => Snapshot?.Accounts ?? new();
    public int OpenCount => Snapshot?.OpenCount ?? 0;
    public bool Installed => Snapshot?.Main.Installed == true;

    public bool CanOpenAll => Snapshot is { } s && (s.ReadyToOpen.Count > 0 || (!s.Main.Running && s.Main.Installed));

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
        if (refreshing) return;
        long now = Environment.TickCount64;
        int pid = Settings.SyncCodexChats && !Settings.ShareCodexChats ? Native.ForegroundPid() : 0;
        if (focus.Entered(Snapshot, pid, now)) Refresh(pid);
        else if (now >= nextRefresh) Refresh();
    }

    public void Refresh(int? activatedPid = null)
    {
        if (refreshing) return;
        refreshing = true;
        nextRefresh = Environment.TickCount64 + 2000;
        var previous = Snapshot;
        work.StartNew(() =>
        {
            Snapshot? snapshot = null;
            string? problem = null;
            try
            {
                snapshot = Manager.Snapshot();
                if (previous != null && !Manager.ShareChats
                    && ((previous.Main.Running && !snapshot.Main.Running)
                        || previous.OpenAccounts.Any(old => snapshot.Accounts.Any(a => a.Id == old.Id && !a.IsOpen))))
                    Manager.OnWindowClosed();
                else Manager.SyncWhenChanged(snapshot, activatedPid);
                // A copy of ChatGPT takes the browser extension over some seconds after it starts.
                if (snapshot.OpenAccounts.Count > 0) Manager.KeepBrowserExtensionWithMain();
            }
            catch (Exception e) { problem = e.Message; }
            Post(() => { Snapshot = snapshot; Problem = problem; refreshing = false; });
        });
    }

    /// <summary>Read the account list for initial layout. Only screenshots need to wait for folder sizes.</summary>
    public void RefreshNow(bool includeSizes = true)
    {
        try { Snapshot = Manager.Snapshot(); Problem = null; }
        catch (Exception e) { Snapshot = null; Problem = e.Message; }
        if (includeSizes)
            foreach (var status in Snapshot?.Accounts ?? new())
                if (Manager.FolderSize(status) is long size) Sizes[status.Id] = size;
        Changed?.Invoke();
    }

    public void RefreshSizes()
    {
        Task.Run(() =>
        {
            var sizes = new Dictionary<string, long>();
            foreach (var status in Snapshot?.Accounts ?? new())
                if (Manager.FolderSize(status) is long size) sizes[status.Id] = size;
            Post(() => Sizes = sizes);
        });
    }

    // MARK: Actions

    public void Add()
    {
        if (Prompt.Text("Add a ChatGPT account",
                "A new ChatGPT window opens at its sign-in screen, next to your main ChatGPT, which keeps running. Sign in there with the other account; it then stays signed in, in its own window, as long as you like.\n\nIf the sign-in page goes straight to an account you already use here, log out on that page and sign in with the other one.\n\nName (optional; it is named after its email otherwise):",
                "For example: Work", "Open Sign-In Window", allowEmpty: true) is not string name) return;
        Perform("Opening a new ChatGPT window…", _ => Manager.Add(name.Length == 0 ? null : name));
    }

    public void Open(AccountStatus status) =>
        Perform(status.IsOpen ? null : $"Opening {status.DisplayName}…", _ => Manager.Open(status.Id));

    public void OpenAll() => Perform("Opening every account…", progress => Manager.OpenAll(progress));

    public void Close(AccountStatus status) => Perform($"Closing {status.DisplayName}…", _ => Manager.Close(status.Id));

    public void CloseAll() => Perform("Closing every account…", progress => Manager.CloseAll(progress));

    public void OpenMain() => Perform(null, _ => Manager.OpenMain());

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
            + "• Continue a chat in one window at a time. If two windows add to one chat, each keeps its own version.\n"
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
