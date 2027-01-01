using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using DupScout.App.Shell.Logic;

namespace DupScout.Tests.Ui;

/// <summary>
/// Contrast of the colours the app really draws with, computed from the framework's own Fluent theme dictionaries (the app overrides none of these keys, see docs/history/V4_DESIGN_SYSTEM.md):
/// WCAG 2.x AA, text 4.5:1 and UI components / graphics 3:1, for Light and Dark. High contrast: every key the app uses must exist there and the text / background / accent pairs must come from the
/// matching Windows system colours (the real colours are the user's and cannot be rendered here). Translucent brushes are composited over the window background first.
/// Set DUPSCOUT_CONTRAST_REPORT=file to write the full table (used for docs/history/V5_1_1_UX_REPORT.md).
/// </summary>
public class ThemeContrastTests
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Dictionary<string, Rgba>> Cache = new();

    /// <summary>
    /// Snapshot (key to colour) of the framework's theme dictionary. WPF objects belong to the thread that made them, so the dictionary is loaded on a dedicated STA thread that owns an
    /// Application object (needed for the pack://application URI) and only plain colours are handed back.
    /// </summary>
    private static Dictionary<string, Rgba> Theme(string name)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(name, out var d)) return d;
            var snap = new Dictionary<string, Rgba>(); Exception? err = null;
            var t = new Thread(() =>
            {
                try
                {
                    var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    var rd = new ResourceDictionary { Source = new Uri($"pack://application:,,,/PresentationFramework.Fluent;component/Resources/Theme/{name}.xaml", UriKind.Absolute) };
                    foreach (var key in rd.Keys.OfType<string>())
                    {
                        Color? c = rd[key] switch { SolidColorBrush b => b.Color, Color col => col, _ => null };
                        if (c is { } v) snap[key] = new Rgba(v.A, v.R, v.G, v.B);
                    }
                }
                catch (Exception e) { err = e; }
            });
            t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
            if (err != null) throw new InvalidOperationException("Could not load the " + name + " theme dictionary: " + err.Message, err);
            Cache[name] = snap;
            return snap;
        }
    }

    internal static Rgba Colour(string theme, string brushKey)
    {
        var d = Theme(theme);
        Assert.True(d.TryGetValue(brushKey, out var c), $"{theme} dictionary has no colour for {brushKey}");
        return c;
    }

    private static Rgba Flat(string theme, string key) => Contrast.Over(Colour(theme, key), Colour(theme, "SolidBackgroundFillColorBaseBrush"));

    private static Rgba On(string theme, string bgKey) => Flat(theme, bgKey);

    private sealed record Pair(string Fg, string Bg, double Min, string Use, bool Known = false);

    // text colour, what it is drawn on, required ratio, where it is used. Known = a documented shortfall (the table still lists it, the test does not fail on it).
    private static readonly Pair[] Pairs =
    {
        new("TextFillColorPrimaryBrush", "SolidBackgroundFillColorBaseBrush", 4.5, "body text on the window"),
        new("TextFillColorPrimaryBrush", "LayerFillColorDefaultBrush", 4.5, "body text on a page layer"),
        new("TextFillColorPrimaryBrush", "CardBackgroundFillColorDefaultBrush", 4.5, "body text on cards"),
        new("TextFillColorPrimaryBrush", "ControlFillColorDefaultBrush", 4.5, "text on buttons, inputs"),
        new("TextFillColorSecondaryBrush", "SolidBackgroundFillColorBaseBrush", 4.5, "secondary text (captions, hints) on the window"),
        new("TextFillColorSecondaryBrush", "LayerFillColorDefaultBrush", 4.5, "secondary text on a page layer"),
        new("TextFillColorSecondaryBrush", "CardBackgroundFillColorDefaultBrush", 4.5, "secondary text on cards"),
        new("TextFillColorSecondaryBrush", "ControlFillColorSecondaryBrush", 4.5, "secondary text on segmented hosts and badges"),
        new("AccentTextFillColorPrimaryBrush", "SolidBackgroundFillColorBaseBrush", 4.5, "links and accent text on the window"),
        new("AccentTextFillColorPrimaryBrush", "CardBackgroundFillColorDefaultBrush", 4.5, "links and accent text on cards"),
        new("AccentTextFillColorPrimaryBrush", "SystemFillColorAttentionBackgroundBrush", 4.5, "info bars, Info badges"),
        new("TextOnAccentFillColorPrimaryBrush", "AccentFillColorDefaultBrush", 4.5, "text on primary buttons and selected segments"),
        new("SystemFillColorSuccessBrush", "SystemFillColorSuccessBackgroundBrush", 4.5, "Success badges"),
        new("SystemFillColorCautionBrush", "SystemFillColorCautionBackgroundBrush", 4.5, "Caution badges"),
        new("SystemFillColorCriticalBrush", "SystemFillColorCriticalBackgroundBrush", 4.5, "Danger badges, destructive text"),
        new("SystemFillColorCriticalBrush", "CardBackgroundFillColorDefaultBrush", 4.5, "error text on cards"),
        new("SystemFillColorCautionBrush", "SolidBackgroundFillColorBaseBrush", 4.5, "caution text on the window (Start scan reason)"),
        // graphics / UI components (WCAG 1.4.11): 3:1
        new("TextFillColorTertiaryBrush", "SolidBackgroundFillColorBaseBrush", 3.0, "icons and glyphs only (never body text)", Known: false),
        new("ControlStrongStrokeColorDefaultBrush", "SolidBackgroundFillColorBaseBrush", 3.0, "switch / radio outlines"),
        new("AccentFillColorDefaultBrush", "SolidBackgroundFillColorBaseBrush", 3.0, "progress bar, selected indicator, focus"),
        new("FocusStrokeColorOuterBrush", "SolidBackgroundFillColorBaseBrush", 3.0, "keyboard focus ring (outer)"),
        new("FocusStrokeColorOuterBrush", "CardBackgroundFillColorDefaultBrush", 3.0, "keyboard focus ring on cards"),
    };

    public static IEnumerable<object[]> Cases() =>
        from theme in new[] { "Light", "Dark" } from p in Pairs where !p.Known select new object[] { theme, p.Fg, p.Bg, p.Min, p.Use };

    [Theory, MemberData(nameof(Cases))]
    public void Colours_meet_WCAG_AA(string theme, string fg, string bg, double min, string use)
    {
        var back = On(theme, bg);
        var front = Contrast.Over(Colour(theme, fg), back);
        var ratio = Contrast.Ratio(front, back);
        Assert.True(ratio >= min, $"{theme}: {fg} {front} on {bg} {back} ({use}) = {ratio:0.00}:1, needs {min}:1");
    }

    [Fact]
    public void Contrast_maths_matches_the_WCAG_reference_values()
    {
        Assert.Equal(21.0, Contrast.Ratio(Rgba.Opaque(0, 0, 0), Rgba.Opaque(255, 255, 255)), 2);
        Assert.Equal(1.0, Contrast.Ratio(Rgba.Opaque(128, 128, 128), Rgba.Opaque(128, 128, 128)), 2);
        Assert.Equal(4.54, Contrast.Ratio(Rgba.Opaque(118, 118, 118), Rgba.Opaque(255, 255, 255)), 2);     // #767676 on white is the classic 4.5:1 grey
        var half = Contrast.Over(new Rgba(128, 0, 0, 0), Rgba.Opaque(255, 255, 255));      // 50 % black over white is mid grey
        Assert.InRange(half.R, 127, 128); Assert.Equal(255, half.A);
    }

    [Fact]
    public void Disabled_and_tertiary_text_are_not_used_for_body_text_but_are_reported()
    {
        // not asserted: WCAG exempts disabled controls, and tertiary text in Light is below 4.5:1 which is why the design system uses it for glyphs only (checked in ThemeUsageTests)
        foreach (var theme in new[] { "Light", "Dark" })
        {
            var back = On(theme, "SolidBackgroundFillColorBaseBrush");
            Assert.True(Contrast.Ratio(Contrast.Over(Colour(theme, "TextFillColorTertiaryBrush"), back), back) >= 3.0, theme + " tertiary glyph colour is below 3:1");
        }
    }

    /// <summary>High contrast: the framework dictionary maps text to WindowText, backgrounds to Window, accent fills to Highlight and text-on-accent to HighlightText, so Windows' user-chosen pairs apply.</summary>
    [Fact]
    public void High_contrast_dictionary_maps_text_and_backgrounds_to_system_colours()
    {
        Assert.Equal(Eq(SystemColors.WindowTextColor), Colour("HC", "TextFillColorPrimaryBrush"));
        Assert.Equal(Eq(SystemColors.WindowColor), Colour("HC", "SolidBackgroundFillColorBaseBrush"));
        // NOT asserted, and the reason for Themes/HighContrast.xaml: the framework maps AccentFillColorDefault to the accent colour (not Highlight), TextOnAccent to WindowText (not HighlightText)
        // and AccentTextFillColorPrimary to a fixed navy; see UxAuditTests
        Assert.Equal(Eq(SystemColors.WindowColor), Colour("HC", "CardBackgroundFillColorDefaultBrush"));
        // stroke colours must not vanish into the background
        foreach (var k in new[] { "ControlStrokeColorDefaultBrush", "CardStrokeColorDefaultBrush", "ControlStrongStrokeColorDefaultBrush", "FocusStrokeColorOuterBrush" })
            Assert.NotEqual(Colour("HC", "SolidBackgroundFillColorBaseBrush"), Colour("HC", k));
    }

    private static Rgba Eq(Color c) => new(c.A, c.R, c.G, c.B);

    /// <summary>Every theme brush the app asks for must exist in Light, Dark and High contrast (otherwise that control silently loses its colour in one of them).</summary>
    [Fact]
    public void Every_theme_brush_the_app_uses_exists_in_Light_Dark_and_HighContrast()
    {
        var root = RepoRoot();
        var xaml = Directory.GetFiles(Path.Combine(root, "src", "DupScout.App"), "*.xaml", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\")).ToList();
        // HighContrast.xaml re-defines framework keys on purpose, so it does not count as "defined by the app"
        var defined = new HashSet<string>(xaml.Where(f => !f.EndsWith("HighContrast.xaml")).SelectMany(f => Regex.Matches(File.ReadAllText(f), "x:Key=\"([^\"]+)\"").Select(m => m.Groups[1].Value)));
        var code = Directory.GetFiles(Path.Combine(root, "src", "DupScout.App"), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\"));
        var used = new HashSet<string>();
        foreach (var f in xaml) foreach (Match m in Regex.Matches(File.ReadAllText(f), @"\{(?:Dynamic|Static)Resource (\w+)\}")) used.Add(m.Groups[1].Value);
        foreach (var f in code) foreach (Match m in Regex.Matches(File.ReadAllText(f), "\"(\\w+FillColor\\w*Brush|\\w+StrokeColor\\w*Brush)\"")) used.Add(m.Groups[1].Value);
        var themeKeys = used.Where(k => !defined.Contains(k) && Regex.IsMatch(k, "(Fill|Stroke)Color")).OrderBy(k => k).ToList();
        Assert.True(themeKeys.Count > 20, "found only " + themeKeys.Count + " theme keys: the scan is broken");
        var missing = new List<string>();
        foreach (var theme in new[] { "Light", "Dark", "HC" })
            foreach (var k in themeKeys)
                if (!Theme(theme).ContainsKey(k)) missing.Add($"{theme}:{k}");
        Assert.True(missing.Count == 0, "theme keys missing from the framework dictionary: " + string.Join(", ", missing));
    }

    [Fact]
    public void Writes_the_contrast_table_when_asked()
    {
        var path = Environment.GetEnvironmentVariable("DUPSCOUT_CONTRAST_REPORT");
        if (string.IsNullOrEmpty(path)) return;
        var sb = new StringBuilder("| Theme | Text / graphic | On | Foreground | Background | Ratio | Needs | Result | Use |\n|---|---|---|---|---|---|---|---|---|\n");
        foreach (var theme in new[] { "Light", "Dark" })
            foreach (var p in Pairs)
            {
                var back = On(theme, p.Bg); var front = Contrast.Over(Colour(theme, p.Fg), back); var r = Contrast.Ratio(front, back);
                sb.AppendLine($"| {theme} | {p.Fg.Replace("Brush", "")} | {p.Bg.Replace("Brush", "")} | {front} | {back} | {r:0.00} | {p.Min:0.#} | {(r >= p.Min ? "pass" : "FAIL")} | {p.Use} |");
            }
        // extra informational rows: disabled text, stroke of a plain button, tertiary text as body text
        foreach (var theme in new[] { "Light", "Dark" })
            foreach (var (fg, bg, use) in new[] { ("TextFillColorTertiaryBrush", "CardBackgroundFillColorDefaultBrush", "tertiary text as body text (NOT used for text)"), ("TextFillColorDisabledBrush", "ControlFillColorDefaultBrush", "disabled text (exempt)"), ("ControlStrokeColorDefaultBrush", "ControlFillColorDefaultBrush", "button outline (decorative; label identifies the control)") })
            {
                var back = On(theme, bg); var front = Contrast.Over(Colour(theme, fg), back); var r = Contrast.Ratio(front, back);
                sb.AppendLine($"| {theme} | {fg.Replace("Brush", "")} | {bg.Replace("Brush", "")} | {front} | {back} | {r:0.00} | info | info | {use} |");
            }
        // high contrast: which Windows system colour each key the app uses resolves to (identified by comparing with this session's SystemColors)
        sb.AppendLine().AppendLine("| High contrast key | Resolves to |").AppendLine("|---|---|");
        var sys = new (string Name, Color C)[] { ("WindowText", SystemColors.WindowTextColor), ("Window", SystemColors.WindowColor), ("Highlight", SystemColors.HighlightColor), ("HighlightText", SystemColors.HighlightTextColor),
            ("HotTrack", SystemColors.HotTrackColor), ("GrayText", SystemColors.GrayTextColor), ("ControlText", SystemColors.ControlTextColor), ("Control", SystemColors.ControlColor), ("ControlLight", SystemColors.ControlLightColor),
            ("ControlDark", SystemColors.ControlDarkColor), ("ActiveBorder", SystemColors.ActiveBorderColor) };
        foreach (var kv in Theme("HC").OrderBy(k => k.Key).Where(k => k.Key.EndsWith("Brush")))
        {
            var m = sys.Where(s => s.C.R == kv.Value.R && s.C.G == kv.Value.G && s.C.B == kv.Value.B).Select(s => s.Name).ToList();
            sb.AppendLine($"| {kv.Key.Replace("Brush", "")} | {(m.Count > 0 ? string.Join(" / ", m) : "(not a system colour: " + kv.Value + ")")}{(kv.Value.A < 255 ? " alpha " + kv.Value.A : "")} |");
        }
        File.WriteAllText(path, sb.ToString());
    }

    internal static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "DupScout.sln"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("DupScout.sln not found above " + AppContext.BaseDirectory);
    }
}
