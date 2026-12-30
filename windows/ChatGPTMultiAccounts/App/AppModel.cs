using System.Diagnostics;
using ChatGPTMultiAccounts.Core;

namespace ChatGPTMultiAccounts.App;

/// <summary>The state the window and the tray menu show, and every action they offer. Anything that reads the
/// accounts or starts and quits ChatGPT runs on one background queue, one thing at a time; the UI hears about it on
/// its thread.</summary>
sealed class AppModel
{
    public Snapshot? Snapshot { get; private set; }
    public LocalTasks.IndexSummary Space {get; private set;} = new(-1,-1,null);
    DateTime lastIndex;
    public string? Problem { get; private set; }
    public string? Busy { get; private set; }
    public Dictionary<string, long> Sizes { get; private set; } = new();
    public event Action? Changed;

    public readonly AccountManager Manager;
    public readonly AppSettings Settings;
    readonly SynchronizationContext ui;
    readonly TaskFactory work = new(new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler);
    bool refreshing;

    public AppModel(AccountManager manager, AppSettings settings)
    {
        Manager = manager;
        Settings = settings;
        ui = SynchronizationContext.Current as WindowsFormsSynchronizationContext
             ?? throw new InvalidOperationException("请在窗口初始化后从界面线程创建应用模型。");
    }

    public List<AccountStatus> Statuses => Snapshot?.Accounts ?? new();
    public int OpenCount => Snapshot?.OpenCount ?? 0;
    public bool Installed => Snapshot?.Main.Installed == true;

    public bool CanOpenAll => Snapshot is { } s && (s.ReadyToOpen.Count > 0 || (!s.Main.Running && s.Main.Installed));

    public string Headline
    {
        get
        {
            if (Snapshot == null) return Problem == null ? "Codex 切号器" : "无法读取账号信息";
            if (!Snapshot.Main.Installed) return "未安装 ChatGPT";
            return Snapshot.OpenCount switch
            {
                0 => "暂无打开的账号",
                1 => "已打开 1 个账号",
                var n => $"已打开 {n} 个账号",
            };
        }
    }

    public string Subheadline
    {
        get
        {
            if (Snapshot == null) return Problem ?? "";
            if (!Snapshot.Main.Installed) return "请从微软商店安装 ChatGPT 桌面版，并启动一次。";
            var parts = new List<string> { $"当前账号　{Snapshot.Main.SignIn?.Email ?? "未登录"}{(Snapshot.Main.Running ? "" : "（未打开）")}" };
            int open = Snapshot.OpenAccounts.Count;
            if (open > 0) parts.Add(open == 1 ? "另有 1 个已打开" : $"另有 {open} 个已打开");
            int closed = Snapshot.Accounts.Count - open;
            if (closed > 0) parts.Add($"{closed} 个已关闭");
            return string.Join(" · ", parts);
        }
    }

    void Post(Action action) => ui.Post(_ => { action(); Changed?.Invoke(); }, null);

    public void Refresh()
    {
        if (refreshing || Busy!=null) return;
        refreshing = true;
        work.StartNew(() =>
        {
            Snapshot? snapshot = null;
            string? problem = null;
            try
            {
                snapshot = Manager.Snapshot();
                // A copy of ChatGPT takes the browser extension over some seconds after it starts.
                if (snapshot.OpenAccounts.Count > 0) Manager.KeepBrowserExtensionWithMain();
            }
            catch (Exception e) { problem = e.Message; }
            var summary=DateTime.UtcNow-lastIndex>TimeSpan.FromSeconds(8)?LocalTasks.Summary(Manager.Layout.MainCodexHome):null;
            Post(() => { if(summary!=null){Space=summary;lastIndex=DateTime.UtcNow;} Snapshot = snapshot; Problem = problem; refreshing = false; });
        });
    }

    /// <summary>Reads everything at once and waits for it; used before drawing screenshots.</summary>
    public void RefreshNow()
    {
        Space=LocalTasks.Summary(Manager.Layout.MainCodexHome);
        try { Snapshot = Manager.Snapshot(); Problem = null; }
        catch (Exception e) { Snapshot = null; Problem = e.Message; }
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
        if (Prompt.Text("添加 ChatGPT 账号",
                "请在独立窗口登录另一个账号，再回到切号器点“切换账号”。新账号将沿用当前的本地工作空间。\n\n如果登录页自动选中了已用过的账号，请在新窗口的登录页退出，再选择另一个账号。\n\n账号备注（可选，留空时显示邮箱）",
                "例如，工作账号", "打开登录窗口", allowEmpty: true) is not string name) return;
        Perform("正在打开新的 ChatGPT 窗口…", _ => Manager.Add(name.Length == 0 ? null : name));
    }

    public void ContinueTask(AccountStatus? target=null)
    {
        if(Busy!=null || Snapshot==null)return;
        var expected=Snapshot.Main.SignIn?.Identity;
        if(target!=null && (expected==null || target.SignIn?.Identity==null || target.SignIn.Identity==expected)){
            Prompt.Info("请检查账号","需要在主窗口和独立窗口分别登录两个不同的 ChatGPT 账号。");return;
        }
        using var picker=new TaskPicker(Manager.Layout.MainCodexHome,target?.SignIn?.Email??target?.DisplayName);
        var result=Prompt.Owner is Form owner && owner.Visible?picker.ShowDialog(owner):picker.ShowDialog();
        if(result!=DialogResult.OK)return;
        var id=picker.Selected;
        if(target!=null) Perform("正在切换主空间账号…",progress=>Manager.Switch(target,expected,id,progress));
        else if(id.HasValue)Perform("正在打开本地任务…",_=>Manager.LaunchMainThread(id));
    }
    public void DirectSwitch(AccountStatus target)
    {
        if(Busy!=null || Snapshot==null)return;
        var old=Snapshot.Main.SignIn?.Identity;
        if(old==null || target.SignIn?.Identity==null || target.SignIn.Identity==old){
            Prompt.Info("请检查账号","请先分别登录两个不同的 ChatGPT 账号。");return;
        }
        var label=target.SignIn?.Email??target.DisplayName;
        if(!Prompt.Confirm($"切换到 {label}？",
            "将沿用原工作空间的项目和本地任务。切换会重启主窗口并关闭目标账号的独立窗口，正在运行的任务会中断。请先保存工作。\n\n共用此登录的命令行和编辑器也可能跟着换号。发送消息前请确认账号和内容。","切换账号"))return;
        Perform("正在切换账号…",progress=>Manager.Switch(target,old,null,progress));
    }
    public void OpenRecent()
    {
        if(Space.Recent is Guid id)Perform("正在打开最近任务…",_=>Manager.LaunchMainThread(id));
        else ContinueTask();
    }

    public void SelectAccount(AccountStatus status)
    {
        if(status.IsSignedIn)DirectSwitch(status);
        else if(status.Id!=AccountManager.Original)Open(status);
    }

    public void Open(AccountStatus status) =>
        Perform(status.IsOpen ? null : $"正在打开“{status.DisplayName}”…", _ => Manager.Open(status.Id));

    public void OpenAll() => Perform("正在打开所有账号…", progress => Manager.OpenAll(progress));

    public void Close(AccountStatus status) => Perform($"正在关闭“{status.DisplayName}”…", _ => Manager.Close(status.Id));

    public void CloseAll() => Perform("正在关闭其他账号的窗口…", progress => Manager.CloseAll(progress));

    public void OpenMain() => Perform(null, _ => Manager.OpenMain());

    public void Rename(AccountStatus status)
    {
        if (Prompt.Text($"重命名“{status.DisplayName}”", "新名称", status.DisplayName,
                initial: status.Account.Name ?? "") is not string name) return;
        Perform(null, _ => Manager.Rename(status.Id, name));
    }

    public void Remove(AccountStatus status)
    {
        if (!Prompt.Confirm($"移除“{status.DisplayName}”？",
                "该账号在这台电脑上的登录信息、聊天记录和设置将移至回收站。你的 ChatGPT 账号仍会保留。以后可以重新添加并登录。",
                "移至回收站")) return;
        Perform(null, _ => Manager.Remove(status.Id));
    }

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
            Prompt.Info("暂无活动记录", "添加或打开账号后，这里会开始记录操作。");
    }

    static void Reveal(string path)
    {
        if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
    }

    void Perform(string? label, Action<Action<string>> action)
    {
        if (Busy != null) return;
        Busy = label ?? "正在处理…";
        Changed?.Invoke();
        work.StartNew(() =>
        {
            Exception? failure = null;
            try { action(message => Post(() => Busy = message)); }
            catch (Exception e) { failure = e; }
            Post(() =>
            {
                lastIndex=DateTime.MinValue;
                Busy = null;
                Refresh();
                RefreshSizes();
                if (failure != null) Prompt.Error(failure);
            });
        });
    }
}
