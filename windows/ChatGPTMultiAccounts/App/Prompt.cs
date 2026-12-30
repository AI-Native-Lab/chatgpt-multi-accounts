namespace ChatGPTMultiAccounts.App;

/// <summary>Questions and messages, as Windows task dialogs.</summary>
static class Prompt
{
    public static IWin32Window? Owner;

    public static bool Confirm(string title, string message, string button)
    {
        bool _ = false;
        return Confirm(title, message, button, false, ref _);
    }

    public static bool Confirm(string title, string message, string button, bool suppressible, ref bool dontAskAgain)
    {
        var ok = new TaskDialogButton(button);
        var page = new TaskDialogPage
        {
            Caption = "Codex 切号器",
            Heading = title,
            Text = message,
            Buttons = { ok, new TaskDialogButton("取消") },
            DefaultButton = ok, AllowCancel = true,
            Verification = suppressible ? new TaskDialogVerificationCheckBox("不再询问") : null,
        };
        var result = Show(page);
        if (suppressible) dontAskAgain = page.Verification!.Checked;
        return result == ok;
    }

    public static void Info(string title, string message) =>
        Show(new TaskDialogPage { Caption = "Codex 切号器", Heading = title, Text = message, Buttons = { new TaskDialogButton("确定") }, AllowCancel = true, Icon = TaskDialogIcon.Information });

    public static void Error(Exception error) =>
        Show(new TaskDialogPage
        {
            Caption = "Codex 切号器",
            Heading = error is Core.MultiException ? "操作未完成" : "发生错误",
            Text = error.Message,
            Buttons = { new TaskDialogButton("确定") }, AllowCancel = true, Icon = TaskDialogIcon.Warning,
        });

    static TaskDialogButton Show(TaskDialogPage page) =>
        Owner is Form { Visible: true } form ? TaskDialog.ShowDialog(form, page) : TaskDialog.ShowDialog(page);

    /// <summary>Asks for a line of text. Null when cancelled.</summary>
    public static string? Text(string title, string message, string placeholder, string button = "确定",
                               string initial = "", bool allowEmpty = false)
    {
        using var form = new Form
        {
            Text = "Codex 切号器",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = Owner is Form { Visible: true } ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = Owner is not Form { Visible: true },
            AutoScaleMode = AutoScaleMode.None,
            Font = Theme.Body,
            BackColor = Theme.Window, ForeColor = Theme.Text,
            ClientSize = new Size(460, 10),
            Padding = new Padding(20),
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        var heading = new Label { Text = title, Font = Theme.Heading, AutoSize = true, MaximumSize = new Size(420, 0), Margin = new Padding(0, 0, 0, 8) };
        var text = new Label { Text = message, AutoSize = true, MaximumSize = new Size(420, 0), ForeColor = Theme.Secondary, Margin = new Padding(0, 0, 0, 12) };
        var box = new TextBox { Text = initial, PlaceholderText = placeholder, Width = 420, Margin = new Padding(0, 0, 0, 16) };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
        var ok = new Button { Text = button, DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(90, 30) };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(90, 30) };
        Theme.StyleButton(ok, true); Theme.StyleButton(cancel); buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        layout.Controls.Add(heading);
        layout.Controls.Add(text);
        layout.Controls.Add(box);
        layout.Controls.Add(buttons);
        form.Controls.Add(layout);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        form.AutoSize = true;
        form.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        if (form.DeviceDpi != 96) form.Scale(new SizeF(form.DeviceDpi/96f,form.DeviceDpi/96f));
        void Update() => ok.Enabled = allowEmpty || box.Text.Trim().Length > 0;
        box.TextChanged += (_, _) => Update();
        Update();
        form.Shown += (_, _) => { box.Focus(); box.SelectAll(); };
        var result = Owner is Form { Visible: true } owner ? form.ShowDialog(owner) : form.ShowDialog();
        return result == DialogResult.OK ? box.Text.Trim() : null;
    }
}
