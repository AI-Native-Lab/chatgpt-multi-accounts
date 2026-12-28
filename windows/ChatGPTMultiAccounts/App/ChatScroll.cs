using System.Runtime.InteropServices;
using System.Windows.Automation;
using ChatGPTMultiAccounts.Core;

namespace ChatGPTMultiAccounts.App;

// The desktop deep link selects a thread asynchronously. Use only its own
// jump button, without sending keys to the composer or moving the mouse.
internal static class ChatScroll
{
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr window);

    static readonly string[] Labels =
    [
        "Scroll to bottom", "Przewiń na dół", "Nach unten scrollen", "Ir al final",
        "Faire défiler jusqu’en bas", "Scorri fino in fondo", "Rolar até o final", "Ir para o fim",
        "Naar het einde scrollen", "Posunout dolů", "Rul ned til bunden", "Rulla längst ner",
        "Görgetés az aljára", "En alta kaydır", "Прокрутити вниз", "Прокрутить вниз",
        "滚动到底部", "捲動到底部", "捲動至底部", "一番下までスクロール", "맨 아래로 스크롤"
    ];

    static readonly Condition JumpButton = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new OrCondition(Labels.Select(label => new PropertyCondition(AutomationElement.NameProperty, label)).ToArray()));

    internal static bool Jump(IntPtr window, Func<bool> stillSelected)
    {
        var root = AutomationElement.FromHandle(window);
        var matches = root.FindAll(TreeScope.Descendants, JumpButton);
        if (matches.Count != 1) return false;
        var button = matches[0];
        var box = button.Current.BoundingRectangle;
        double scale = GetDpiForWindow(window) / 96d;
        // Exclude text buttons and other panels with a similarly named action.
        if (scale <= 0 || box.IsEmpty || box.Width / scale is < 18 or > 68 || box.Height / scale is < 18 or > 54 ||
            !button.Current.IsEnabled || button.Current.IsOffscreen ||
            !button.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern) || !stillSelected()) return false;
        ((InvokePattern)pattern).Invoke();
        return true;
    }

    // Called on a worker. Accessibility can become available only after the
    // first probe. Recheck once the last turn and its attachments have laid out.
    internal static async Task Follow(int pid, string home, NotificationScroll target, Func<bool> current, string log)
    {
        long start = Environment.TickCount64;
        IntPtr window = IntPtr.Zero;
        bool selected = false;
        int jumps = 0;
        uint? input = Native.LastInputTick();
        var cursor = Cursor.Position;
        bool Uninterrupted()
        {
            if (!current() || Environment.TickCount64 - start > 6500 || Native.ForegroundChat(pid) != window) return false;
            var tick = Native.LastInputTick();
            var point = Cursor.Position;
            // Moving away from the banner is normal. Stop on a new click,
            // keystroke or wheel input instead of following the user.
            if (tick == null || Control.MouseButtons != MouseButtons.None || tick != input && point == cursor) return false;
            input = tick;
            cursor = point;
            return true;
        }

        try
        {
            for (int attempt = 0; attempt < 18 && current(); attempt++)
            {
                await Task.Delay(window == IntPtr.Zero ? 140 : selected ? 480 : 180).ConfigureAwait(false);
                if (window == IntPtr.Zero)
                {
                    window = Native.ForegroundChat(pid);
                    if (window == IntPtr.Zero) continue;
                }
                if (!Uninterrupted()) break;
                try
                {
                    if (!target.IsSelected(home))
                    {
                        if (selected) break;
                        continue;
                    }
                    if (!selected) { selected = true; continue; }
                    if (Jump(window, () => target.IsSelected(home) && Uninterrupted()) && ++jumps == 2) break;
                    if (jumps > 0 && Environment.TickCount64 - start > 2800) break;
                }
                catch (Exception e) when (e is IOException or COMException or InvalidOperationException
                    or ElementNotAvailableException or ElementNotEnabledException)
                {
                    // A stale element can be replaced while the thread loads.
                }
            }
            if (current()) AccountManager.AppendLog($"Alert scroll. Route matched: {selected}. Jumps: {jumps}.", log);
        }
        catch (Exception e) { AccountManager.AppendLog("Alert scroll unavailable. " + e.GetType().Name, log); }
    }
}
