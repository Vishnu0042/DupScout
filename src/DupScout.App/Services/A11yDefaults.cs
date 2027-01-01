using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace DupScout.App.Services;

/// <summary>
/// App-wide accessibility fixes for framework controls whose built-in templates cannot be changed from XAML one by one (registered once at startup, see <see cref="Register"/>):
/// Expander headers (the toggle button inside the framework template had no UIA name when the header was not a plain string, and was only as tall as its text line, about 15 DIPs).
/// </summary>
internal static class A11yDefaults
{
    /// <summary>Minimum height of an Expander's header button (DIPs), the same 32 as every other button in the design system.</summary>
    public const double MinHeaderHeight = 32;

    public static void Register()
    {
        // SizeChanged, not Loaded: a class handler for Loaded is never called (WPF only broadcasts Loaded to elements with an instance handler); SizeChanged fires after the first layout
        EventManager.RegisterClassHandler(typeof(Expander), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((s, e) => OnExpanderLoaded(s, e)));
        EventManager.RegisterClassHandler(typeof(ItemsControl), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((s, e) => OnItemsControlLoaded(s, e)));
    }

    // A plain ItemsControl (not a ListBox) wraps every item in a ContentPresenter whose UI Automation name defaults to the item's ToString(): a screen reader
    // read "CategoryTile { Key = exact, Title = ... }" or "DupScout.App.Pages.RecentScanRow". Name each wrapper after the text that is actually shown in it.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ItemsControl, object> Hooked = new();
    private const int MaxNamedItems = 400;

    private static void OnItemsControlLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ItemsControl ic || ic.GetType() != typeof(ItemsControl)) return;     // ListBox, ComboBox, TreeView ... have their own item peers and names
        if (Hooked.TryGetValue(ic, out _)) return;
        Hooked.Add(ic, new object());
        ic.ItemContainerGenerator.StatusChanged += (_, _) => { if (ic.ItemContainerGenerator.Status == System.Windows.Controls.Primitives.GeneratorStatus.ContainersGenerated) NameItemsLater(ic); };
        NameItemsLater(ic);
    }

    private static void NameItemsLater(ItemsControl ic) =>
        ic.Dispatcher.BeginInvoke(new Action(() => NameItems(ic)), System.Windows.Threading.DispatcherPriority.ContextIdle);

    internal static void NameItems(ItemsControl ic)
    {
        int n = Math.Min(ic.Items.Count, MaxNamedItems);
        for (int i = 0; i < n; i++)
        {
            if (ic.Items[i] is string) continue;                                    // a string item already has its text as its name
            if (ic.ItemContainerGenerator.ContainerFromIndex(i) is not DependencyObject c) continue;
            if (!string.IsNullOrWhiteSpace(AutomationProperties.GetName(c))) continue;
            var text = HeaderText(c);
            AutomationProperties.SetName(c, text.Length > 0 ? text : " ");           // " " rather than "": an empty name makes WPF fall back to the item's ToString()
        }
    }

    private static void OnExpanderLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander ex) return;
        ex.ApplyTemplate();
        if (ex.Template?.FindName("HeaderSite", ex) is not ToggleButton tb) return;
        if (tb.MinHeight < MinHeaderHeight) tb.MinHeight = MinHeaderHeight;
        if (!string.IsNullOrWhiteSpace(AutomationProperties.GetName(tb))) return;
        var name = AutomationProperties.GetName(ex);
        if (string.IsNullOrWhiteSpace(name)) name = HeaderText(ex.Header);
        if (!string.IsNullOrWhiteSpace(name)) AutomationProperties.SetName(tb, name);
    }

    /// <summary>Readable text of an Expander header: the string itself, or the text of the TextBlocks inside a header panel (glyph-only blocks and icon fonts are skipped).</summary>
    internal static string HeaderText(object? header)
    {
        switch (header)
        {
            case null: return "";
            case string s: return s.Trim();
            case TextBlock t: return IsIconFont(t) ? "" : t.Text.Trim();
            case DependencyObject d:
                var parts = new List<string>();
                Collect(d, parts);
                return string.Join(" ", parts).Trim();
            default: return header.ToString() ?? "";
        }
    }

    private static void Collect(DependencyObject d, List<string> parts)
    {
        if (d is TextBlock t) { if (!IsIconFont(t) && !string.IsNullOrWhiteSpace(t.Text)) parts.Add(t.Text.Trim()); return; }
        int n = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetChildrenCount(d) : 0;
        if (n == 0) foreach (var c in LogicalTreeHelper.GetChildren(d)) { if (c is DependencyObject cd) Collect(cd, parts); }
        else for (int i = 0; i < n; i++) Collect(VisualTreeHelper.GetChild(d, i), parts);
    }

    private static bool IsIconFont(TextBlock t) => t.FontFamily?.Source?.Contains("Icons", StringComparison.OrdinalIgnoreCase) == true || t.FontFamily?.Source?.Contains("MDL2", StringComparison.OrdinalIgnoreCase) == true;
}
