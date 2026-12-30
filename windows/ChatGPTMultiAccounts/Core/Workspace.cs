using System.Text.Json;
using System.Text.RegularExpressions;
using System.Diagnostics;
namespace ChatGPTMultiAccounts.Core;

public sealed partial class AccountManager
{
    public const string Original = "original-main";
    string StatePath => Path.Combine(Layout.Home, "main-slot.json");
    string Journal => Path.Combine(Layout.Home, "pending-switch.json");
    record Slots(string From, string To);
    static string SafeId(string id) => id==Original || Regex.IsMatch(id, @"\A[a-z0-9]{6}\z") ? id :
        throw new MultiException("账号目录标识无效，已停止切换。");
    string Slot => !File.Exists(StatePath) ? Original : SafeId(JsonSerializer.Deserialize<string>(File.ReadAllText(StatePath)) ?? "");
    string HomeFor(string id) => Layout.CodexHome(new Account{Id=SafeId(id)});
    static string Auth(string home) => Path.Combine(home,SignIn.File);
    static void Physical(string path)
    {
        if(new FileInfo(path).LinkTarget!=null || ((File.Exists(path)||Directory.Exists(path)) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0))
            throw new MultiException("登录路径包含链接，已停止切换。");
    }
    void ValidateHome(string id)
    {
        Physical(Layout.Home);
        Physical(Path.Combine(Layout.Home,SafeId(id)));
        Physical(HomeFor(id));
        Physical(Auth(HomeFor(id)));
        Physical(Layout.MainCodexHome);
        Physical(Auth(Layout.MainCodexHome));
        if(!string.Equals(Path.GetPathRoot(Path.GetFullPath(Layout.Home)),Path.GetPathRoot(Path.GetFullPath(Layout.MainCodexHome)),StringComparison.OrdinalIgnoreCase))
            throw new MultiException("两个登录目录必须位于同一个磁盘。");
    }
    static void Check(string home,string? expected)
    {
        var sign=SignIn.Read(home);
        if (expected==null || sign?.Mode!="chatgpt" || sign.Identity!=expected)
            throw new MultiException("登录已变更或不可用。请检查两边的登录状态后重试。");
    }

    // Share the CLI lock names instead of treating every running editor as a writer.
    sealed class LoginLease : IDisposable
    {
        readonly List<FileStream> handles=new();
        public void Dispose(){ foreach(var h in handles)h.Dispose(); handles.Clear(); }
        public static LoginLease Acquire(params string[] homes)
        {
            var lease=new LoginLease();
            var timer=Stopwatch.StartNew();
            for(;;)
            {
                try
                {
                    foreach(string home in homes.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(h=>h,StringComparer.OrdinalIgnoreCase))
                    {
                        if(!Directory.Exists(home))continue;
                        foreach(var name in new[]{"auth.lock","auth.json.lock"})
                        {
                            var path=Path.Combine(home,name);
                            Physical(path);
                            var h=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
                            lease.handles.Add(h);
                            h.Lock(0,1);
                        }
                        if(File.Exists(Auth(home))){
                            using var probe=new FileStream(Auth(home),FileMode.Open,FileAccess.Read,FileShare.None);
                        }
                    }
                    return lease;
                }
                catch(IOException ex) when((ex.HResult & 65535) is 32 or 33)
                {
                    lease.Dispose();
                    if(timer.Elapsed.TotalSeconds>=8)throw new MultiException("登录文件持续被占用。请等登录或刷新完成后重试。");
                    Thread.Sleep(200);
                }
                catch{lease.Dispose();throw;}
            }
        }
    }
    internal void ProbeLocks(string to)
    {
        ValidateHome(to);
        using var lease=LoginLease.Acquire(Layout.MainCodexHome,HomeFor(to));
    }

    void Transfer(string from,string to,string previous,string next)
    {
        ValidateHome(from);ValidateHome(to);
        if(from==to || File.Exists(Journal)) throw new MultiException("存在未完成的切换，请重新打开切号器。");
        string main=Auth(Layout.MainCodexHome), back=Auth(HomeFor(from)), target=Auth(HomeFor(to));
        Directory.CreateDirectory(HomeFor(from));
        ValidateHome(from);
        using var lease=LoginLease.Acquire(Layout.MainCodexHome,HomeFor(to),HomeFor(from));
        Idle(to);
        Check(Layout.MainCodexHome,previous); Check(HomeFor(to),next);
        if(Files.Exists(back)) throw new MultiException("当前账号的原目录已有登录信息。为避免覆盖，已停止切换。");
        Files.WriteAtomically(Journal,JsonSerializer.Serialize(new Slots(from,to)));
        try
        {
            // Windows replaces the live login and keeps the previous file in its own slot.
            for(int attempt=0;;attempt++){
                try{File.Replace(target,main,back);break;}
                catch(IOException io) when ((io.HResult & 65535) is 32 or 33 && attempt<15 && !Files.Exists(back) && File.Exists(target) && File.Exists(main))
                { Thread.Sleep(150); Check(Layout.MainCodexHome,previous);Check(HomeFor(to),next); }
            }
            Check(Layout.MainCodexHome,next); Check(HomeFor(from),previous);
            Files.WriteAtomically(StatePath,JsonSerializer.Serialize(to));
        }
        catch
        {
            RecoverCore();
            throw;
        }
        File.Delete(Journal);
    }

    void RecoverCore()
    {
        if(!File.Exists(Journal))return;
        var j=JsonSerializer.Deserialize<Slots>(File.ReadAllText(Journal)) ?? throw new MultiException("无法读取切换记录。");
        ValidateHome(j.From);ValidateHome(j.To);
        string main=Auth(Layout.MainCodexHome), back=Auth(HomeFor(j.From)), target=Auth(HomeFor(j.To));
        if(Slot==j.From)
        {
            if(File.Exists(back))
            {
                if(!File.Exists(target) && File.Exists(main)) File.Move(main,target);
                if(!File.Exists(main) && File.Exists(target)) File.Move(back,main);
            }
            if(File.Exists(back)||!File.Exists(target)||!File.Exists(main))throw new MultiException("登录文件有冲突，已保留原文件，请检查后再试。");
        }
        else if(Slot!=j.To || File.Exists(target)||!File.Exists(main)||!File.Exists(back))
            throw new MultiException("登录文件与切换记录不符，未覆盖任何登录。");
        File.Delete(Journal);
    }
    public void RecoverIfNeeded()
    {
        if(!File.Exists(Journal)) return;
        WithLock(()=>{ if(chatgpt.AnyInstanceRunning())throw new MultiException("上次切换尚未完成，请退出 ChatGPT 后重新打开切号器。");
            var j=JsonSerializer.Deserialize<Slots>(File.ReadAllText(Journal)) ?? throw new MultiException("切换记录无效。");
            ValidateHome(j.From);ValidateHome(j.To);
            using var lease=LoginLease.Acquire(Layout.MainCodexHome,HomeFor(j.From),HomeFor(j.To));
            RecoverCore();return 0;});
    }
    void Idle(string to)
    {
        if(chatgpt is SystemChatGPTControl real)real.Invalidate();
        if(chatgpt.MainPid()!=null || chatgpt.PidUsing(Layout.DataFolder(new Account{Id=to}))!=null)
            throw new MultiException("相关窗口仍在运行，未更改登录。");
    }
    public void Switch(AccountStatus selected,string? expected,Guid? thread,Action<string> progress)
    {
        string step="核对账号";
        try{ SwitchCore(selected,expected,thread,phase=>{step=phase; progress(phase);}); }
        catch (Exception err){
            var detail=err is MultiException && !err.Message.Contains('@') && !err.Message.Contains('\\') ? " · "+err.Message.Split('。')[0] : "";
            Log($"切换未完成 · {step} · {err.GetType().Name} ({err.HResult:X8}){detail}");
            throw;
        }
    }
    void SwitchCore(AccountStatus selected,string? expected,Guid? thread,Action<string> progress) => WithLock(() =>
    {
        RequireChatGPT();
        if(chatgpt is SystemChatGPTControl desktopBefore)desktopBefore.Invalidate();
        string from=Slot, to=SafeId(selected.Id);
        var snap=Snapshot();
        var dest=snap.Accounts.SingleOrDefault(x=>x.Id==to);
        if(dest==null || selected.SignIn?.Identity is not string next || expected==null || expected==next)
            throw new MultiException("请选择另一个已登录的账号。");
        ValidateHome(from);ValidateHome(to);
        if(Files.Exists(Auth(HomeFor(from))))throw new MultiException("账号目录已有其他登录，已取消操作。");
        progress("正在检查登录文件…");
        ProbeLocks(to);
        Check(Layout.MainCodexHome,expected);Check(HomeFor(to),next);
        if(chatgpt is SystemChatGPTControl desktop)desktop.Invalidate();
        snap=Snapshot();
        dest=snap.Accounts.Single(x=>x.Id==to);
        progress("正在退出相关窗口…");
        if(dest.Pid is int extra && !chatgpt.Quit(extra,QuitTimeout))throw DidNotQuit("独立窗口");
        bool changed=false;
        try
        {
            if(snap.Main.Pid is int main && !chatgpt.Quit(main,QuitTimeout)) throw DidNotQuit("主窗口");
            Idle(to);
            progress("正在切换主空间账号…");
            Transfer(from,to,expected,next); changed=true;
            progress("正在读取原工作空间…");
            LaunchMainThread(thread);
            var deadline=DateTime.UtcNow+LaunchTimeout;
            while(chatgpt.MainPid()==null && DateTime.UtcNow<deadline)Thread.Sleep(200);
            if(chatgpt.MainPid()==null)throw new MultiException("主窗口启动超时。");
            if(chatgpt is SystemChatGPTControl verify){
                Thread.Sleep(1800);
                verify.Invalidate();
                if(verify.MainPid()==null)throw new MultiException("主窗口在启动后退出，正在恢复之前的登录。");
                if(SignIn.Read(Layout.MainCodexHome)?.Identity!=next)
                    throw new MultiException("主窗口的登录未通过核对，请先检查 ChatGPT 内显示的账号，暂时不要发送消息。");
            }
            var index=LocalTasks.Summary(Layout.MainCodexHome);
            Log($"已切换账号，沿用原工作空间 · {index.Label}");
        }
        catch
        {
            if(chatgpt is SystemChatGPTControl sys)sys.Invalidate();
            if(chatgpt.MainPid()==null && !File.Exists(Journal))
            {
                if(changed){Idle(to);Transfer(to,from,next,expected);}
                if(snap.Main.Running)try{chatgpt.LaunchMain();}catch{}
            }
            throw;
        }
        return 0;
    });

    public void LaunchMainThread(Guid? id)
    {
        if(id.HasValue && chatgpt is SystemChatGPTControl real) real.LaunchThread(id.Value);
        else OpenMain();
    }
}

public sealed partial class SystemChatGPTControl
{
    public void Invalidate(){ lock(gate)cache=null; }
    public void LaunchThread(Guid id)
    {
        var info=MainLaunchInfo();
        info.ArgumentList.Add($"codex://threads/{id:D}");
        Start(info);
    }
    internal ProcessStartInfo MainLaunchInfo()
    {
        var info=LaunchInfo();
        // Use the original Codex home, with Desktop's normal user-data path and instance lock.
        info.Environment[ChatGPTApp.CodexHomeVariable]=Path.GetFullPath(layout.MainCodexHome);
        return info;
    }
}
