namespace ChatGPTMultiAccounts.App;

sealed class SettingsForm : Form
{
    public SettingsForm(AppModel model)
    {
        var settings = model.Settings;
        Text = "Settings";
        Icon = Theme.AppIcon();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = Theme.Body;
        BackColor = Theme.Window;
        ForeColor = Theme.Text;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(668, 780);
        MinimumSize = new Size(460, 360);
        Padding = new Padding(20);

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Dock = DockStyle.Fill };

        Label Section(string text) => new() { Text = text, Font = Theme.Heading, AutoSize = true, Margin = new Padding(0, 10, 0, 4) };
        Label Note(string text) => new() { Text = text, AutoSize = true, ForeColor = Theme.Secondary, MaximumSize = new Size(470, 0), Margin = new Padding(20, 0, 0, 6) };
        CheckBox Check(string text, bool value, Action<bool> set)
        {
            var box = new CheckBox { Text = text, Checked = value, AutoSize = true, Margin = new Padding(0, 4, 0, 2) };
            box.CheckedChanged += (_, _) => { set(box.Checked); settings.Save(); };
            return box;
        }

        layout.Controls.Add(Section("This app"));
        layout.Controls.Add(Check("Keep running in the tray when closed", settings.KeepInTray, v => settings.KeepInTray = v));
        layout.Controls.Add(Check("Use account colors around avatars", settings.AvatarThemeRing, v =>
        {
            settings.AvatarThemeRing = v;
            model.RefreshColors();
        }));
        var alerts = Check("Show clickable account alerts", settings.AccountAlerts, v => settings.AccountAlerts = v);
        var previews = Check("Show chat titles and reply previews", settings.AlertPreviews, v => settings.AlertPreviews = v);
        previews.Margin = new Padding(20, 2, 0, 2);
        previews.Enabled = alerts.Checked;
        alerts.CheckedChanged += (_, _) => previews.Enabled = alerts.Checked;
        layout.Controls.Add(alerts);
        layout.Controls.Add(previews);
        layout.Controls.Add(Note("Alerts use the account’s theme and raise its existing window. To prevent a second ChatGPT window, turn off ChatGPT in Windows Settings → System → Notifications. This affects all native ChatGPT alerts, even when the manager is closed."));

        layout.Controls.Add(Section("Startup"));
        bool startup = false;
        try { startup = AppSettings.StartWithWindows; } catch { }
        var openAll = Check("Then open every signed-in account", settings.OpenAllAtStartup, v => settings.OpenAllAtStartup = v);
        openAll.Margin = new Padding(20, 2, 0, 2);
        openAll.Enabled = startup;
        var startBox = new CheckBox { Text = "Start ChatGPT Multi-Accounts with Windows", Checked = startup, AutoSize = true, Margin = new Padding(0, 4, 0, 2) };
        startBox.CheckedChanged += (_, _) =>
        {
            try { AppSettings.StartWithWindows = startBox.Checked; openAll.Enabled = startBox.Checked; }
            catch (Exception e) { Prompt.Error(e); }
        };
        layout.Controls.Add(startBox);
        layout.Controls.Add(openAll);
        layout.Controls.Add(Note("The manager starts in the notification area. Open All also starts the main ChatGPT."));

        layout.Controls.Add(Section("Data"));
        var paths = Note("");
        string DataNote() => (settings.ShareCodexChats
                ? "Each account keeps its own sign-in and settings in its folder; every window's local Codex chats are kept in the main ChatGPT's folder, which this app writes to."
                : settings.SyncCodexChats
                    ? "Each account keeps its own sign-in and local copies of shared chats."
                    : "Each account keeps its own sign-in, chats and settings.")
            + $"\nAccounts: {model.Manager.Layout.Home}\nMain ChatGPT: {model.Manager.Layout.MainCodexHome}";

        var sync = new CheckBox
        {
            Text = "Share local Codex projects and chats between all windows", Checked = settings.SyncCodexChats,
            AutoSize = true, Margin = new Padding(0, 4, 0, 2),
        };
        var archives = new CheckBox { Text = "Sync archiving and unarchiving", AutoSize = true, Margin = new Padding(24, 4, 0, 2) };
        var deletions = new CheckBox { Text = "Sync chat deletions", AutoSize = true, Margin = new Padding(24, 4, 0, 4) };
        var syncNow = new Button { Text = "Sync Now", Margin = new Padding(20, 2, 0, 6) };
        Theme.StyleButton(syncNow);
        bool reverting = false;
        void SetAvailable(bool idle)
        {
            sync.Enabled = idle && !settings.ShareCodexChats;
            archives.Enabled = deletions.Enabled = syncNow.Enabled = sync.Enabled && settings.SyncCodexChats;
        }
        void Reflect(bool _)
        {
            if (sync.IsDisposed) return;
            reverting = true;
            sync.Checked = settings.SyncCodexChats;
            archives.Checked = settings.SyncArchives && sync.Checked;
            deletions.Checked = settings.SyncDeletions && sync.Checked;
            paths.Text = DataNote();
            SetAvailable(true);
            reverting = false;
        }
        void Change(object? sender, EventArgs e)
        {
            if (reverting) return;
            SetAvailable(false);
            if (sender == sync) model.SetSync(sync.Checked, Reflect);
            else model.SetOptions(archives.Checked, deletions.Checked, Reflect);
        }
        sync.CheckedChanged += Change;
        archives.CheckedChanged += Change;
        deletions.CheckedChanged += Change;
        syncNow.Click += (_, _) =>
        {
            SetAvailable(false);
            model.SyncNow(() => Reflect(true));
        };
        Reflect(true);
        layout.Controls.Add(sync);
        layout.Controls.Add(Note("Sync checks for changes when you switch windows and every few seconds in the background. Finish a turn before switching accounts. Busy chats retry automatically. You may need to reopen a cached chat."));
        layout.Controls.Add(archives);
        layout.Controls.Add(deletions);
        layout.Controls.Add(Note("All three options also sync pins, project assignments and sections. Turning an option off tries to undo archive changes or recover copies removed from other profiles. "
            + "Names, organization and copied chats stay. Original deletions can be permanent. Backups keep local copies."));
        layout.Controls.Add(syncNow);

        // Show legacy folder sharing only to users who still need to turn it off.
        var share = new CheckBox
        {
            Text = "Keep every window's chats in the main ChatGPT's folder (the old way of sharing)", Checked = settings.ShareCodexChats,
            Enabled = settings.ShareCodexChats, Visible = settings.ShareCodexChats, AutoSize = true, Margin = new Padding(0, 4, 0, 2),
        };
        var shareNote = Note("Doesn't work with ChatGPT 26.1215 and later. Turn it off: each account gets back its own chats, the folders it had "
            + "before (from the Recycle Bin) and the chats it started while it was on. Every account's window is closed first.");
        shareNote.Visible = settings.ShareCodexChats;
        // What sharing left behind, offered once it is off.
        var cleanupNote = Note("The old way of sharing left copies of the accounts' chats in the main ChatGPT's folder, and chats that archiving in one window moved "
            + "away from the others. Clean Up puts the moved chats back and sends the copies to the Recycle Bin, each only once an account's own "
            + "folder is checked to hold all of it. Quit the main ChatGPT first.");
        var cleanup = new Button { Text = "Clean Up After Sharing…", Margin = new Padding(20, 0, 0, 6) };
        Theme.StyleButton(cleanup);
        void ShowCleanup() => cleanup.Visible = cleanupNote.Visible = model.Manager.CleanupOffered;
        cleanup.Click += (_, _) =>
        {
            cleanup.Enabled = false;
            model.CleanUpAfterSharing(_ =>
            {
                if (cleanup.IsDisposed) return;
                cleanup.Enabled = true;
                ShowCleanup();
            });
        };
        share.CheckedChanged += (_, _) =>
        {
            if (reverting) return;
            share.Enabled = false;
            model.SetSharing(share.Checked, _ =>
            {
                if (share.IsDisposed) return;
                share.Enabled = settings.ShareCodexChats;
                reverting = true;
                share.Checked = settings.ShareCodexChats;
                reverting = false;
                share.Visible = shareNote.Visible = settings.ShareCodexChats;
                Reflect(true);
                ShowCleanup();
            });
        };
        layout.Controls.Add(share);
        layout.Controls.Add(shareNote);
        layout.Controls.Add(cleanupNote);
        layout.Controls.Add(cleanup);
        ShowCleanup();
        var folders = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 4, 0, 0) };
        foreach (var (title, action) in new (string, Action)[]
                 {
                     ("Accounts' Folders", model.ShowAccountsFolder),
                     ("Main ChatGPT's Folder", model.ShowMainFolder),
                     ("Activity Log", model.OpenLog),
                 })
        {
            var b = new Button { Text = title, Margin = new Padding(0, 0, 8, 0) };
            Theme.StyleButton(b);
            b.Click += (_, _) => action();
            folders.Controls.Add(b);
        }
        layout.Controls.Add(folders);
        paths.Text = DataNote();
        paths.Margin = new Padding(0, 8, 0, 0);
        layout.Controls.Add(paths);

        layout.Controls.Add(new Label
        {
            Text = $"ChatGPT Multi-Accounts {Application.ProductVersion.Split('+')[0]} for Windows · beta · AI Native Lab\nAn independent project, not affiliated with or endorsed by OpenAI. Sends nothing to OpenAI; sign-ins stay on this PC.",
            AutoSize = true, ForeColor = Theme.Secondary, Font = Theme.Small, MaximumSize = new Size(490, 0), Margin = new Padding(0, 16, 0, 8),
        });
        var close = new Button { Text = "Done", DialogResult = DialogResult.OK };
        Theme.StyleButton(close, prominent: true);
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(0, 10, 0, 0) };
        footer.Controls.Add(close);
        AcceptButton = close;
        CancelButton = close;
        Controls.Add(layout);
        Controls.Add(footer);
        void Fit()
        {
            int width = Math.Max(200, layout.Width - SystemInformation.VerticalScrollBarWidth - LogicalToDeviceUnits(8));
            layout.SuspendLayout();
            foreach (Control c in layout.Controls)
            {
                int room = Math.Max(100, width - c.Margin.Horizontal);
                if (c is CheckBox box)
                {
                    // AutoSize can return a single line even when MaximumSize clips the text.
                    box.AutoSize = false;
                    var size = TextRenderer.MeasureText(box.Text, box.Font, new Size(room - LogicalToDeviceUnits(26), int.MaxValue),
                        TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
                    box.Size = new Size(room, size.Height + LogicalToDeviceUnits(4));
                }
                else if (c is Label or FlowLayoutPanel) c.MaximumSize = new Size(room, 0);
            }
            layout.ResumeLayout();
        }
        layout.SizeChanged += (_, _) => Fit();
        DpiChanged += (_, _) => BeginInvoke(Fit);
        Load += (_, _) =>
        {
            var area = Screen.FromControl(this).WorkingArea;
            Height = Math.Min(Height, area.Height - LogicalToDeviceUnits(36));
            Width = Math.Min(Width, area.Width - LogicalToDeviceUnits(36));
            Fit();
        };
    }
}
