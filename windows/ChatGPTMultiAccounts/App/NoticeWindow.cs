using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ChatGPTMultiAccounts.Core;

namespace ChatGPTMultiAccounts.App;

// A non-activating banner. Its click is delivered to the manager, never to the
// packaged application's default Windows notification handler.
internal sealed class NoticeWindow : Form
{
    readonly System.Windows.Forms.Timer timeout = new();
    readonly ContextMenuStrip menu = new();
    readonly Icon appIcon;
    readonly Action activate;
    readonly Font glyphs = new("Segoe Fluent Icons", 9.5f);
    readonly Font subject = new("Segoe UI Semibold", 10.5f);
    protected override bool ShowWithoutActivation => true;
    const int WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x80;
    const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;
    const uint SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010;
    static readonly IntPtr HWND_TOPMOST = new(-1);

    // ShowWithoutActivation covers only Show(). Also protect handle recreation,
    // mouse activation (including hover-to-focus) and stacking multiple alerts.
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = MA_NOACTIVATE; // Deliver the click without activating the banner.
            return;
        }
        base.WndProc(ref m);
    }

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    internal void Place(int x, int y) =>
        SetWindowPos(Handle, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);

    sealed class BannerButton : Button
    {
        public BannerButton()
        {
            TabStop = false;
            SetStyle(ControlStyles.Selectable, false);
        }
    }
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    static Icon ChatIcon(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            if (process.MainModule?.FileName is string path &&
                Path.GetFileName(path).Equals(ChatGPTApp.Executable, StringComparison.OrdinalIgnoreCase) &&
                Icon.ExtractAssociatedIcon(path) is Icon icon) return icon;
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return Theme.AppIcon();
    }

    static double Luminance(Color color)
    {
        static double Channel(byte c)
        {
            double v = c / 255d;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    static Color TextColor(Color background, Color requested)
    {
        double a = Luminance(background) + 0.05, b = Luminance(requested) + 0.05;
        if (Math.Max(a, b) / Math.Min(a, b) >= 4.5) return requested;
        return a > 0.18 ? Color.Black : Color.White;
    }

    // Label.AutoEllipsis also opens a tooltip with the full text on hover.
    // Draw the ellipsis inside the banner without creating that popup.
    sealed class BannerLabel : Label
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            var layout = TextAlign == ContentAlignment.TopLeft
                ? TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl
                : TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor,
                layout | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    public NoticeWindow(int pid, string account, AlertContent content, Action focus, Action dismissAll, bool test)
    {
        Text = test ? "Test account alert" : "ChatGPT Multi-Accounts";
        AccessibleName = "ChatGPT · " + account;
        activate = focus;
        appIcon = ChatIcon(pid);
        SuspendLayout();
        Font = Theme.Body;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Location = new(-10000, -10000);
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = content.Surface == null ? Theme.Card : ColorTranslator.FromHtml(content.Surface);
        ForeColor = TextColor(BackColor, content.Ink == null ? Theme.Text : ColorTranslator.FromHtml(content.Ink));
        Cursor = Cursors.Hand;
        var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPadding;
        int lineHeight = TextRenderer.MeasureText("Hg", Theme.Body, Size.Empty, TextFormatFlags.NoPadding).Height;
        int measured = TextRenderer.MeasureText(content.Body, Theme.Body,
            new Size(328 * DeviceDpi / 96, int.MaxValue), flags).Height;
        int lines = Math.Clamp((int)Math.Ceiling((double)measured / Math.Max(1, lineHeight)), 1, 3);
        ClientSize = new(368, 86 + 19 * lines);
        void Open(object? sender, EventArgs e) { activate(); Close(); }
        Click += Open;

        void LabelAt(string text, Font font, Rectangle rect, bool wrap = false)
        {
            var label = new BannerLabel
            {
                Text = text, Font = font, Bounds = rect, UseMnemonic = false,
                TextAlign = wrap ? ContentAlignment.TopLeft : ContentAlignment.MiddleLeft
            };
            label.Click += Open;
            Controls.Add(label);
        }

        LabelAt("ChatGPT   ·   " + account, Theme.Small, new(40, 8, 239, 26));
        LabelAt(content.Title, subject, new(14, 41, 338, 25));
        LabelAt(content.Body, Theme.Body, new(14, 68, 338, 19 * lines + 2), true);

        Button Command(string name, string glyph, int x)
        {
            var button = new BannerButton
            {
                Bounds = new(x, 6, 32, 30), FlatStyle = FlatStyle.Flat, Text = glyph, AccessibleName = name,
                Font = glyphs, Cursor = Cursors.Default, ForeColor = ForeColor, BackColor = BackColor
            };
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(32, ForeColor);
            Controls.Add(button);
            return button;
        }
        var more = Command("More options", "\uE712", 289);
        var dismiss = Command("Dismiss", "\uE711", 328);
        dismiss.Click += (_, _) => Close();
        menu.Items.Add("Show account", null, Open);
        menu.Items.Add("Dismiss", null, (_, _) => Close());
        menu.Items.Add("Dismiss all", null, (_, _) => dismissAll());
        more.Click += (_, _) => menu.Show(more, new Point(0, more.Height), ToolStripDropDownDirection.BelowLeft);
        timeout.Interval = test ? 120000 : 20000;
        timeout.Tick += (_, _) =>
        {
            if (menu.Visible || Bounds.Contains(MousePosition)) return;
            Close();
        };
        ResumeLayout(true);
        timeout.Start();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        int round = 2, dark = Luminance(BackColor) < 0.3 ? 1 : 0;
        DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
        DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int ScalePx(int n) => (int)Math.Round(n * DeviceDpi / 96d);
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var tile = Theme.Rounded(new Rectangle(ScalePx(15), ScalePx(11), ScalePx(20), ScalePx(20)), ScalePx(5));
        e.Graphics.FillPath(Brushes.White, tile);
        e.Graphics.DrawIcon(appIcon, new Rectangle(ScalePx(17), ScalePx(13), ScalePx(16), ScalePx(16)));
        using var edge = new Pen(Color.FromArgb(40, ForeColor));
        using var path = Theme.Rounded(new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1), ScalePx(8));
        e.Graphics.DrawPath(edge, path);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { Close(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timeout.Dispose();
            menu.Dispose();
            appIcon.Dispose();
            glyphs.Dispose();
            subject.Dispose();
        }
        base.Dispose(disposing);
    }
}
