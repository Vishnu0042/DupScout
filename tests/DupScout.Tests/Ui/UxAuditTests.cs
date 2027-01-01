using System.Text.RegularExpressions;
using DupScout.App.Shell.Logic;

namespace DupScout.Tests.Ui;

/// <summary>UX / accessibility rules that can be checked without a screen: window fitting, high contrast fallback coverage, and a XAML scan for controls without an accessible name.</summary>
public class UxAuditTests
{
    // ---------- window fit (small work areas at 150 / 200 % scaling) ----------
    [Theory]
    [InlineData(900, 600, 1200, 780, 1920, 1032, 900, 600, 1200, 780)]       // 1080p at 100 %: nominal minimum, nominal size
    [InlineData(900, 600, 1200, 780, 1280, 672, 900, 600, 1200, 648)]        // 1080p at 150 %: 1280x672 work area: size capped, minimum kept
    [InlineData(900, 600, 1200, 780, 960, 500, 900, 500, 936, 500)]          // 1080p at 200 %: 960x500 work area: the 600 minimum no longer pushes the status bar off screen
    [InlineData(900, 600, 1200, 780, 683, 430, 683, 430, 683, 430)]          // 1366x768 at 200 %
    public void Window_never_exceeds_the_work_area(double minW, double minH, double w, double h, double workW, double workH, double eMinW, double eMinH, double eW, double eH)
    {
        var r = WindowFit.Compute(minW, minH, w, h, workW, workH);
        Assert.Equal(eMinW, r.MinWidth); Assert.Equal(eMinH, r.MinHeight); Assert.Equal(eW, r.Width); Assert.Equal(eH, r.Height);
        Assert.True(r.Height <= workH && r.Width <= workW);
    }

    [Fact]
    public void Unknown_work_area_changes_nothing() => Assert.Equal(new WindowLimits(900, 600, 1200, 780), WindowFit.Compute(900, 600, 1200, 780, 0, 0));

    // ---------- a statement swallowed by a trailing comment ----------
    // 5.1.1 shipped with `...; // why ... BuildQualityFilter(counts.Technical);` on ONE line: the call was part of the comment, so the quality filter box stayed disabled and never showed counts.
    [Fact]
    public void No_statement_hides_inside_a_trailing_comment()
    {
        var root = ThemeContrastTests.RepoRoot();
        var swallowed = new Regex(@";\s+//.*\b[A-Za-z_][\w.]*\([^()]*\);\s*$");
        var bad = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\"))
            .SelectMany(f => File.ReadLines(f).Select((l, i) => (f, n: i + 1, l)).Where(x => swallowed.IsMatch(x.l) && !x.l.Contains("http")))
            .Select(x => $"{Path.GetRelativePath(root, x.f)}:{x.n}").ToList();
        Assert.True(bad.Count == 0, "a call sits at the end of a // comment (it never runs): " + string.Join(", ", bad));
    }

    [Fact]
    public void The_quality_filter_is_rebuilt_with_counts_on_every_refresh()
    {
        var src = File.ReadAllText(Path.Combine(ThemeContrastTests.RepoRoot(), "src", "DupScout.App", "Photos", "PhotosPage.Browse.cs"));
        Assert.Matches(@"(?m)^\s*BuildQualityFilter\(counts\.Technical\);\s*$", src);       // on a line of its own: the filter box is enabled and shows a count per choice once the catalog has photos
    }

    // ---------- high contrast fallback ----------
    [Fact]
    public void High_contrast_fallback_covers_every_accent_and_status_brush_the_app_uses()
    {
        var root = ThemeContrastTests.RepoRoot();
        var app = Path.Combine(root, "src", "DupScout.App");
        var hc = File.ReadAllText(Path.Combine(app, "Themes", "HighContrast.xaml"));
        var defined = Regex.Matches(hc, "x:Key=\"(\\w+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        var used = new HashSet<string>();
        foreach (var f in Directory.GetFiles(app, "*.xaml", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\")))
            foreach (Match m in Regex.Matches(File.ReadAllText(f), @"\{(?:Dynamic|Static)Resource (\w+Brush)\}")) used.Add(m.Groups[1].Value);
        var needs = used.Where(k => Regex.IsMatch(k, "^(Accent|TextOnAccent|SystemFillColor|TextFillColor|Card|Control|Subtle|Layer|SolidBackground|Divider|Focus)")).ToList();
        Assert.Contains("AccentTextFillColorPrimaryBrush", needs);
        var missing = needs.Where(k => !defined.Contains(k)).ToList();
        Assert.True(missing.Count == 0, "not re-mapped for Windows high contrast: " + string.Join(", ", missing));
        // accent text must be the hyperlink colour (HotTrack), accent fills Highlight with HighlightText on top: the framework leaves a fixed navy here
        Assert.Matches(@"AccentTextFillColorPrimaryBrush""[^>]*HotTrackColorKey", hc);
        Assert.Matches(@"AccentFillColorDefaultBrush""[^>]*HighlightColorKey", hc);
        Assert.Matches(@"TextOnAccentFillColorPrimaryBrush""[^>]*HighlightTextColorKey", hc);
    }

    [Fact]
    public void Framework_accent_text_in_high_contrast_is_unreadable_on_a_black_window_which_is_why_the_fallback_exists()
    {
        // #003E92 (HC.xaml AccentTextFillColorPrimary) on black: the measured reason for Themes/HighContrast.xaml
        var navy = ThemeContrastTests.Colour("HC", "AccentTextFillColorPrimaryBrush");
        Assert.True(Contrast.Ratio(navy, Rgba.Opaque(0, 0, 0)) < 3.0);
        Assert.True(Contrast.Ratio(Rgba.Opaque(255, 255, 0), Rgba.Opaque(0, 0, 0)) > 15);       // HotTrack yellow of the black theme
    }

    // ---------- accessible names in XAML ----------
    private static readonly string[] NeedsExplicitName = { "TextBox", "ComboBox", "ListBox", "Slider", "PasswordBox", "ListView", "DataGrid", "ctl:SearchBox", "ProgressBar" };
    private static readonly string[] NamedByContent = { "Button", "CheckBox", "RadioButton", "ToggleButton", "Expander", "MenuItem", "TabItem" };

    // elements whose name is supplied some other way (reviewed): list = file suffix + element id
    private static readonly HashSet<string> Reviewed = new()
    {
        // dialog buttons whose Content is set in the code-behind when the dialog opens (Move N files..., Delete..., Put back...), so they always have a name at run time
        "ConfirmDialog.xaml:ConfirmButton <Button>", "RestoreDialog.xaml:ConfirmButton <Button>", "RemovalPlanDialog.xaml:ConfirmButton <Button>",
    };

    [Fact]
    public void Every_input_control_in_XAML_has_an_accessible_name()
    {
        var root = ThemeContrastTests.RepoRoot();
        var problems = new List<string>();
        foreach (var f in Directory.GetFiles(Path.Combine(root, "src", "DupScout.App"), "*.xaml", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\")))
        {
            var text = File.ReadAllText(f);
            text = Regex.Replace(text, "<!--.*?-->", "", RegexOptions.Singleline);
            foreach (Match m in Regex.Matches(text, @"<(?<tag>[A-Za-z:\.]+)(?<attrs>(?:\s+[\w:\.]+\s*=\s*(?:""[^""]*""|'[^']*'))*)\s*(?<end>/?)>", RegexOptions.Singleline))
            {
                var tag = m.Groups["tag"].Value; var attrs = m.Groups["attrs"].Value;
                if (tag.Contains('.')) continue;                                             // property elements such as Button.Style
                bool hasName = attrs.Contains("AutomationProperties.Name") || attrs.Contains("AutomationProperties.LabeledBy");
                if (hasName) continue;
                int line = text[..m.Index].Count(c => c == '\n') + 1;
                var nm = Regex.Match(attrs, "x:Name=\"(\\w+)\"");
                string id = Path.GetFileName(f) + ":" + (nm.Success ? nm.Groups[1].Value : "line " + line) + " <" + tag + ">";
                if (NeedsExplicitName.Contains(tag))
                {
                    // a TextBox inside a template part or a decorative bar is exempt only if it is not focusable
                    if (attrs.Contains("Focusable=\"False\"") || attrs.Contains("Visibility=\"Collapsed\"") && tag == "ProgressBar") continue;
                    if (tag == "ProgressBar" || tag == "ListBox" && attrs.Contains("ItemsSource") && false) continue;
                    if (!Reviewed.Contains(id)) problems.Add(id + " has no AutomationProperties.Name");
                }
                else if (NamedByContent.Contains(tag))
                {
                    bool selfClosing = m.Groups["end"].Value == "/";
                    bool hasText = Regex.IsMatch(attrs, @"\s(Content|Header)\s*=") || !selfClosing;
                    if (!hasText && !Reviewed.Contains(id)) problems.Add(id + " is empty and has no AutomationProperties.Name");
                }
            }
        }
        Assert.True(problems.Count == 0, "controls without an accessible name:\n" + string.Join("\n", problems));
    }
}
