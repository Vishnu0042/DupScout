using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DupScout.App.Services;

/// <summary>
/// QA aid (never active without the switch): <c>--keys "focus,Down,Down,Enter,wait:800,Escape"</c> raises those key presses on the element that has (logical) keyboard focus of the main window,
/// one every 300 ms, starting after <c>--keys-at</c> ms, and appends one line per step to <c>--keys-log file</c> (focused element, its automation name). It exists so keyboard behaviour can be checked
/// without sending input to the real desktop. Limits: raised events cannot carry Ctrl/Alt/Shift (WPF reads those from the real keyboard), so only plain keys can be driven.
/// Tokens: a key name (Down, Enter, Escape, Back, Delete, Right, Tab...), <c>focus</c> or <c>focus:PeoplePanel</c> (focus the first visible list item, optionally inside the first control of that type name), <c>wait:ms</c>, <c>log</c> (record state without a key).
/// </summary>
internal static class QaKeys
{
    public static void Start(Window win, string tokens, int startMs, string? logFile)
    {
        var list = tokens.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        int i = 0;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(100, startMs)) };
        void Log(string step)
        {
            if (logFile == null) return;
            try
            {
                var el = FocusManager.GetFocusedElement(win) as DependencyObject;
                string name = el == null ? "(none)" : $"{el.GetType().Name} \"{AutomationProperties.GetName(el)}\"";
                System.IO.File.AppendAllText(logFile, $"{step,-14} focus: {name}\n");
            }
            catch { }
        }
        t.Tick += (_, _) =>
        {
            t.Interval = TimeSpan.FromMilliseconds(300);
            if (i >= list.Count) { t.Stop(); return; }
            var tok = list[i++];
            try
            {
                if (tok.StartsWith("wait:", StringComparison.OrdinalIgnoreCase) && int.TryParse(tok[5..], out var ms)) { t.Interval = TimeSpan.FromMilliseconds(ms); return; }
                if (tok.Equals("log", StringComparison.OrdinalIgnoreCase)) { Log(tok); return; }
                if (tok.StartsWith("focus", StringComparison.OrdinalIgnoreCase)) { var scope = tok.Length > 6 ? FindType(win, tok[6..]) : win; FirstItem(scope ?? win)?.Focus(); Log(tok); return; }
                if (!Enum.TryParse<Key>(tok, true, out var key)) { Log("?" + tok); return; }
                var target = (FocusManager.GetFocusedElement(win) as IInputElement) ?? Keyboard.FocusedElement ?? win;
                var src = PresentationSource.FromVisual(win);
                foreach (var ev in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent })
                {
                    var args = new KeyEventArgs(Keyboard.PrimaryDevice, src, Environment.TickCount, key) { RoutedEvent = ev };
                    target.RaiseEvent(args);
                    if (args.Handled) break;
                }
                Log(tok);
            }
            catch (Exception ex) { Log(tok + " FAILED " + ex.Message); }
        };
        t.Start();
    }

    private static DependencyObject? FindType(DependencyObject root, string typeName)
    {
        for (int k = 0; k < VisualTreeHelper.GetChildrenCount(root); k++)
        {
            var c = VisualTreeHelper.GetChild(root, k);
            if (c.GetType().Name.Equals(typeName, StringComparison.OrdinalIgnoreCase)) return c;
            if (FindType(c, typeName) is { } r) return r;
        }
        return null;
    }

    private static UIElement? FirstItem(DependencyObject root)
    {
        for (int k = 0; k < VisualTreeHelper.GetChildrenCount(root); k++)
        {
            var c = VisualTreeHelper.GetChild(root, k);
            if (c is ListBoxItem or Border && c is UIElement { Focusable: true, IsVisible: true } fe) return fe;
            if (FirstItem(c) is { } r) return r;
        }
        return null;
    }
}
