using System.Windows;
using System.Windows.Media;

namespace DupScout.App.Services;

/// <summary>
/// Windows high contrast fallback: while <see cref="SystemParameters.HighContrast"/> is on, <c>Themes/HighContrast.xaml</c> is merged last into the application and every open window,
/// so every brush the app uses becomes a Windows system colour (WindowText, Window, Control, Highlight, HighlightText, HotTrack, GrayText).
/// QA aid: <c>DUPSCOUT_QA_HIGHCONTRAST=1</c> forces it on for one run (the real system setting cannot be switched here), and with <c>=black</c> / <c>=white</c> it also replaces the system
/// colours by a typical "High contrast black" / "High contrast white" palette so the result can be rendered. Real Windows high contrast has not been verified on hardware.
/// </summary>
internal static class HighContrastTheme
{
    private static readonly Uri Source = new("pack://application:,,,/Themes/HighContrast.xaml", UriKind.Absolute);

    private static string? Qa => Environment.GetEnvironmentVariable("DUPSCOUT_QA_HIGHCONTRAST");
    public static bool Forced => !string.IsNullOrEmpty(Qa) && Qa != "0";
    public static bool Active => SystemParameters.HighContrast || Forced;

    private static readonly List<ResourceDictionary> Added = new();
    /// <summary>The fallback dictionary each window currently carries (dialogs are created after the theme was applied, so they get theirs when they load).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, ResourceDictionary> PerWindow = new();

    private static ResourceDictionary Make()
    {
        var dict = new ResourceDictionary();
        if (Forced && QaPalette() is { } pal) dict.MergedDictionaries.Add(pal);       // QA palette first: the HighContrast.xaml entries below look the system colours up through it
        dict.MergedDictionaries.Add(new ResourceDictionary { Source = Source });
        return dict;
    }

    private static void AddTo(Window w) { var d = Make(); w.Resources.MergedDictionaries.Add(d); PerWindow.AddOrUpdate(w, d); }

    /// <summary>Removes the previous fallback dictionaries and, when high contrast is active, adds fresh ones as the LAST merged dictionary of the application and of each window.</summary>
    public static void Apply(Application app, IEnumerable<Window> windows)
    {
        var list = windows.ToList();
        foreach (var d in Added) app.Resources.MergedDictionaries.Remove(d);
        Added.Clear();
        foreach (var w in list) if (PerWindow.TryGetValue(w, out var old)) { w.Resources.MergedDictionaries.Remove(old); PerWindow.Remove(w); }
        if (!Active) return;
        var appDict = Make(); app.Resources.MergedDictionaries.Add(appDict); Added.Add(appDict);
        foreach (var w in list) AddTo(w);
    }

    /// <summary>A window opened after <see cref="Apply"/> (a dialog, the people picker, the compare window) gets the fallback too: the framework's own theme dictionary sits in the window's resources and would otherwise win over the application-level one.</summary>
    public static void ApplyTo(Window w)
    {
        if (!Active) return;
        if (PerWindow.TryGetValue(w, out var d) && w.Resources.MergedDictionaries.Contains(d)) return;
        AddTo(w);
    }

    private static ResourceDictionary? QaPalette()
    {
        var kind = Qa?.ToLowerInvariant();
        if (kind is not ("black" or "white" or "1")) return null;
        bool white = kind == "white";
        // typical Windows "High contrast black" (Night sky-like defaults) and "High contrast white" system colours
        Color window = white ? Colors.White : Colors.Black, text = white ? Colors.Black : Colors.White;
        Color highlight = white ? Color.FromRgb(0x37, 0x00, 0x6E) : Color.FromRgb(0x1A, 0xEB, 0xFF), highlightText = white ? Colors.White : Colors.Black;
        Color hot = white ? Color.FromRgb(0x00, 0x00, 0x9E) : Color.FromRgb(0xFF, 0xFF, 0x00), gray = white ? Color.FromRgb(0x60, 0x00, 0x00) : Color.FromRgb(0x3F, 0xF2, 0x3F);
        var d = new ResourceDictionary();
        void Put(ResourceKey colorKey, Color c) => d[colorKey] = c;
        Put(SystemColors.WindowColorKey, window); Put(SystemColors.ControlColorKey, window); Put(SystemColors.WindowTextColorKey, text); Put(SystemColors.ControlTextColorKey, text);
        Put(SystemColors.HighlightColorKey, highlight); Put(SystemColors.HighlightTextColorKey, highlightText); Put(SystemColors.HotTrackColorKey, hot); Put(SystemColors.GrayTextColorKey, gray);
        return d;
    }
}
