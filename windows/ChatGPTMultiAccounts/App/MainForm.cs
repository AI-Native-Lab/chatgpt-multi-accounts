using System.Drawing.Drawing2D;
using ChatGPTMultiAccounts.Core;

namespace ChatGPTMultiAccounts.App;

/// <summary>The main window: the main ChatGPT, every other account, and which of them are open right now.</summary>
sealed class MainForm : Form
{
    readonly AppModel model;
    readonly Label headline = new() { AutoSize = true, Font = Theme.Title, ForeColor = Theme.Text };
    readonly Label subheadline = new() { AutoSize = true, ForeColor = Theme.Secondary };
    readonly Button closeAllButton = new() { Text = "Close All" };
    readonly Button openAllButton = new() { Text = "Open All" };
    readonly Button addButton = new() { Text = "+  Add Account" };
    readonly Button settingsButton = new() { Text = "Settings" };
    readonly BufferedList list = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
        Padding = new Padding(20, 16, 20, 20),
    };
    readonly NotifyIcon tray = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 250 };
    readonly System.Windows.Forms.Timer sizeTimer = new() { Interval = 600_000 };
    readonly ToolTip tips = new();
    sealed class BufferedList : FlowLayoutPanel
    {
        public BufferedList() { DoubleBuffered = true; }
        public bool RestoringFocus { get; set; }
        protected override Point ScrollToControl(Control activeControl) =>
            RestoringFocus ? AutoScrollPosition : base.ScrollToControl(activeControl);
    }
    bool quitting;
    bool fitOnOpen = true;
    int startingHeight;
    int lastFitCount = -1;
    int lastSizeCount = -1;

    // DoubleBuffered protects a control's own paint, but the labels, panels and
    // buttons have separate window handles. Present their paints together.
    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_COMPOSITED = 0x02000000;
            var parameters = base.CreateParams;
            parameters.ExStyle |= WS_EX_COMPOSITED;
            return parameters;
        }
    }

    public MainForm(AppModel model, bool startHidden, bool live = true)
    {
        this.model = model;
        DoubleBuffered = true;
        Text = "ChatGPT Multi-Accounts";
        Icon = Theme.AppIcon();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = Theme.Body;
        BackColor = Theme.Window;
        ForeColor = Theme.Text;
        ClientSize = new Size(Math.Min(1140, Math.Max(580, (Screen.PrimaryScreen?.WorkingArea.Width ?? 1280) - 80)), 660);
        MinimumSize = new Size(580, 420);
        StartPosition = FormStartPosition.CenterScreen;
        Prompt.Owner = this;

        Controls.Add(list);
        Controls.Add(BuildHeader());

        tray.Icon = Theme.AppIcon();
        tray.Text = "ChatGPT Multi-Accounts";
        tray.Visible = live;
        tray.ContextMenuStrip = new ContextMenuStrip();
        tray.ContextMenuStrip.Opening += (_, e) => { BuildTrayMenu(tray.ContextMenuStrip); e.Cancel = false; };
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };

        model.Changed += Render;
        notices = new AccountNotifications(model);
        timer.Tick += (_, _) => { model.Poll(); notices.Poll(); };
        FormClosed += (_, _) => { timer.Stop(); sizeTimer.Stop(); notices.Dispose(); model.StopBackground(); };
        sizeTimer.Tick += (_, _) => model.RefreshSizes();
        Load += (_, _) =>
        {
            startingHeight = Height;
            if (!live) return;
            model.Refresh();
            model.RefreshSizes();
            model.StartBackground();
            timer.Start();
            sizeTimer.Start();
            if (startHidden) BeginInvoke(Hide);
        };
        Shown += (_, _) => FitOpeningHeight();
        ResizeBegin += (_, _) => fitOnOpen = false;
        Render();
    }

    Control BuildHeader()
    {
        var header = new Panel { Dock = DockStyle.Top, BackColor = Theme.Card };
        var icon = new PictureBox { Image = new Icon(Theme.AppIcon(), 64, 64).ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom };
        var buttons = new FlowLayoutPanel { WrapContents = true, Margin = Padding.Empty };
        foreach (var b in new[] { closeAllButton, openAllButton, addButton, settingsButton })
        {
            Theme.StyleButton(b, prominent: b == addButton);
            b.Margin = new Padding(0, 0, 8, 5);
            buttons.Controls.Add(b);
        }
        tips.SetToolTip(closeAllButton, "Quit every account's window. The main ChatGPT keeps running.");
        tips.SetToolTip(openAllButton, "Open every signed-in account, each in its own ChatGPT window, and the main ChatGPT.");
        closeAllButton.Click += (_, _) => model.CloseAll();
        openAllButton.Click += (_, _) => model.OpenAll();
        addButton.Click += (_, _) => model.Add();
        settingsButton.Click += (_, _) => ShowSettings();
        headline.UseMnemonic = subheadline.UseMnemonic = false;
        header.Controls.AddRange(new Control[] { icon, headline, subheadline, buttons });
        void Fit()
        {
            int Px(int units) => header.LogicalToDeviceUnits(units);
            int pad = Px(20), gap = Px(12), left = pad + Px(60);
            int available = Math.Max(Px(180), header.ClientSize.Width - left - pad);
            int buttonPad = Math.Clamp((header.ClientSize.Width - buttons.GetPreferredSize(Size.Empty).Width) / 2, Px(6), pad);
            int limit = Math.Max(Px(150), header.ClientSize.Width - 2 * buttonPad);
            var actions = buttons.GetPreferredSize(new Size(limit, 0));
            actions.Width = Math.Min(actions.Width, limit);
            int needed = Math.Max(TextRenderer.MeasureText(headline.Text, headline.Font).Width,
                TextRenderer.MeasureText(subheadline.Text, subheadline.Font).Width);
            bool stacked = available < needed + gap + actions.Width;
            int width = Math.Max(Px(120), available - (stacked ? 0 : actions.Width + gap));
            headline.MaximumSize = subheadline.MaximumSize = new Size(width, 0);
            int titleHeight = headline.PreferredHeight + Px(3) + subheadline.PreferredHeight;
            int row = Math.Max(Px(48), titleHeight);
            icon.SetBounds(pad, gap + (row - Px(48)) / 2, Px(48), Px(48));
            headline.Location = new Point(left, gap + (row - titleHeight) / 2);
            subheadline.Location = new Point(left, headline.Top + headline.PreferredHeight + Px(3));
            buttons.Bounds = new Rectangle(stacked ? buttonPad : header.Width - pad - actions.Width,
                stacked ? row + gap * 2 : gap + (row - actions.Height) / 2, actions.Width, actions.Height);
            header.Height = row + gap * 2 + (stacked ? gap + actions.Height : 0);
        }
        header.SizeChanged += (_, _) => Fit();
        headline.TextChanged += (_, _) => Fit();
        subheadline.TextChanged += (_, _) => Fit();
        closeAllButton.VisibleChanged += (_, _) => Fit();
        Shown += (_, _) => Fit();
        DpiChanged += (_, _) => BeginInvoke(() => { Fit(); ResizeList(); });
        header.Paint += (_, e) => { using var pen = new Pen(Theme.Border); e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1); };
        return header;
    }

    readonly Dictionary<string, (object Version, Control Panel)> rows = new();
    readonly Label footer = new() { AutoSize = true, Font = Theme.Small, ForeColor = Theme.Secondary, UseMnemonic = false };
    const string Help = "Every account has its own sign-in. Disk usage is shared by the workspaces in that profile.";
    readonly AccountNotifications notices;

    // Keep the existing handles and scroll position when a command reports progress.
    // Only the affected account is replaced when its identity or actions change.
    void Render()
    {
        bool idle = model.Busy == null;
        headline.Text = model.Headline;
        subheadline.Text = model.Subheadline;
        closeAllButton.Visible = model.Snapshot?.OpenAccounts.Count > 0;
        closeAllButton.Enabled = idle && !model.ChangingWindows;
        openAllButton.Enabled = idle && model.CanOpenAll;
        addButton.Enabled = model.CanAdd;
        string tip = Truncate(model.Busy ?? model.Headline, 63);
        if (tray.Text != tip) tray.Text = tip;
        footer.Text = model.Busy ?? (model.Settings.SyncCodexChats ? model.Manager.SyncStatus : null) ?? Help;
        var keep = new HashSet<string>();
        var scroll = list.AutoScrollPosition;
        bool layoutChanged = false;
        int pos = 0;
        list.SuspendLayout();
        void Add(string id, object version, Func<Control> create, string? details = null)
        {
            keep.Add(id);
            if (!rows.TryGetValue(id, out var item) || !Equals(item.Version, version))
            {
                var control = create();
                control.Width = ListWidth();
                control.Margin = new Padding(0, 0, 0, 10);
                item.Panel?.Dispose();
                item = rows[id] = (version, control);
                list.Controls.Add(control);
                layoutChanged = true;
            }
            if (list.Controls.GetChildIndex(item.Panel) != pos)
            {
                list.Controls.SetChildIndex(item.Panel, pos);
                layoutChanged = true;
            }
            if (item.Panel is Card card)
            {
                string profile = id.StartsWith("account/") ? id[8..] : id;
                card.SetThemeRing(model.AvatarColor(profile));
                string? pending = model.PendingAction(profile);
                layoutChanged |= card.UpdateDetails(details!, idle && pending == null, pending);
            }
            else if (item.Panel != footer) item.Panel.Enabled = id == "empty" ? model.CanAdd : idle;
            pos++;
        }
        try
        {
            if (model.Problem is string issue) Add("error", issue, () => new Banner(Theme.Orange, issue));
            foreach (var s in model.Statuses)
            {
                if (s.IsOpen && !s.IsSignedIn) Add("signin/" + s.Id, s, () => new Banner(Theme.Blue,
                    "Sign in to the new ChatGPT window. The account will appear here automatically.", ("Show Window", () => model.Open(s))));
                if (s.SameAs != null) Add("duplicate/" + s.Id, s, () => new Banner(Theme.Orange,
                    $"“{s.DisplayName}” is signed in to the same ChatGPT account as {s.SameAs}."));
            }
            if (model.Snapshot is { } snapshot)
            {
                Add("main", snapshot.Main, () => MainCard(snapshot.Main), Details("main", snapshot.Main.SignIn, true, false));
                if (snapshot.Accounts.Count == 0) Add("empty", model.Installed, () => new EmptyState(model));
                foreach (var s in snapshot.Accounts)
                    Add("account/" + s.Id, (s.Id, s.Account.Name, s.Pid, s.SignIn, s.SameAs, s.Number),
                        () => AccountCard(s), Details(s.Id, s.SignIn, s.Account.Name != null, s.IsOpen));
            }
            Add("footer", Help, () => footer);
            foreach (string key in rows.Keys.Except(keep).ToArray())
            {
                rows[key].Panel.Dispose();
                rows.Remove(key);
                layoutChanged = true;
            }
        }
        finally { list.ResumeLayout(layoutChanged); }
        if (!layoutChanged) return;
        ResizeList();
        if (Visible && fitOnOpen && startingHeight > 0) FitOpeningHeight();
        if (scroll.Y < 0 && list.AutoScrollPosition.Y != scroll.Y) list.AutoScrollPosition = new Point(0, -scroll.Y);
    }

    string Details(string id, SignIn? login, bool includeLabel, bool open)
    {
        if (login == null) return open ? "Sign in with your other account in its ChatGPT window" : "Signed out";
        string text = model.PlanText(id, login);
        if (includeLabel && id != "main") text = login.Label + Environment.NewLine + text;
        if (model.Sizes.TryGetValue(id, out long size))
            text += Environment.NewLine + "Profile  •  " + Files.FormatSize(size) + " on disk";
        int waiting = model.Manager.WaitingChats(id);
        if (model.Settings.SyncCodexChats && waiting > 0)
            text += Environment.NewLine + (waiting == 1 ? "1 chat update" : $"{waiting} chat updates") +
                " waiting for this account to release the chat. Sync will retry automatically.";
        return text;
    }

    // Measure after wrapping names, labels and button rows at the current monitor's DPI.
    // A later folder-size result can wrap a card onto another line. Respect manual resizing.
    void FitOpeningHeight()
    {
        if (!fitOnOpen || WindowState != FormWindowState.Normal || startingHeight == 0) return;
        int count = model.Snapshot?.Accounts.Count ?? -1;
        int measured = list.Controls.Cast<Control>().Sum(c => c.Height + c.Margin.Vertical);
        if (lastFitCount == count && lastSizeCount == measured) return;
        lastFitCount = count;
        lastSizeCount = measured;
        ResizeList();
        list.PerformLayout();
        var screen = Screen.FromControl(this);
        var work = screen.WorkingArea;
        int limit = Math.Min(work.Height, screen.Bounds.Height * 4 / 5);
        if (MinimumSize.Height > limit) MinimumSize = new Size(MinimumSize.Width, limit);
        int content = list.Padding.Vertical + list.Controls.Cast<Control>().Sum(c => c.Height + c.Margin.Vertical);
        int height = Math.Min(limit, Math.Max(startingHeight, Height - list.Height + content));
        if (height == Height) return;
        int top = Math.Clamp(Top + (Height - height) / 2, work.Top, work.Bottom - height);
        SetBounds(Left, top, Width, height, BoundsSpecified.Y | BoundsSpecified.Height);
    }

    Card MainCard(MainState main)
    {
        var badges = new List<(string, Color)> { ("Main", Theme.Gray), (main.Running ? "● Open" : "Not open", main.Running ? Theme.Green : Theme.Gray) };
        var card = new Card(main.DisplayName, main.DisplayName, badges, "", null, dim: false);
        card.AddButton(main.Running ? "Show" : "Open", model.OpenMain, enabled: main.Installed);
        if (main.Pid is int pid) card.AddButton("Close", () => model.CloseMain(pid));
        return card;
    }

    Card AccountCard(AccountStatus status)
    {
        var badges = new List<(string, Color)>
        {
            (status.IsOpen, status.IsSignedIn) switch
            {
                (true, true) => ("● Open", Theme.Green),
                (true, false) => ("● Signing in", Theme.Blue),
                (false, true) => ("Closed", Theme.Gray),
                _ => ("Not signed in", Theme.Orange),
            },
        };
        if (status.SameAs != null) badges.Add((status.SameAs == "the main ChatGPT" ? "Same as main" : "Duplicate", Theme.Orange));

        var card = new Card(status.DisplayName, status.DisplayName, badges, "",
            status.IsOpen ? Theme.Green : null, dim: !status.IsOpen);
        const bool idle = true;
        if (status.IsOpen)
        {
            card.AddButton("Show", () => model.Open(status), enabled: idle);
            card.AddButton("Close", () => model.Close(status), enabled: idle);
        }
        else
        {
            card.AddButton(status.IsSignedIn ? "Open" : "Open to Sign In", () => model.Open(status), prominent: true, enabled: idle);
        }
        var menu = new ContextMenuStrip();
        if (status.IsOpen) menu.Items.Add("Test account alert", null, (_, _) => notices.Test(status));
        menu.Items.Add("Rename…", null, (_, _) => model.Rename(status));
        menu.Items.Add(new ToolStripMenuItem("Show Folder in File Explorer", null, (_, _) => model.ShowFolder(status)) { Enabled = Directory.Exists(status.Folder) });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Remove…", null, (_, _) => model.Remove(status)) { Enabled = !status.IsOpen });
        card.AddMenu(menu, enabled: idle);
        return card;
    }

    int ListWidth() => Math.Max(300, list.Width - list.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 2);

    // Windows reports the size of the minimized icon as a resize. Keep the
    // header and cards at their last usable width until the window returns.
    protected override void OnLayout(LayoutEventArgs e)
    {
        if (WindowState != FormWindowState.Minimized) base.OnLayout(e);
    }

    protected override void OnResize(EventArgs e)
    {
        if (list != null && WindowState == FormWindowState.Minimized) list.RestoringFocus = true;
        base.OnResize(e);
        if (list == null || WindowState == FormWindowState.Minimized) return;
        ResizeList();
        if (list.RestoringFocus && IsHandleCreated) BeginInvoke(ResumeFocusScrolling);
    }

    // Both activation and the following layout focus the previous button.
    // Wait until both finish before allowing keyboard focus to scroll the list.
    void ResumeFocusScrolling()
    {
        if (WindowState != FormWindowState.Minimized) list.RestoringFocus = false;
    }

    void ResizeList()
    {
        int width = ListWidth();
        foreach (Control c in list.Controls)
        {
            if (c is Label { AutoSize: true } l) l.MaximumSize = new Size(width, 0);
            else c.Width = width;
        }
    }

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public void ShowWindow()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        if (!Visible)
        {
            list.RestoringFocus = true;
            fitOnOpen = true;
            FitOpeningHeight();
            Show();
            BeginInvoke(ResumeFocusScrolling);
        }
        Activate();
        model.Refresh();
    }

    public void TestAccountAlert()
    {
        if (model.Snapshot?.OpenAccounts is [var issuer]) notices.Test(issuer);
    }

    void ShowSettings()
    {
        using var form = new SettingsForm(model);
        form.ShowDialog(this);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!quitting && model.Settings.KeepInTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        tray.Visible = false;
        base.OnFormClosing(e);
    }

    public void Quit()
    {
        quitting = true;
        tray.Visible = false;
        Application.Exit();
    }

    /// <summary>The notification-area menu: a click brings an open account forward or opens a closed one.</summary>
    void BuildTrayMenu(ContextMenuStrip menu)
    {
        model.Refresh();
        menu.Items.Clear();
        bool idle = model.Busy == null && model.Snapshot != null;
        menu.Items.Add(new ToolStripMenuItem(model.Busy ?? model.Headline) { Enabled = false });
        if (model.Busy == null && model.Subheadline.Length > 0) menu.Items.Add(new ToolStripMenuItem(model.Subheadline) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Open ChatGPT Multi-Accounts…", null, (_, _) => ShowWindow()) { Font = new Font(menu.Font, FontStyle.Bold) });
        menu.Items.Add(new ToolStripSeparator());

        if (model.Snapshot?.Main is { } main)
            menu.Items.Add(new ToolStripMenuItem($"Main ChatGPT — {main.SignIn?.Email ?? "signed out"}", null, (_, _) => model.OpenMain())
                { Checked = main.Running, Enabled = idle && main.Installed && !model.Pending("main") });
        foreach (var status in model.Statuses)
        {
            string title = status.DisplayName + (status.IsSignedIn ? "" : status.IsOpen ? "  (signing in)" : "  (not signed in)");
            var s = status;
            menu.Items.Add(new ToolStripMenuItem(title, null, (_, _) => model.Open(s)) { Checked = status.IsOpen, Enabled = idle && !model.Pending(s.Id) });
        }
        var open = model.Statuses.Where(s => s.IsOpen).ToList();
        if (open.Count > 0 || model.Snapshot?.Main.Running == true)
        {
            var close = new ToolStripMenuItem("Close") { Enabled = idle };
            if (model.Snapshot?.Main.Pid is int pid)
                close.DropDownItems.Add("Main ChatGPT", null, (_, _) => model.CloseMain(pid)).Enabled = !model.Pending("main");
            foreach (var s in open) close.DropDownItems.Add(s.DisplayName, null, (_, _) => model.Close(s)).Enabled = !model.Pending(s.Id);
            menu.Items.Add(close);
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Open All Accounts", null, (_, _) => model.OpenAll()) { Enabled = idle && model.CanOpenAll });
        menu.Items.Add(new ToolStripMenuItem("Close All Accounts", null, (_, _) => model.CloseAll()) { Enabled = idle && !model.ChangingWindows && open.Count > 0 });
        menu.Items.Add(new ToolStripMenuItem("Add Account…", null, (_, _) => model.Add()) { Enabled = model.CanAdd });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Settings…", null, (_, _) => { ShowWindow(); ShowSettings(); });
        menu.Items.Add("Quit ChatGPT Multi-Accounts", null, (_, _) => Quit());
    }
}

/// <summary>A notice above the accounts.</summary>
sealed class Banner : Panel
{
    readonly Color tint;

    public Banner(Color tint, string text, params (string Label, Action Action)[] buttons)
    {
        this.tint = tint;
        DoubleBuffered = true;
        Padding = new Padding(14, 10, 10, 10);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = buttons.Length + 1, RowCount = 1, BackColor = Color.Transparent };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < buttons.Length; i++) layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var label = new Label { Text = text, AutoSize = true, ForeColor = Theme.Text, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 6) };
        layout.Controls.Add(label, 0, 0);
        int col = 1;
        foreach (var (title, action) in buttons)
        {
            var b = new Button { Text = title, Anchor = AnchorStyles.Right, Margin = new Padding(6, 0, 0, 0) };
            Theme.StyleButton(b);
            b.Click += (_, _) => action();
            layout.Controls.Add(b, col++, 0);
        }
        Controls.Add(layout);
        Height = 54;
        Resize += (_, _) =>
        {
            int buttonsWidth = layout.Controls.OfType<Button>().Sum(b => b.PreferredSize.Width + 6);
            label.MaximumSize = new Size(Math.Max(100, Width - Padding.Horizontal - buttonsWidth - 12), 0);
            Height = Math.Max(54, label.PreferredHeight + Padding.Vertical + 12);
        };
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Theme.Window);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 8);
        using var brush = new SolidBrush(Theme.Tint(tint, 0.12));
        e.Graphics.FillPath(brush, path);
    }
}

/// <summary>Shown until the first extra account is added.</summary>
sealed class EmptyState : Panel
{
    public EmptyState(AppModel model)
    {
        DoubleBuffered = true;
        Padding = new Padding(18, 16, 18, 16);
        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Color.Transparent };
        var title = new Label { Text = "Use another ChatGPT account at the same time", Font = Theme.Heading, AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, 0, 0, 6) };
        var text = new Label
        {
            Text = "Add an account and it opens in its own ChatGPT window, next to the main one. Sign in once; after that both stay signed in and run side by side: chat in one while a task runs in the other. Add as many accounts as you like and open them all with one click.",
            AutoSize = true, ForeColor = Theme.Secondary, Margin = new Padding(0, 0, 0, 10),
        };
        var add = new Button { Text = "Add Account…", Enabled = model.Installed };
        Theme.StyleButton(add, prominent: add.Enabled);
        add.Click += (_, _) => model.Add();
        layout.Controls.Add(title);
        layout.Controls.Add(text);
        layout.Controls.Add(add);
        Controls.Add(layout);
        // Measured with the window's font, which it only inherits once it is in the list.
        Font = Theme.Body;
        void Fit()
        {
            int width = Math.Max(200, Width - Padding.Horizontal - 8);
            text.MaximumSize = new Size(width, 0);
            Height = Padding.Vertical + layout.GetPreferredSize(new Size(width, 0)).Height + 4;
        }
        Resize += (_, _) => Fit();
        ParentChanged += (_, _) => Fit();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Theme.Window);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 10);
        using var brush = new SolidBrush(Theme.Tint(Theme.Accent, 0.07));
        using var pen = new Pen(Theme.Tint(Theme.Accent, 0.4)) { DashStyle = DashStyle.Dash };
        e.Graphics.FillPath(brush, path);
        e.Graphics.DrawPath(pen, path);
    }
}

/// <summary>One ChatGPT account: the main one or an extra one.</summary>
sealed class Card : Panel
{
    readonly string avatarName;
    Color? themeRing;
    public void SetThemeRing(Color? ring)
    {
        if (themeRing == ring) return;
        themeRing = ring;
        Invalidate(new Rectangle(0, 0, LogicalToDeviceUnits(66), Height));
    }
    readonly Color? highlight;
    readonly bool dim;
    readonly FlowLayoutPanel actions = new() { WrapContents = false, BackColor = Theme.Card };
    readonly FlowLayoutPanel status = new() { WrapContents = false, BackColor = Theme.Card };
    readonly Label nameLabel = new() { AutoSize = true, UseMnemonic = false, Font = Theme.Name, ForeColor = Theme.Text, BackColor = Theme.Card };
    readonly Label description = new() { AutoSize = true, UseMnemonic = false, Font = Theme.Small, ForeColor = Theme.Secondary, BackColor = Theme.Card };

    public Card(string avatarName, string title, List<(string Text, Color Color)> badges, string details, Color? highlight, bool dim)
    {
        this.avatarName = avatarName;
        this.highlight = highlight;
        this.dim = dim;
        DoubleBuffered = true;
        nameLabel.Text = title;
        description.Text = details;
        foreach (var (badge, color) in badges) status.Controls.Add(new Pill(badge, color) { Margin = new Padding(0, 0, 6, 0) });
        Controls.AddRange(new Control[] { nameLabel, description, status, actions });
        SizeChanged += (_, _) => Fit();
        VisibleChanged += (_, _) => Fit();
        actions.ControlAdded += (_, _) => Fit();
        DpiChangedAfterParent += (_, _) => Fit();
    }

    bool fitting;
    void Fit()
    {
        if (fitting || Width < 200) return;
        fitting = true;
        try
        {
            int Px(int units) => LogicalToDeviceUnits(units);
            int left = Px(68), pad = Px(11), gap = Px(5);
            Size buttons = actions.GetPreferredSize(Size.Empty), badges = status.GetPreferredSize(Size.Empty);
            int available = Math.Max(Px(120), Width - left - pad);
            bool stacked = available - buttons.Width < Px(240);
            int width = stacked ? available : available - buttons.Width - gap;
            nameLabel.MaximumSize = new Size(Math.Max(100, width), 0);
            description.MaximumSize = new Size(available, 0);
            bool nextLine = TextRenderer.MeasureText(nameLabel.Text, nameLabel.Font).Width + gap + badges.Width > width;
            nameLabel.Location = new Point(left, pad);
            status.Size = badges;
            status.Location = nextLine ? new Point(left, pad + nameLabel.PreferredHeight + gap)
                : new Point(left + nameLabel.PreferredWidth + gap, pad + Math.Max(0, (nameLabel.PreferredHeight - badges.Height) / 2));
            int heading = Math.Max(status.Bottom - pad, nameLabel.PreferredHeight);
            if (!stacked) heading = Math.Max(heading, buttons.Height);
            description.Location = new Point(left, pad + heading + gap);
            int bottom = description.Top + (description.Text.Length == 0 ? 0 : description.PreferredHeight);
            int height = Math.Max(Px(78), bottom + pad);
            actions.Size = buttons;
            actions.Location = new Point(Width - pad - buttons.Width, stacked ? bottom + gap : pad + (heading - buttons.Height) / 2);
            Height = stacked ? actions.Bottom + pad : height;
        }
        finally { fitting = false; }
    }

    public bool UpdateDetails(string text, bool idle, string? pending)
    {
        if (actions.Enabled != idle) actions.Enabled = idle;
        var first = actions.Controls.OfType<Button>().FirstOrDefault();
        string? caption = pending ?? first?.Tag as string;
        if (description.Text == text && first?.Text == caption) return false;
        int oldHeight = Height;
        if (first != null && caption != null) first.Text = caption;
        description.Text = text;
        Fit();
        return Height != oldHeight;
    }

    public void AddButton(string title, Action action, bool prominent = false, bool enabled = true)
    {
        var b = new Button { Text = title, Tag = title, Margin = new Padding(6, 0, 0, 0), Enabled = enabled };
        Theme.StyleButton(b, prominent && enabled);
        b.Click += (_, _) => action();
        actions.Controls.Add(b);
    }

    public void AddMenu(ContextMenuStrip menu, bool enabled)
    {
        var more = new Button { Text = "···", Margin = new Padding(6, 0, 0, 0), Enabled = enabled };
        Theme.StyleButton(more);
        more.Click += (_, _) => menu.Show(more, new Point(0, more.Height));
        more.Disposed += (_, _) => menu.Dispose();
        actions.Controls.Add(more);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Window);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 10))
        using (var fill = new SolidBrush(Theme.Card))
        using (var pen = new Pen(highlight.HasValue ? Theme.Tint(highlight.Value, 0.6) : Theme.Border, highlight.HasValue ? 1.5f : 1f))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        // Only a configured profile theme supplies a color. The email supplies initials only.
        string name = avatarName.Contains('@') ? avatarName[..avatarName.IndexOf('@')] : avatarName;
        var words = name.Split(c => !char.IsLetterOrDigit(c));
        string initials = string.Concat(new[] { words.FirstOrDefault(), words.Length > 1 ? words[^1] : null }
            .Where(w => !string.IsNullOrEmpty(w)).Select(w => char.ToUpperInvariant(w![0])));
        var color = Theme.Tint(Theme.Text, dim ? 0.06 : 0.10);
        int diameter = LogicalToDeviceUnits(42);
        var circle = new Rectangle(LogicalToDeviceUnits(16), (Height - diameter) / 2, diameter, diameter);
        if (themeRing is Color profile)
        {
            // Separate the profile color from the initials with a narrow gap.
            int gap = LogicalToDeviceUnits(4);
            var edge = Rectangle.Inflate(circle, gap, gap);
            using var outer = new Pen(Theme.Tint(Theme.Text, 0.26), LogicalToDeviceUnits(5));
            using var ring = new Pen(profile, LogicalToDeviceUnits(3));
            g.DrawEllipse(outer, edge);
            g.DrawEllipse(ring, edge);
            color = profile.GetBrightness() > 0.68f ? ControlPaint.Dark(profile, 0.36f) : profile;
        }
        using (Brush brush = themeRing.HasValue
            ? new LinearGradientBrush(circle, ControlPaint.Light(color, 0.2f), color, 90f)
            : new SolidBrush(color))
            g.FillEllipse(brush, circle);
        using var font = new Font("Segoe UI Semibold", 11.5f);
        TextRenderer.DrawText(g, initials.Length == 0 ? "?" : initials, font, circle, themeRing.HasValue ? Color.White : Theme.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}

static class StringSplit
{
    public static string[] Split(this string s, Func<char, bool> separator)
    {
        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (char c in s)
        {
            if (separator(c)) { if (current.Length > 0) { parts.Add(current.ToString()); current.Clear(); } }
            else current.Append(c);
        }
        if (current.Length > 0) parts.Add(current.ToString());
        return parts.ToArray();
    }
}

/// <summary>A small rounded label.</summary>
sealed class Pill : Control
{
    readonly Color color;

    public Pill(string text, Color color)
    {
        this.color = color;
        Text = text;
        Font = Theme.Badge;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        BackColor = Color.Transparent;
        var size = TextRenderer.MeasureText(text, Font);
        Size = new Size(size.Width + 14, size.Height + 4);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), (Height - 1) / 2);
        using var brush = new SolidBrush(Theme.Tint(color, 0.15));
        e.Graphics.FillPath(brush, path);
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}
