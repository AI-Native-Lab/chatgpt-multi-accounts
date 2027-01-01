using ChatGPTMultiAccounts.Core;

namespace ChatGPTMultiAccounts.App;

// Read notifications independently of live sync. A long first-time import must not
// block a click. All form creation and activation stays on the UI thread.
sealed class AccountNotifications(AppModel model) : IDisposable
{
    readonly NotificationMonitor monitor = new(DateTimeOffset.UtcNow);
    readonly CompletionMonitor completions = new(DateTimeOffset.UtcNow);
    readonly Dictionary<int, NoticeWindow> visible = new();
    bool reading;
    volatile bool stopped;
    long next, generation;

    public async void Poll()
    {
        if (stopped || reading || model.Snapshot is not { } snapshot || Environment.TickCount64 < next) return;
        next = Environment.TickCount64 + 500;
        reading = true;
        try
        {
            var pids = snapshot.NoticeSources.Keys.ToHashSet();
            foreach (var pid in visible.Keys.ToArray())
                if (!pids.Contains(pid) || !model.Settings.AccountAlerts) visible[pid].Close();
            if (pids.Count == 0) return;
            int foreground = Native.ForegroundPid();
            var homes = snapshot.OpenAccounts.ToDictionary(a => a.Pid!.Value, a => model.Manager.Layout.CodexHome(a.Account));
            if (snapshot.Main.Pid is int main) homes[main] = model.Manager.Layout.MainCodexHome;
            var content = new Dictionary<DesktopNotice, AlertContent>();
            var notices = await Task.Run(() =>
            {
                var now = DateTimeOffset.UtcNow;
                var result = monitor.Read(pids, now, snapshot.NoticeSources,
                    model.Settings.AccountAlerts ? homes : null, model.Settings.AlertPreviews);
                if (result.All(n => n.Kind != null) && snapshot.Accounts.All(a => a.Pid != foreground)
                    && monitor.Recover(foreground, snapshot.NoticeSources, now, model.Manager.IsNotificationLaunch,
                        WindowsToast.FindDelivery) is { } recovered && Native.ForegroundPid() == foreground)
                    result.Add(recovered);
                completions.Merge(result, homes, snapshot.NoticeSources, now, model.Settings.AccountAlerts);
                if (model.Settings.AccountAlerts)
                    foreach (var notice in result.Where(n => n.Kind != null))
                    {
                        var issuer = snapshot.Accounts.Find(a => a.Pid == notice.Pid);
                        string home = issuer == null ? model.Manager.Layout.MainCodexHome : model.Manager.Layout.CodexHome(issuer.Account);
                        content[notice] = AlertContent.Read(home, model.Settings.AlertPreviews ? notice :
                            notice with { Thread = null, Turn = null, CloudTitle = null }, Theme.Dark);
                    }
                return result;
            });
            if (stopped) return;
            if (notices.Any(n => n.Kind is "turn-complete" or "turn-result-ready")) model.OnReply();
            foreach (var notice in notices.OrderBy(n => n.Time))
            {
                var issuer = snapshot.Accounts.Find(x => x.Pid == notice.Pid);
                if (model.Snapshot?.NoticeSources.TryGetValue(notice.Pid, out var launched) != true ||
                    launched != snapshot.NoticeSources.GetValueOrDefault(notice.Pid)) continue;
                if (notice.Kind != null)
                {
                    if (content.TryGetValue(notice, out var details))
                    {
                        ShowNotice(notice.Pid, issuer, details, false, notice);
                        if (visible.ContainsKey(notice.Pid))
                            AccountManager.AppendLog($"Manager alert shown. Account {issuer?.Number.ToString() ?? "main"}, {notice.Kind}.",
                                model.Manager.Layout.LogFile);
                    }
                }
                else
                {
                    if (visible.TryGetValue(notice.Pid, out var old)) old.Close();
                    OpenNative(notice, issuer?.Account, Interlocked.Increment(ref generation));
                }
            }
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine(e.GetType().Name); }
        finally { reading = false; }
    }

    async void OpenNative(DesktopNotice click, Account? account, long request)
    {
        try
        {
            int pid = click.Pid;
            var guard = new NotificationFocus(pid, click.Time, Native.LastInputTick());
            bool Current() => !stopped && generation == request && model.Snapshot?.NoticeSources.ContainsKey(pid) == true;
            if (!Current() || DateTimeOffset.UtcNow - click.Time > NotificationFocus.Lifetime ||
                !model.Manager.FocusNotification(pid, account)) return;
            FollowReply(click, account, request);
            bool corrected = false;
            int initial = Native.ForegroundPid();
            while (Current() && DateTimeOffset.UtcNow - click.Time < NotificationFocus.Lifetime)
            {
                await Task.Delay(180);
                if (!Current()) return;
                int foreground = Native.ForegroundPid();
                if (!guard.Candidate(foreground, DateTimeOffset.UtcNow)) continue;
                uint? input = Native.LastInputTick();
                var activation = await Task.Run(() => model.Manager.IdentifyDefault(foreground, click.Time));
                if (!Current() || foreground != Native.ForegroundPid()) continue;
                if (activation == DefaultActivation.Other && initial == foreground && initial != pid)
                {
                    initial = 0;
                    continue;
                }
                if (!guard.Restore(activation, DateTimeOffset.UtcNow, input, Native.LastInputTick())) break;
                if (!model.Manager.FocusNotification(pid, account, allowReopen: false)) break;
                corrected = true;
            }
            if (Current())
                AccountManager.AppendLog($"Native alert opened. Default focus retried: {corrected}. Issuer foreground: {Native.ForegroundPid() == pid}",
                    model.Manager.Layout.LogFile);
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine(e.GetType().Name); }
    }

    internal void Test(AccountStatus issuer)
    {
        if (issuer.Pid is int pid) ShowNotice(pid, issuer, AlertContent.Read(
            model.Manager.Layout.CodexHome(issuer.Account), new(pid, "test", DateTimeOffset.UtcNow), Theme.Dark), true);
    }

    void FollowReply(DesktopNotice click, Account? account, long request)
    {
        if (NotificationScroll.Target(click) is not { } target) return;
        var layout = model.Manager.Layout;
        string home = account == null ? layout.MainCodexHome : layout.CodexHome(account);
        bool Current() => !stopped && Interlocked.Read(ref generation) == request;
        _ = Task.Run(() => ChatScroll.Follow(click.Pid, home, target, Current, layout.LogFile));
    }

    void ShowNotice(int pid, AccountStatus? issuer, AlertContent content, bool test, DesktopNotice? notice = null)
    {
        if (visible.TryGetValue(pid, out var old)) old.Close();
        async void Focus()
        {
            try
            {
                long request = Interlocked.Increment(ref generation);
                // A local deep link also restores a hidden window. Sending a plain
                // activation first would race it and can land on the wrong screen.
                bool navigated = false;
                if (!test && notice?.Thread is string thread)
                {
                    try { navigated = await Task.Run(() => model.Manager.OpenNotificationChat(pid, issuer?.Account, thread)); }
                    catch (Exception e) { System.Diagnostics.Debug.WriteLine(e.GetType().Name); }
                    if (stopped || request != generation) return;
                    AccountManager.AppendLog("Account alert local chat requested: " + navigated, model.Manager.Layout.LogFile);
                }
                if (navigated || model.Manager.FocusNotification(pid, issuer?.Account))
                {
                    if (!test && notice != null && (navigated || notice.CloudThread != null))
                        FollowReply(notice, issuer?.Account, request);
                    AccountManager.AppendLog((test ? "Test" : "Account") + " alert activated. Issuer foreground: " +
                        (Native.ForegroundPid() == pid), model.Manager.Layout.LogFile);
                }
            }
            catch (Exception e) { System.Diagnostics.Debug.WriteLine(e.GetType().Name); }
        }
        if (!model.Settings.AccountAlerts && !test) return;
        string account = issuer == null ? "Main account" : issuer.Account.Name ?? $"Account {issuer.Number}";
        var window = visible[pid] = new NoticeWindow(pid, account, content, Focus, DismissAll, test);
        window.FormClosed += (_, _) => { visible.Remove(pid); Arrange(); };
        window.Show();
        Arrange();
    }

    void Arrange()
    {
        var area = Screen.PrimaryScreen!.WorkingArea;
        int bottom = area.Bottom - 14;
        foreach (var form in visible.Values.Reverse())
        {
            bottom -= form.Height;
            form.Place(area.Right - form.Width - 14, Math.Max(area.Top, bottom));
            bottom -= 8;
        }
    }

    void DismissAll()
    {
        foreach (var form in visible.Values.ToArray()) form.Close();
    }

    public void Dispose()
    {
        stopped = true;
        DismissAll();
    }

}
