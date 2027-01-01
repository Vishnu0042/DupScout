using DupScout.Core.Compare;
using OpenCvSharp;
using Xunit.Abstractions;

namespace DupScout.Tests.Compare;

public sealed class ImageComparerTests : IDisposable
{
    readonly ITestOutputHelper _out;
    readonly string _dir = SynthPhoto.TempDir();
    readonly Mat _base = SynthPhoto.Scene(11);

    public ImageComparerTests(ITestOutputHelper o) { _out = o; }
    public void Dispose() { _base.Dispose(); try { Directory.Delete(_dir, true); } catch { } }

    string P(string name) => Path.Combine(_dir, name);

    ImageComparison Run(Mat a, Mat b, string ea = ".png", string eb = ".png", CompareOptions? o = null)
    {
        var pa = SynthPhoto.Save(a, P(Guid.NewGuid().ToString("N")[..6] + "_a" + ea)); var pb = SynthPhoto.Save(b, P(Guid.NewGuid().ToString("N")[..6] + "_b" + eb));
        var r = ImageComparer.Compare(pa, pb, o);
        Assert.True(r.Ok, r.Error);
        _out.WriteLine($"{r.Transform.Kind}: {r.Transform.Description} | SSIM {r.Ssim:0.000} strength {r.Strength} | {r.ElapsedMs} ms {string.Join(", ", r.StageMs.Select(k => k.Key + "=" + k.Value))}");
        foreach (var e in r.Evidence) _out.WriteLine("   " + e);
        return r;
    }

    [Fact]
    public void Byte_identical_copy_is_reported_as_such_with_ssim_one_and_no_regions()
    {
        var pa = SynthPhoto.Save(_base, P("a.png")); var pb = P("b.png"); File.Copy(pa, pb);
        var r = ImageComparer.Compare(pa, pb);
        Assert.Equal(MatchStrength.ByteIdentical, r.Strength);
        Assert.True(r.ByteIdentical);
        Assert.True(r.Ssim > 0.999, r.Ssim.ToString());
        Assert.Empty(r.Diff!.Regions);
        Assert.Equal(TransformKind.Identity, r.Transform.Kind);
        Assert.Contains(r.Evidence, e => e.Code == "sha256" && e.Kind == EvidenceKind.Measured && e.Text.Contains("SHA-256 identical"));
    }

    [Fact]
    public void Same_picture_png_vs_jpeg_is_strong_with_high_ssim_and_no_regions()
    {
        var r = Run(_base, _base, ".png", ".jpg");
        Assert.False(r.ByteIdentical);
        Assert.Equal(MatchStrength.Strong, r.Strength);
        Assert.True(r.Ssim > 0.9, r.Ssim.ToString());
        Assert.True(r.Diff!.ChangedFraction < 0.02);
        Assert.DoesNotContain(r.Diff.Regions, x => x.LikelyWatermark);
    }

    [Theory]
    [InlineData(0.62)]
    [InlineData(0.30)]
    public void Resize_is_detected_and_measured(double k)
    {
        using var small = SynthPhoto.Resize(_base, k);
        var r = Run(_base, small, ".png", ".jpg");
        Assert.Equal(TransformKind.Resize, r.Transform.Kind);
        Assert.Equal(EvidenceKind.Measured, r.Transform.Basis);
        Assert.InRange(r.Transform.Scale, k - 0.02, k + 0.02);
        Assert.Equal('A', r.Reference);
        Assert.True(r.Ssim > 0.8, "ssim " + r.Ssim);
        Assert.Equal(MatchStrength.Strong, r.Strength);
        Assert.Contains("resize", r.Transform.Description);
    }

    [Fact]
    public void Swapping_the_arguments_keeps_the_larger_image_as_reference()
    {
        using var small = SynthPhoto.Resize(_base, 0.5);
        var r = Run(small, _base);
        Assert.Equal('B', r.Reference);
        Assert.Equal(TransformKind.Resize, r.Transform.Kind);
        Assert.InRange(r.Transform.Scale, 0.48, 0.52);
    }

    [Theory]
    [InlineData(0.20, 0.15, 0.55, 0.60)]
    [InlineData(0.05, 0.30, 0.70, 0.55)]
    public void Crop_rect_is_found_within_three_percent(double fx, double fy, double fw, double fh)
    {
        using var crop = SynthPhoto.Crop(_base, fx, fy, fw, fh);
        var r = Run(_base, crop, ".png", ".jpg");
        Assert.Equal(TransformKind.Crop, r.Transform.Kind);
        Assert.Equal(EvidenceKind.Measured, r.Transform.Basis);
        var n = r.Normalize(r.Transform.CropRect!.Value);
        Assert.InRange(n.X, fx - 0.03, fx + 0.03); Assert.InRange(n.Y, fy - 0.03, fy + 0.03);
        Assert.InRange(n.Width, fw - 0.03, fw + 0.03); Assert.InRange(n.Height, fh - 0.03, fh + 0.03);
        Assert.Contains("crop", r.Transform.Description);
        Assert.True(r.Ssim > 0.8, "ssim " + r.Ssim);
    }

    [Theory]
    [InlineData(8.0)]
    [InlineData(-5.0)]
    [InlineData(30.0)]
    public void Rotation_angle_is_found_within_one_and_a_half_degrees(double deg)
    {
        using var rot = SynthPhoto.Rotate(_base, deg);
        var r = Run(_base, rot, ".png", ".jpg");
        Assert.Equal(TransformKind.Rotation, r.Transform.Kind);
        Assert.InRange(r.Transform.AngleDegrees, deg - 1.5, deg + 1.5);                 // clockwise positive
        Assert.Equal(EvidenceKind.Measured, r.Transform.Basis);
        Assert.True(r.OverlapFraction > 0.5);
    }

    [Fact]
    public void Mirror_is_detected()
    {
        using var m = SynthPhoto.Mirror(_base);
        var r = Run(_base, m);
        Assert.True(r.Transform.Mirrored);
        Assert.Equal(TransformKind.Mirror, r.Transform.Kind);
        Assert.True(r.Ssim > 0.9, "ssim " + r.Ssim);
        Assert.Equal(MatchStrength.Strong, r.Strength);
        Assert.Contains(r.Matches, mp => mp.Inlier);
    }

    [Fact]
    public void Watermark_region_is_highlighted_but_only_labelled_as_an_estimate()
    {
        using var wm = SynthPhoto.Watermark(_base);
        var r = Run(_base, wm, ".png", ".jpg");
        var region = Assert.Single(r.Diff!.Regions, x => x.LikelyWatermark);
        Assert.Equal("bottom-right corner", region.Location);
        var n = r.Normalize(region.Rect);
        Assert.InRange(n.X, 0.66, 0.80); Assert.InRange(n.Y, 0.82, 0.92);
        var line = Assert.Single(r.Evidence, e => e.Code == "watermark");
        Assert.Equal(EvidenceKind.Estimated, line.Kind);
        Assert.StartsWith("Estimate", line.Text);
        Assert.DoesNotContain(r.Evidence.Where(e => e.Kind == EvidenceKind.Measured), e => e.Text.Contains("watermark", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(MatchStrength.Strong, r.Strength);                                  // a logo costs blocks, not the match
    }

    [Fact]
    public void Different_photos_are_flagged_as_weak_evidence()
    {
        using var other = SynthPhoto.Scene(99);
        var r = Run(_base, other, ".png", ".jpg");
        Assert.Equal(MatchStrength.Weak, r.Strength);
        var weak = Assert.Single(r.Evidence, e => e.Code == "weak");
        Assert.Equal(EvidenceKind.Estimated, weak.Kind);
        Assert.Contains("may be different photos", weak.Text);
        
        Assert.True(r.Ssim < 0.8, "ssim " + r.Ssim);
        Assert.Equal(TransformKind.Unaligned, r.Transform.Kind);
        Assert.DoesNotContain(r.Evidence, e => e.Code == "photometry");
    }

    [Fact]
    public void Brightness_edit_is_reported_and_does_not_light_up_the_difference_map()
    {
        using var lit = SynthPhoto.Brightness(_base, 0.8, 20);
        var r = Run(_base, lit, ".png", ".jpg");
        Assert.True(r.PhotometricCorrected);
        Assert.InRange(r.PhotometricGain, 1.1, 1.4);          // gain maps the other image onto the reference (1 / 0.8)
        Assert.Contains(r.Evidence, e => e.Code == "photometry" && e.Kind == EvidenceKind.Measured);
        Assert.True(r.Diff!.ChangedFraction < 0.03, "changed " + r.Diff.ChangedFraction);
        Assert.Equal(MatchStrength.Strong, r.Strength);
    }

    [Fact]
    public void Rethresholding_changes_mask_and_regions_without_recomputing_and_is_fast()
    {
        using var wm = SynthPhoto.Watermark(_base);
        var r = Run(_base, wm, ".png", ".jpg");
        var loose = r.Analyze(8); var tight = r.Analyze(120);
        Assert.True(loose.ChangedFraction >= tight.ChangedFraction);
        Assert.Equal(r.FrameWidth * r.FrameHeight, loose.Mask.Length);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 5; i++) r.Analyze(40 + i);
        _out.WriteLine($"Analyze: {sw.ElapsedMilliseconds / 5.0:0.0} ms each at {r.FrameWidth}x{r.FrameHeight}");
        Assert.True(sw.ElapsedMilliseconds / 5.0 < 400);
        // regions come back sorted by area, largest first
        var areas = r.Analyze(20).Regions.Select(x => x.AreaFraction).ToList();
        Assert.Equal(areas.OrderByDescending(a => a), areas);
    }

    [Fact]
    public void Heatmap_overlay_and_ssim_renders_have_frame_size_and_transparency_outside_the_overlap()
    {
        using var crop = SynthPhoto.Crop(_base, 0.2, 0.2, 0.5, 0.5);
        var r = Run(_base, crop);
        var heat = r.RenderHeatmap();
        Assert.Equal(r.FrameWidth * r.FrameHeight * 4, heat.Length);
        Assert.Equal(0, heat[3]);                                                       // top-left corner is outside the crop: transparent
        Assert.Equal(r.FrameWidth * r.FrameHeight * 4, r.OtherAlignedBgra.Length);
        Assert.Equal(0, r.OtherAlignedBgra[3]);
        Assert.Equal(r.ReferenceBgra.Length, r.BlendOverlay(0.5).Length);
        Assert.Equal(r.FrameWidth * r.FrameHeight * 4, r.RenderSsimMap().Length);
        Assert.True(r.OverlapFraction is > 0.2 and < 0.3, r.OverlapFraction.ToString());
        Assert.True(float.IsNaN(r.SsimMap[0]));
    }

    [Fact]
    public void Match_list_is_capped_and_in_native_coordinates()
    {
        using var small = SynthPhoto.Resize(_base, 0.5);
        var r = Run(_base, small, ".png", ".png", new CompareOptions { MaxMatchesShown = 50 });
        Assert.InRange(r.Matches.Count, 10, 50);
        Assert.Contains(r.Matches, m => m.Inlier);
        foreach (var m in r.Matches.Where(m => m.Inlier))
        {   // an inlier of a 50% resize: B coordinates are about half of A's
            Assert.InRange(m.Ax, -1, r.WidthA); Assert.InRange(m.Bx, -1, r.WidthB);
            Assert.InRange(m.Bx * 2 - m.Ax, -12, 12); Assert.InRange(m.By * 2 - m.Ay, -12, 12);
        }
    }

    [Fact]
    public void Featureless_pair_falls_back_to_an_estimated_stretch()
    {
        using var a = new Mat(600, 900, MatType.CV_8UC3, new Scalar(120, 130, 140));
        using var b = new Mat(300, 450, MatType.CV_8UC3, new Scalar(120, 130, 140));
        var r = Run(a, b);
        Assert.Equal(EvidenceKind.Estimated, r.Transform.Basis);
        Assert.Equal(TransformKind.Unaligned, r.Transform.Kind);
        Assert.Contains("only stretched", r.Transform.Description);
        Assert.NotEqual(MatchStrength.Strong, r.Strength);                              // nothing to verify against: never "strong"
    }

    [Fact]
    public void Unreadable_file_returns_an_error_instead_of_throwing()
    {
        var pa = SynthPhoto.Save(_base, P("ok.png")); var bad = P("bad.jpg"); File.WriteAllText(bad, "not an image");
        var r = ImageComparer.Compare(pa, bad);
        Assert.False(r.Ok); Assert.NotNull(r.Error);
    }

    [Fact]
    public void Cancellation_is_honoured()
    {
        var pa = SynthPhoto.Save(_base, P("c1.png")); var pb = SynthPhoto.Save(SynthPhoto.Scene(5), P("c2.png"));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ImageComparer.Compare(pa, pb, null, cts.Token));
    }

    [Fact]
    public void Compare_is_deterministic_and_thread_safe()
    {
        using var rot = SynthPhoto.Rotate(_base, 12);
        var pa = SynthPhoto.Save(_base, P("d1.png")); var pb = SynthPhoto.Save(rot, P("d2.jpg"));
        var o = new CompareOptions { RunScanVerifier = false };
        var results = Enumerable.Range(0, 4).AsParallel().WithDegreeOfParallelism(4).Select(_ => ImageComparer.Compare(pa, pb, o)).ToList();
        var first = results[0];
        foreach (var r in results)
        {
            Assert.Equal(first.Transform.Kind, r.Transform.Kind);
            Assert.Equal(first.Transform.AngleDegrees, r.Transform.AngleDegrees, 6);
            Assert.Equal(first.Ssim, r.Ssim, 9);
            Assert.Equal(first.TotalMatches, r.TotalMatches);
        }
    }

    [Fact]
    public void Quarter_turn_is_detected_as_a_90_degree_rotation()
    {
        using var rot = new Mat(); Cv2.Rotate(_base, rot, RotateFlags.Rotate90Clockwise);
        var r = Run(_base, rot);
        Assert.Equal(TransformKind.Rotation, r.Transform.Kind);
        Assert.InRange(Math.Abs(r.Transform.AngleDegrees), 88.5, 91.5);
        Assert.Equal(MatchStrength.Strong, r.Strength);
    }

    [Fact]
    public void A_cropped_and_downscaled_copy_reports_both_the_crop_and_the_scale()
    {
        using var crop = SynthPhoto.Crop(_base, 0.1, 0.1, 0.6, 0.6); using var small = SynthPhoto.Resize(crop, 0.5);
        var r = Run(_base, small, ".png", ".jpg");
        Assert.Equal(TransformKind.Crop, r.Transform.Kind);
        Assert.InRange(r.Transform.Scale, 0.47, 0.53);
        var n = r.Normalize(r.Transform.CropRect!.Value);
        Assert.InRange(n.X, 0.07, 0.13); Assert.InRange(n.Width, 0.57, 0.63);
        Assert.Contains("at 50% scale", r.Transform.Description);
    }

    [Fact]
    public void Mild_perspective_is_aligned_and_flagged_as_perspective_or_measured_geometry()
    {
        using var m = new Mat();
        int w = _base.Width, h = _base.Height;
        var src = new[] { new Point2f(0, 0), new Point2f(w, 0), new Point2f(w, h), new Point2f(0, h) };
        var dst = new[] { new Point2f(w * 0.03f, h * 0.02f), new Point2f(w * 0.97f, 0), new Point2f(w, h), new Point2f(0, h * 0.97f) };
        using var H = Cv2.GetPerspectiveTransform(src, dst);
        Cv2.WarpPerspective(_base, m, H, _base.Size(), InterpolationFlags.Cubic, BorderTypes.Constant, Scalar.All(0));
        var r = Run(_base, m);
        Assert.Equal(EvidenceKind.Measured, r.Transform.Basis);
        Assert.True(r.Transform.Kind is TransformKind.Perspective or TransformKind.Rotation or TransformKind.Crop, r.Transform.Kind.ToString());
        Assert.True(r.Strength >= MatchStrength.Moderate, r.Strength.ToString());
    }

    [Fact]
    public void Fifty_megapixel_pair_stays_within_a_bounded_memory_budget()
    {
        using var huge = SynthPhoto.Scene(51, 8000, 6000);                               // 48 MP
        using var half = SynthPhoto.Resize(huge, 0.5);
        var pa = SynthPhoto.Save(huge, P("huge.jpg"), 85); var pb = SynthPhoto.Save(half, P("huge_half.jpg"), 85);
        GC.Collect(); GC.WaitForPendingFinalizers();
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        long baseline = proc.WorkingSet64, peak = baseline; bool stop = false;
        var sampler = new Thread(() => { while (!stop) { var p = System.Diagnostics.Process.GetCurrentProcess(); peak = Math.Max(peak, p.WorkingSet64); Thread.Sleep(10); } });
        sampler.Start();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = ImageComparer.Compare(pa, pb);
        sw.Stop(); stop = true; sampler.Join();
        _out.WriteLine($"48MP vs 12MP: {sw.ElapsedMilliseconds} ms, working set +{(peak - baseline) / 1048576} MB; stages {string.Join(", ", r.StageMs.Select(k => k.Key + "=" + k.Value))}");
        Assert.True(r.Ok, r.Error);
        Assert.Equal(TransformKind.Resize, r.Transform.Kind);
        Assert.Equal(8000, r.WidthA); Assert.Equal(6000, r.HeightA);                     // real dimensions reported although maps are computed at <= 2048
        Assert.True(Math.Max(r.FrameWidth, r.FrameHeight) <= 2048);
        Assert.True(peak - baseline < 1200L * 1048576, $"working set grew by {(peak - baseline) / 1048576} MB");
    }

    [Fact]
    public void Twelve_megapixel_pair_timing()
    {
        using var big = SynthPhoto.Scene(21, 4000, 3000);
        using var small = SynthPhoto.Resize(big, 0.5);
        var pa = SynthPhoto.Save(big, P("big.jpg"), 90); var pb = SynthPhoto.Save(small, P("half.jpg"), 85);
        ImageComparer.Compare(pa, pb);   // warm-up (JIT, codecs)
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = ImageComparer.Compare(pa, pb);
        sw.Stop();
        _out.WriteLine($"12MP vs 6MP: {sw.ElapsedMilliseconds} ms; stages {string.Join(", ", r.StageMs.Select(k => k.Key + "=" + k.Value))}; frame {r.FrameWidth}x{r.FrameHeight}");
        Assert.Equal(TransformKind.Resize, r.Transform.Kind);
        Assert.Equal(MatchStrength.Strong, r.Strength);
        Assert.True(sw.ElapsedMilliseconds < 6000);
    }
}
