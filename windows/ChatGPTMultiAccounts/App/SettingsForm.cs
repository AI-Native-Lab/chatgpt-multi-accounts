namespace ChatGPTMultiAccounts.App;

sealed class SettingsForm : Form
{
    public SettingsForm(AppModel model)
    {
        var settings = model.Settings;
        Text = "设置";
        Icon = Theme.AppIcon();
        AutoScaleMode = AutoScaleMode.None;
        Font = Theme.Body;
        BackColor = Theme.Window;
        ForeColor = Theme.Text;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(20);

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };

        Label Section(string text) => new() { Text = text, Font = Theme.Heading, AutoSize = true, Margin = new Padding(0, 10, 0, 4) };
        Label Note(string text) => new() { Text = text, AutoSize = true, ForeColor = Theme.Secondary, MaximumSize = new Size(470, 0), Margin = new Padding(20, 0, 0, 6) };
        CheckBox Check(string text, bool value, Action<bool> set)
        {
            var box = new CheckBox { Text = text, Checked = value, AutoSize = true, Margin = new Padding(0, 4, 0, 2) };
            box.CheckedChanged += (_, _) => { set(box.Checked); settings.Save(); };
            return box;
        }

        layout.Controls.Add(Section("常规"));
        layout.Controls.Add(Check("关闭切号器窗口后，继续在系统托盘运行", settings.KeepInTray, v => settings.KeepInTray = v));

        layout.Controls.Add(Section("启动选项"));
        bool startup = false;
        try { startup = AppSettings.StartWithWindows; } catch { }
        var openAll = Check("启动时打开所有已登录的账号", settings.OpenAllAtStartup, v => settings.OpenAllAtStartup = v);
        openAll.Margin = new Padding(20, 2, 0, 2);
        openAll.Enabled = startup;
        if (Theme.Dark) openAll.Paint += (_,e) => {
            if(openAll.Enabled)return;
            int x=18*openAll.DeviceDpi/96;
            var r=new Rectangle(x,0,openAll.Width-x,openAll.Height);
            using var bg=new SolidBrush(Theme.Window);e.Graphics.FillRectangle(bg,r);
            TextRenderer.DrawText(e.Graphics,openAll.Text,openAll.Font,r,Color.FromArgb(157,157,157),TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        };
        var startBox = new CheckBox { Text = "随 Windows 启动，在系统托盘运行", Checked = startup, AutoSize = true, Margin = new Padding(0, 4, 0, 2) };
        startBox.CheckedChanged += (_, _) =>
        {
            try { AppSettings.StartWithWindows = startBox.Checked; openAll.Enabled = startBox.Checked; }
            catch (Exception e) { Prompt.Error(e); }
        };
        layout.Controls.Add(startBox);
        layout.Controls.Add(openAll);
        layout.Controls.Add(Note("开启第二项后，启动时还会打开可用的独立窗口。"));

        layout.Controls.Add(Section("本地数据"));
        var folders = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 4, 0, 0) };
        foreach (var (title, action) in new (string, Action)[]
                 {
                     ("其他账号文件夹", model.ShowAccountsFolder),
                     ("原工作空间", model.ShowMainFolder),
                     ("操作日志", model.OpenLog),
                 })
        {
            var b = new Button { Text = title, Margin = new Padding(0, 0, 8, 0) };
            Theme.StyleButton(b);
            b.Click += (_, _) => action();
            folders.Controls.Add(b);
        }
        layout.Controls.Add(folders);
        var paths = Note($"切换账号会更换本机登录文件，原工作空间的项目、设置和任务保留在原处。\n其他账号　{model.Manager.Layout.Home}\n主空间　　{model.Manager.Layout.MainCodexHome}");
        paths.Margin = new Padding(0, 8, 0, 0);
        layout.Controls.Add(paths);

        layout.Controls.Add(new Label
        {
            Text = $"Codex 切号器 {Application.ProductVersion.Split('+')[0]} · Windows 中文测试版\n原作者 AI Native Lab · 独立开源项目，与 OpenAI 无隶属关系。\n切号器不会向 OpenAI 发送数据，登录信息保存在本机。",
            AutoSize = true, ForeColor = Theme.Secondary, Font = Theme.Small, MaximumSize = new Size(490, 0), Margin = new Padding(0, 16, 0, 8),
        });
        var close = new Button { Text = "完成", DialogResult = DialogResult.OK };
        Theme.StyleButton(close, prominent: true);
        close.Anchor = AnchorStyles.Right;
        layout.Controls.Add(close);
        AcceptButton = close;
        CancelButton = close;
        Controls.Add(layout);
        if(DeviceDpi!=96) Scale(new SizeF(DeviceDpi/96f,DeviceDpi/96f));
    }
}
