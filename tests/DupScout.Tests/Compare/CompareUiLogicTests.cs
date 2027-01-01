using DupScout.App.Compare;
using DupScout.Core.Compare;
using DupScout.Core.Models;
using OpenCvSharp;

namespace DupScout.Tests.Compare;

public class CompareModeTests
{
    static ImageComparison Fake(double overlap = 0.9, int matches = 0, TransformKind kind = TransformKind.Resize, string? error = null) => new()
    {
        Error = error, FrameWidth = error == null ? 100 : 0, FrameHeight = 100, OverlapFraction = overlap,
        Matches = Enumerable.Range(0, matches).Select(i => new MatchPair(i, i, i, i, true, 1f)).ToList(),
        Transform = new DetectedTransform(kind, 0, 1, null, Array.Empty<PointD>(), false, null, EvidenceKind.Measured, "x", 30, false)
    };

    [Fact]
    public void Side_by_side_always_works_even_before_the_analysis_finishes()
    {
        Assert.True(CompareModes.IsAvailable(ImageMode.SideBySide, null));
        Assert.False(CompareModes.IsAvailable(ImageMode.Heatmap, null));
        Assert.Equal("The pictures are still being analysed.", CompareModes.UnavailableReason(ImageMode.Heatmap, null));
    }

    [Fact]
    public void Matches_and_alignment_need_something_to_draw()
    {
        Assert.False(CompareModes.IsAvailable(ImageMode.Matches, Fake(matches: 0)));
        Assert.True(CompareModes.IsAvailable(ImageMode.Matches, Fake(matches: 5)));
        Assert.False(CompareModes.IsAvailable(ImageMode.Alignment, Fake(kind: TransformKind.Unaligned)));
        Assert.True(CompareModes.IsAvailable(ImageMode.Alignment, Fake()));
        Assert.Contains("rather than guessing", CompareModes.UnavailableReason(ImageMode.Alignment, Fake(kind: TransformKind.Unaligned))!);
    }

    [Fact]
    public void Failed_or_non_overlapping_comparisons_disable_the_pixel_views()
    {
        foreach (var m in Enum.GetValues<ImageMode>().Where(m => m != ImageMode.SideBySide))
        {
            Assert.False(CompareModes.IsAvailable(m, Fake(error: "bad file")));
            if (m != ImageMode.Matches && m != ImageMode.Alignment) Assert.False(CompareModes.IsAvailable(m, Fake(overlap: 0)));
        }
        Assert.Equal("bad file", CompareModes.UnavailableReason(ImageMode.Overlay, Fake(error: "bad file")));
    }

    [Fact]
    public void Every_mode_has_a_label_and_a_hint() =>
        Assert.All(Enum.GetValues<ImageMode>(), m => { Assert.False(string.IsNullOrWhiteSpace(CompareModes.Label(m))); Assert.False(string.IsNullOrWhiteSpace(CompareModes.Hint(m))); });

    [Fact]
    public void Zoom_slider_is_logarithmic_and_round_trips()
    {
        Assert.Equal(1, CompareModes.SliderToZoom(0), 6); Assert.Equal(4, CompareModes.SliderToZoom(2), 6);
        foreach (var z in new[] { 0.25, 1, 3.7, 40 }) Assert.Equal(z, CompareModes.SliderToZoom(CompareModes.ZoomToSlider(z)), 6);
    }

    [Fact]
    public void Focusing_a_region_centres_it_and_zooms_in_but_never_out()
    {
        var (z, cx, cy) = CompareModes.FocusOn(0.1, 0.2, 0.1, 0.1, 1.5, 1.5);
        Assert.Equal(0.15, cx, 6); Assert.Equal(0.25, cy, 6); Assert.True(z > 4);
        var (z2, _, _) = CompareModes.FocusOn(0, 0, 1, 1, 1.5, 1.5);
        Assert.Equal(1, z2, 6);
        Assert.True(CompareModes.FocusOn(0.5, 0.5, 0.0001, 0.0001, 1, 1).Zoom <= CompareModes.MaxZoom);
    }
}

public class PairPlanTests
{
    [Fact]
    public void Pairs_start_with_the_requested_pair_then_cover_every_other_pair_once()
    {
        var pairs = DupScout.App.Results.Logic.PairPlan.Build(4, 2, 3);
        Assert.Equal(6, pairs.Count);
        Assert.Equal((2, 3), pairs[0]);
        var keys = pairs.Select(p => (Math.Min(p.A, p.B), Math.Max(p.A, p.B))).ToList();
        Assert.Equal(6, keys.Distinct().Count());
    }

    [Fact]
    public void Reversed_request_is_not_repeated() =>
        Assert.Single(DupScout.App.Results.Logic.PairPlan.Build(2, 1, 0));
}

public sealed class FindingsTests : IDisposable
{
    readonly string _dir = SynthPhoto.TempDir();
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void A_resized_copy_is_described_as_measured_and_strong_while_unrelated_photos_are_weak_and_say_so()
    {
        using var scene = SynthPhoto.Scene(21);
        var pa = SynthPhoto.Save(scene, Path.Combine(_dir, "a.png"));
        using var small = SynthPhoto.Resize(scene, 0.62);
        var pb = SynthPhoto.Save(small, Path.Combine(_dir, "b.png"));
        var f = Findings.Describe(ImageComparer.Compare(pa, pb));
        Assert.True(f.TransformMeasured); Assert.Equal("Measured", f.TransformTag);
        Assert.False(f.IsWeak); Assert.NotEmpty(f.Evidence); Assert.Contains(f.Evidence, e => e.Tag == "Measured");
        Assert.Contains("%", f.TransformText);

        using var other = SynthPhoto.Scene(999);
        var pc = SynthPhoto.Save(other, Path.Combine(_dir, "c.png"));
        var weak = Findings.Describe(ImageComparer.Compare(pa, pc));
        Assert.True(weak.IsWeak); Assert.Equal("Weak evidence", weak.StrengthWord);
        Assert.Contains("only weakly related", weak.WeakExplanation!);
        Assert.All(weak.Evidence, e => Assert.Contains(e.Tag, new[] { "Measured", "Estimate" }));
    }

    [Fact]
    public void Frame_bitmaps_have_the_comparison_frame_size_and_the_threshold_changes_the_mask()
    {
        using var scene = SynthPhoto.Scene(5);
        var pa = SynthPhoto.Save(scene, Path.Combine(_dir, "a.png"));
        using var wm = SynthPhoto.Watermark(scene);
        var pb = SynthPhoto.Save(wm, Path.Combine(_dir, "b.png"));
        var c = ImageComparer.Compare(pa, pb);
        Assert.True(c.Ok);
        Assert.Equal(c.FrameWidth * c.FrameHeight * 4, c.ReferenceBgra.Length);
        Assert.Equal(c.FrameWidth * c.FrameHeight * 4, c.RenderHeatmap().Length);
        Assert.Equal(c.FrameWidth * c.FrameHeight * 4, c.RenderMask(c.Analyze(10)).Length);
        Assert.True(c.Analyze(5).ChangedFraction >= c.Analyze(100).ChangedFraction);
    }
}
