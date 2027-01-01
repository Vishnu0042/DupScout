using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace DupScout.App.Services;

/// <summary>
/// After a dialog or an action rebuilds a page, the control that had keyboard focus is often gone (a toast's Undo button, a list row, the Move button of a view that reloaded) and WPF leaves focus
/// on the bare window: the next Tab starts again at the navigation rail and a screen reader announces nothing. <see cref="After"/> checks once the UI has settled and, only if focus was lost,
/// moves it to a sensible fallback control. It never steals focus from a control that still has it.
/// </summary>
internal static class FocusRescue
{
    public static bool IsLost(FrameworkElement scope)
    {
        var win = Window.GetWindow(scope);
        if (win == null || !win.IsVisible) return false;
        var f = FocusManager.GetFocusedElement(win) as FrameworkElement;
        return f == null || f is Window || !f.IsLoaded || !f.IsVisible || !f.IsEnabled || !f.Focusable;
    }

    /// <param name="scope">any element of the page (used to find the window)</param>
    /// <param name="fallback">returns the element to focus when focus was lost (called late, after layout; may return null)</param>
    public static void After(FrameworkElement scope, Func<IInputElement?> fallback) =>
        scope.Dispatcher.BeginInvoke(new Action(() =>
        {
            try { if (IsLost(scope) && fallback() is { } target) target.Focus(); }
            catch { /* focus is a courtesy, never a failure */ }
        }), DispatcherPriority.ApplicationIdle);
}
