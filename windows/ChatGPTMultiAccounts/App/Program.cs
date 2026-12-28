using ChatGPTMultiAccounts.Core;

namespace ChatGPTMultiAccounts.App;

static class Program
{
    const string InstanceName = "AINativeLab.ChatGPTMultiAccounts";

    [STAThread]
    static void Main(string[] args)
    {
        // One copy at a time: a second start brings the first one's window forward.
        using var mutex = new Mutex(true, InstanceName, out bool first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".Show");
        using var alert = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".TestAlert");
        if (!first)
        {
            if (args.Contains("--test-account-alert")) alert.Set();
            else show.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        // The model hands results to the UI through this; WinForms would only install it with the first window.
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        var layout = Layout.System();
        var manager = new AccountManager(layout);
        var settings = AppSettings.Load(layout.SettingsFile);
        manager.ShareChats = settings.ShareCodexChats;
        manager.SyncChats = settings.SyncCodexChats;
        manager.SyncArchives = settings.SyncArchives;
        manager.SyncDeletions = settings.SyncDeletions;
        var model = new AppModel(manager, settings);

        // --render-screenshot <file.png>: draws the main window as it is now and quits (for the README).
        int shot = Array.IndexOf(args, "--render-screenshot");
        if (shot >= 0 && shot + 1 < args.Length)
        {
            using var shotForm = new MainForm(model, startHidden: false, live: false);
            shotForm.StartPosition = FormStartPosition.Manual;
            shotForm.Location = new Point(-4000, -4000);
            shotForm.Show();
            model.RefreshNow();
            Application.DoEvents();
            using var bitmap = new Bitmap(shotForm.Width, shotForm.Height);
            shotForm.DrawToBitmap(bitmap, new Rectangle(Point.Empty, shotForm.Size));
            bitmap.Save(args[shot + 1], System.Drawing.Imaging.ImageFormat.Png);
            return;
        }

        // Finishes sharing (or unsharing) chats that was cut short, and shares projects among the closed windows.
        model.Reconcile();
        model.RefreshNow(includeSizes: false);

        bool background = args.Contains("--background");
        var form = new MainForm(model, startHidden: background);
        if (background && settings.OpenAllAtStartup) form.Load += (_, _) => model.OpenAll();

        var listener = new Thread(() =>
        {
            while (true)
            {
                int action = WaitHandle.WaitAny([show, alert]);
                try { form.BeginInvoke((Action)(action == 1 ? form.TestAccountAlert : form.ShowWindow)); } catch { return; }
            }
        }) { IsBackground = true };
        listener.Start();

        // A failure in a click handler shows as a message instead of closing the app.
        Application.ThreadException += (_, e) => Prompt.Error(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AccountManager.AppendLog($"Crash: {e.ExceptionObject}", layout.LogFile);
        Application.Run(form);
    }
}
