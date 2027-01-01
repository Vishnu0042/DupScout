using DupScout.App.Pages.Logic;
using DupScout.App.Shell.Logic;
using DupScout.Core.Models;

namespace DupScout.Tests.Ui;

public class NavMapTests
{
    private static bool ResultsKeys(string k) => k is "results" or "exact" or "modified" or "possible" or "images" or "videos" or "documents" or "audio" or "allfiles" or "review";

    [Theory]
    [InlineData("dashboard", "dashboard", "dashboard")]
    [InlineData("newscan", "newscan", "newscan")]
    [InlineData("refsearch", "refsearch", "refsearch")]
    [InlineData("photos", "photos", "photos")]
    [InlineData("quarantine", "quarantine", "quarantine")]
    [InlineData("history", "history", "history")]
    [InlineData("models", "models", "models")]
    [InlineData("settings", "settings", "settings")]
    [InlineData("performance", "settings", "performance")]
    [InlineData("progress", "newscan", "progress")]
    public void Every_page_key_has_a_rail_item_and_a_page(string key, string nav, string page)
    {
        var t = NavMap.Resolve(key, false, ResultsKeys);
        Assert.Equal(nav, t.NavKey); Assert.Equal(page, t.PageKey);
        Assert.True(NavMap.IsRailKey(t.NavKey));
    }

    [Theory]
    [InlineData("results"), InlineData("exact"), InlineData("images"), InlineData("videos"), InlineData("documents"), InlineData("audio"), InlineData("allfiles"), InlineData("review")]
    public void Result_keys_all_live_under_the_Results_item(string key)
    {
        var t = NavMap.Resolve(key, false, ResultsKeys);
        Assert.Equal("results", t.NavKey); Assert.Equal("results", t.PageKey);
    }

    [Fact]
    public void Scan_shows_the_progress_view_while_it_is_pinned_open()
    {
        Assert.Equal("progress", NavMap.Resolve("newscan", true, ResultsKeys).PageKey);
        Assert.Equal("newscan", NavMap.Resolve("newscan", true, ResultsKeys).NavKey);
        Assert.Equal("newscan", NavMap.Resolve("newscan", false, ResultsKeys).PageKey);
    }

    [Theory]
    [InlineData(null), InlineData(""), InlineData("nonsense"), InlineData("  ")]
    public void Unknown_keys_go_home(string? key)
    {
        var t = NavMap.Resolve(key, false, ResultsKeys);
        Assert.Equal("dashboard", t.NavKey); Assert.Equal("dashboard", t.PageKey);
    }

    [Fact]
    public void Keys_are_case_insensitive() => Assert.Equal("history", NavMap.Resolve("HISTORY", false, ResultsKeys).PageKey);

    [Fact]
    public void Rail_has_no_duplicates_and_the_footer_is_AI_models_then_Settings()
    {
        var all = NavMap.MainKeys.Concat(NavMap.FooterKeys).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.Equal(new[] { "models", "settings" }, NavMap.FooterKeys);
        Assert.Equal("dashboard", NavMap.MainKeys[0]);
    }

    [Theory]
    [InlineData("exact", "exact")]
    [InlineData("Modified", "modified")]
    [InlineData("possible", "possible")]
    [InlineData("images", "modified")]
    [InlineData("review", "possible")]
    [InlineData("documents", "documents")]
    [InlineData("videos", "videos")]
    [InlineData("audio", "audio")]
    [InlineData("allfiles", "allfiles")]
    [InlineData("", "results")]
    [InlineData("whatever", "results")]
    public void Home_category_tiles_map_to_existing_results_keys(string category, string key)
    {
        Assert.Equal(key, NavMap.ResultsKey(category));
        Assert.True(ResultsKeys(NavMap.ResultsKey(category)));
    }
}

public class ScanPresetTests
{
    [Fact]
    public void Quick_is_exact_only_Photos_is_images_only_Everything_is_all()
    {
        Assert.Equal(new FindFlags(false, false, false, false, false), ScanPresets.Flags(ScanPreset.Quick));
        Assert.Equal(new FindFlags(true, false, false, false, false), ScanPresets.Flags(ScanPreset.Photos));
        Assert.Equal(new FindFlags(true, true, true, true, true), ScanPresets.Flags(ScanPreset.Everything));
    }

    [Theory]
    [InlineData(ScanPreset.Quick), InlineData(ScanPreset.Photos), InlineData(ScanPreset.Everything)]
    public void Detect_round_trips_each_preset(ScanPreset p) => Assert.Equal(p, ScanPresets.Detect(ScanPresets.Flags(p)));

    [Fact]
    public void Any_other_mix_is_Custom()
    {
        Assert.Equal(ScanPreset.Custom, ScanPresets.Detect(new FindFlags(true, false, true, false, false)));
        Assert.Equal(ScanPreset.Custom, ScanPresets.Detect(new FindFlags(false, true, false, false, false)));
        Assert.Equal(ScanPreset.Custom, ScanPresets.Detect(new FindFlags(true, true, true, true, false)));
    }

    [Fact]
    public void Summary_is_plain_language_and_always_starts_with_exact_copies()
    {
        Assert.Equal("exact copies", ScanPresets.Summary(ScanPresets.Flags(ScanPreset.Quick)));
        Assert.Equal("exact copies and similar photos", ScanPresets.Summary(ScanPresets.Flags(ScanPreset.Photos)));
        var all = ScanPresets.Summary(ScanPresets.Flags(ScanPreset.Everything));
        Assert.StartsWith("exact copies, similar photos", all);
        Assert.EndsWith("and archives", all);
        Assert.DoesNotContain("hash", all, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Every_preset_has_a_title_description_and_glyph()
    {
        foreach (var p in Enum.GetValues<ScanPreset>())
        {
            Assert.False(string.IsNullOrWhiteSpace(ScanPresets.Title(p)));
            Assert.False(string.IsNullOrWhiteSpace(ScanPresets.Description(p)));
            Assert.False(string.IsNullOrWhiteSpace(ScanPresets.Glyph(p)));
        }
    }
}

public class ScanProgressFormatTests
{
    private static ScanProgress P(double overall, bool known, bool phaseDet = true, long done = 10, long total = 40, int idx = 2, int count = 6) =>
        new(ScanStage.Hashing, 100, 1000, done, total, 0, 0, 0, 0, null, TimeSpan.Zero, "")
        {
            Overall = overall, OverallKnown = known, PhaseDeterminate = phaseDet, PhaseIndex = idx,
            Phases = Enumerable.Range(0, count).Select(i => new PhaseInfo("s" + i, PhaseState.Pending, true, 0, 0, 0)).ToList(),
        };

    [Fact]
    public void Overall_is_hidden_until_discovery_has_finished() => Assert.Null(ScanProgressFormat.OverallPercentText(P(0.2, known: false), false));

    [Fact]
    public void Overall_never_reads_100_until_the_scan_is_finished()
    {
        Assert.Equal(0.99.ToString("P0"), ScanProgressFormat.OverallPercentText(P(1.0, true), false));
        Assert.Equal("100%", ScanProgressFormat.OverallPercentText(P(0.99, true), true));
        Assert.Null(ScanProgressFormat.OverallPercentText(null, false));
    }

    [Fact]
    public void Remaining_is_only_reported_when_the_step_is_measurable()
    {
        Assert.Equal(30, ScanProgressFormat.Remaining(P(0.5, true, phaseDet: true, done: 10, total: 40)));
        Assert.Null(ScanProgressFormat.Remaining(P(0.5, true, phaseDet: false)));
        Assert.Null(ScanProgressFormat.Remaining(P(0.5, true, phaseDet: true, done: 0, total: 0)));
        Assert.Equal(0, ScanProgressFormat.Remaining(P(0.5, true, phaseDet: true, done: 50, total: 40)));
        Assert.Null(ScanProgressFormat.Remaining(null));
    }

    [Fact]
    public void Step_x_of_y_uses_one_based_index()
    {
        Assert.Equal((3, 6), ScanProgressFormat.StepOfCount(P(0.3, true, idx: 2, count: 6)));
        Assert.Null(ScanProgressFormat.StepOfCount(P(0.3, true, idx: -1, count: 6)));
        Assert.Null(ScanProgressFormat.StepOfCount(null));
    }

    [Fact]
    public void Each_step_state_has_its_own_icon()
    {
        var glyphs = Enum.GetValues<PhaseState>().Select(ScanProgressFormat.PhaseGlyph).ToList();
        Assert.Equal(glyphs.Count, glyphs.Distinct().Count());
    }
}
