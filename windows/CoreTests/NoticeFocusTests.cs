using System.Runtime.InteropServices;
using System.Windows.Forms;
using ChatGPTMultiAccounts.App;
using ChatGPTMultiAccounts.Core;

// Run with --notice-focus. Use an isolated desktop so the test itself never
// activates a window or injects keystrokes into the user's desktop.
static class NoticeFocusTests
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern IntPtr GetFocus();
    [DllImport("user32.dll")] static extern IntPtr GetActiveWindow();
    [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr window, int msg, IntPtr w, IntPtr l);

    public static int Run()
    {
        var desktop = CreateDesktop("NoticeTest" + Guid.NewGuid().ToString("N"), 0, 0, 0, 0xC7, 0);
        if (desktop == 0) throw new System.ComponentModel.Win32Exception();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (!SetThreadDesktop(desktop)) throw new System.ComponentModel.Win32Exception();
                Verify();
                VerifyRowIsolation();
            }
            catch (Exception e) { failure = e; }
        });
        // Initializing an STA would create a COM window before SetThreadDesktop.
        try { thread.Start(); thread.Join(); }
        finally { CloseDesktop(desktop); }
        if (failure != null) { Console.Error.WriteLine(failure); return 1; }
        Console.WriteLine("Notification focus and concurrent account row checks passed.");
        return 0;
    }

    static void VerifyRowIsolation()
    {
        using var temp = new TemporaryFolder();
        var layout = new Layout { Home = temp.Path, MainCodexHome = Path.Combine(temp.Path, "profile") };
        var fake = new FakeChatGPT(layout) { MainRunning = true, AllowMainQuit = true };
        var manager = new AccountManager(layout, fake);
        var other = new Account { Id = "second" };
        ChatGPTMultiAccounts.Core.Registry.Save([other], layout.AccountsFile);
        fake.Running[layout.DataFolder(other)] = 1001;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int calls = 0;
        fake.BeforeQuit = _ =>
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(6))) throw new TimeoutException();
        };
        var model = new AppModel(manager, new AppSettings());
        model.RefreshNow(false);
        void PumpUntil(Func<bool> done)
        {
            long end = Environment.TickCount64 + 4000;
            while (!done() && Environment.TickCount64 < end) { Application.DoEvents(); Thread.Sleep(10); }
            if (!done()) throw new Exception("Timed out waiting for an account row.");
        }
        try
        {
            int main = fake.MainPid()!.Value;
            model.CloseMain(main);
            model.CloseMain(main);
            PumpUntil(() => entered.IsSet);
            if (model.Busy != null || !model.Pending("main") || model.Pending(other.Id) || calls != 1)
                throw new Exception("Close did not stay confined to the main row.");
            model.Open(model.Statuses.Single());
            PumpUntil(() => !model.Pending(other.Id));
            if (!fake.Raised.Contains(1001) || !model.Pending("main")) throw new Exception("Show waited for a different row.");
            release.Set();
            PumpUntil(() => !model.ChangingWindows && model.Snapshot?.Main.Running == false);
        }
        finally { release.Set(); model.StopBackground(); }
    }

    sealed class TemporaryFolder : IDisposable
    {
        public readonly string Path = Directory.CreateTempSubdirectory("cma-rows-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }

    static void Verify()
    {
        using var editor = new Form();
        var input = new TextBox();
        editor.Controls.Add(input);
        editor.Show();
        editor.Activate();
        input.Focus();
        int activated = 0, opened = 0, lost = 0;
        input.LostFocus += (_, _) => lost++;
        void Type(char ch)
        {
            Application.DoEvents();
            if (GetActiveWindow() != editor.Handle || GetFocus() != input.Handle || lost != 0 || activated != 0)
                throw new Exception($"Focus changed before {ch}: {lost} losses, {activated} banner activations.");
            SendMessageW(GetFocus(), 0x102, ch, 1); // WM_CHAR
        }
        NoticeWindow Show(int y)
        {
            var banner = new NoticeWindow(0, "Test", new AlertContent("Done", "Message"), () => opened++, () => {}, false);
            banner.Activated += (_, _) => activated++;
            banner.Show();
            banner.Place(340, y);
            int style = GetWindowLongW(banner.Handle, -20);
            if ((style & 0x08000008) != 0x08000008 ||
                SendMessageW(banner.Handle, 0x21, banner.Handle, 0x2010001) != 3)
                throw new Exception("Expected topmost, non-activating banner that accepts clicks.");
            return banner;
        }
        Type('a');
        using var first = Show(320);
        Type('b');
        using var second = Show(320);
        first.Place(340, 140);
        Type('c');
        var dismiss = second.Controls.OfType<Button>().Single(b => b.AccessibleName == "Dismiss");
        SendMessageW(dismiss.Handle, 0x201, 1, 0x50005);
        SendMessageW(dismiss.Handle, 0x202, 0, 0x50005);
        if (second.Visible) throw new Exception("Dismiss click was lost.");
        first.Place(340, 320);
        Type('d');
        first.Close();
        Type('e');
        if (input.Text != "abcde" || opened != 0) throw new Exception("Typing interrupted or account opened unexpectedly.");
        using var last = Show(320);
        SendMessageW(last.Handle, 0x201, 1, 0x50005);
        SendMessageW(last.Handle, 0x202, 0, 0x50005);
        if (opened != 1 || last.Visible) throw new Exception("Banner click should open the account exactly once.");
    }
}
