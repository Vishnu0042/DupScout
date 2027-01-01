using DupScout.Core;
using DupScout.Core.Ai;
using DupScout.Core.Models;
using OpenCvSharp;

namespace DupScout.Tests.Ai;

/// <summary>
/// Regression cases of the 5.1.1 quality audit (docs/history/V5_1_1_QUALITY_REPORT.md), each on generated pictures: noise must not make a blurry picture look sharp nor flag a sharp one, plain subjects are not "blurry",
/// night / low-key / high-key / dark-mode pictures are not "too dark" or "over-exposed" for being deliberate, a sharp subject in front of a blurred background is not blurry, and the numbers do not depend on resolution,
/// colour or JPEG quality. The numbers (not just the verdicts) are asserted where they carry the claim.
/// </summary>
public class PhotoQualityAuditTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-qaudit-" + Guid.NewGuid().ToString("N")[..8]);
    public PhotoQualityAuditTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>A detailed scene at any size (same content at every size): textured background, many edged shapes and lines.</summary>
    static Mat Scene(int w, int h, int seed = 3)
    {
        var r = new Random(seed); double u = w / 1000.0;
        using var small = new Mat(Math.Max(4, h / 16), Math.Max(4, w / 16), MatType.CV_8UC3); for (int y = 0; y < small.Rows; y++) for (int x = 0; x < small.Cols; x++) small.Set(y, x, new Vec3b((byte)(60 + r.Next(120)), (byte)(60 + r.Next(120)), (byte)(60 + r.Next(120))));
        var m = new Mat(); Cv2.Resize(small, m, new Size(w, h), 0, 0, InterpolationFlags.Cubic);
        for (int i = 0; i < 90; i++)
        {
            var c = new Scalar(r.Next(256), r.Next(256), r.Next(256)); int x = r.Next(w), y = r.Next(h), sw = (int)((15 + r.Next(120)) * u), sh = (int)((15 + r.Next(90)) * u);
            if (r.Next(3) == 0) Cv2.Line(m, new Point(x, y), new Point(r.Next(w), r.Next(h)), c, Math.Max(1, (int)((1 + r.Next(3)) * u)), LineTypes.AntiAlias);
            else Cv2.Rectangle(m, new Rect(x, y, sw, sh), c, r.Next(2) == 0 ? -1 : Math.Max(1, (int)(2 * u)), LineTypes.AntiAlias);
        }
        return m;
    }
    static Mat Blur(Mat m, double s) { var o = new Mat(); Cv2.GaussianBlur(m, o, new Size(0, 0), s); return o; }
    static Mat Noise(Mat m, double sd, int seed)
    {
        var r = new Random(seed); using var f = new Mat(); m.ConvertTo(f, MatType.CV_32FC(m.Channels())); var buf = new float[m.Rows * m.Cols * m.Channels()];
        for (int i = 0; i < buf.Length; i += 2) { double u1 = 1 - r.NextDouble(), u2 = r.NextDouble(), rad = Math.Sqrt(-2 * Math.Log(u1)) * sd; buf[i] = (float)(rad * Math.Cos(2 * Math.PI * u2)); if (i + 1 < buf.Length) buf[i + 1] = (float)(rad * Math.Sin(2 * Math.PI * u2)); }
        using var n1 = Mat.FromPixelData(m.Rows, m.Cols * m.Channels(), MatType.CV_32FC1, buf); using var n = n1.Reshape(m.Channels()); Cv2.Add(f, n, f); var o = new Mat(); f.ConvertTo(o, m.Type()); return o;
    }
    PhotoQuality Q(Mat m, string name, int jpeg = 92)
    {
        var p = Path.Combine(_dir, name + ".jpg"); Cv2.ImWrite(p, m, new ImageEncodingParam(ImwriteFlags.JpegQuality, jpeg)); var q = PhotoQuality.Measure(p); Assert.NotNull(q); return q!;
    }

    // ---------- blur: resolution, JPEG, colour ----------
    [Theory]
    [InlineData(400)]
    [InlineData(1000)]
    [InlineData(3000)]
    public void The_same_scene_is_sharp_or_blurred_at_every_resolution(int width)
    {
        int h = width * 2 / 3; using var sharp = Scene(width, h); using var soft = Blur(sharp, 0.006 * width);      // blur relative to the picture size
        var qs = Q(sharp, "sharp" + width); var qb = Q(soft, "soft" + width);
        Assert.False(qs.Blurry, $"sharp {qs.Sharpness:0}"); Assert.True(qb.Blurry, $"blurred {qb.Sharpness:0}");
        Assert.True(qs.Sharpness > 8 * qb.Sharpness, $"{qs.Sharpness:0} vs {qb.Sharpness:0}");
    }

    [Theory]
    [InlineData(95)]
    [InlineData(75)]
    public void JPEG_quality_does_not_change_the_verdict(int quality)
    {
        using var sharp = Scene(1000, 667); using var soft = Blur(sharp, 5);
        var qs = Q(sharp, "js" + quality, quality); var qb = Q(soft, "jb" + quality, quality); Assert.False(qs.Blurry, $"sharp {qs.Sharpness:0}"); Assert.True(qb.Blurry, $"blurred {qb.Sharpness:0} (sharp {qs.Sharpness:0})");
    }

    [Fact]
    public void At_very_low_JPEG_quality_a_blurred_picture_is_still_ranked_far_below_a_sharp_one_though_blocking_can_keep_it_above_the_flag()
    {
        // known limit (report): 8 x 8 blocks add edges, so a picture saved at quality 40 or 15 may not be flagged; the numbers still separate them by an order of magnitude
        using var sharp = Scene(1000, 667); using var soft = Blur(sharp, 5);
        foreach (var quality in new[] { 40, 15 }) { var qs = Q(sharp, "ls" + quality, quality); var qb = Q(soft, "lb" + quality, quality); Assert.False(qs.Blurry); Assert.True(qs.Sharpness > 8 * qb.Sharpness, $"q{quality}: sharp {qs.Sharpness:0}, blurred {qb.Sharpness:0}"); }
    }

    [Fact]
    public void Black_and_white_gives_the_same_verdicts_as_colour()
    {
        using var sharp = Scene(900, 600); using var g = new Mat(); Cv2.CvtColor(sharp, g, ColorConversionCodes.BGR2GRAY); using var gb = Blur(g, 5);
        Assert.False(Q(g, "bwsharp").Blurry); Assert.True(Q(gb, "bwblur").Blurry);
    }

    // ---------- noise ----------
    [Theory]
    [InlineData(6)]
    [InlineData(12)]
    [InlineData(24)]
    public void Noise_does_not_make_a_blurred_picture_look_sharp_and_does_not_flag_a_sharp_one(double sd)
    {
        using var sharp = Scene(1000, 667); using var soft = Blur(sharp, 5);
        using var ns = Noise(sharp, sd, 1); using var nb = Noise(soft, sd, 2);
        var qs = Q(ns, "ns" + sd); var qb = Q(nb, "nb" + sd);
        Assert.False(qs.Blurry, $"sharp+noise {sd}: {qs.Sharpness:0}"); Assert.True(qb.Blurry, $"blurred+noise {sd}: {qb.Sharpness:0}");
    }

    // ---------- straight-line content and motion ----------
    [Fact]
    public void A_picture_that_is_crisp_in_one_direction_only_is_not_blurry_and_straight_line_motion_blur_lowers_the_number()
    {
        // a coarse horizontal grating and a coarse grid: crisp edges, but one direction carries no detail at all
        using var h = new Mat(667, 1000, MatType.CV_8UC3, new Scalar(110, 120, 100)); using var grid = new Mat(667, 1000, MatType.CV_8UC3, new Scalar(110, 120, 100));
        for (int y = 0; y < 667; y += 36) { Cv2.Rectangle(h, new Rect(0, y, 1000, 18), new Scalar(30, 40, 20), -1); Cv2.Rectangle(grid, new Rect(0, y, 1000, 18), new Scalar(30, 40, 20), -1); }
        for (int x = 0; x < 1000; x += 36) Cv2.Rectangle(grid, new Rect(x, 0, 18, 667), new Scalar(220, 230, 240), -1);
        using var hn = Noise(h, 3, 4); using var gn = Noise(grid, 3, 5);
        Assert.False(Q(hn, "grating").Blurry); Assert.False(Q(gn, "grid").Blurry);
        // a scene smeared along one direction (camera shake): the measure drops clearly, but the verdict stays cautious (known limit: half of the energy of a one-direction picture is kept so that gratings are not flagged)
        using var sc = Scene(1000, 667); using var k = new Mat(1, 41, MatType.CV_32F, Scalar.All(1.0 / 41)); using var shaken = new Mat(); Cv2.Filter2D(sc, shaken, -1, k, borderType: BorderTypes.Reflect);
        using var shakenN = Noise(shaken, 3, 6);
        var qk = Q(shakenN, "shake"); using var sc2 = Scene(1000, 667); var q0 = Q(sc2, "noshake"); Assert.True(qk.Sharpness < 0.7 * q0.Sharpness, $"41 px smear {qk.Sharpness:0}, unsmeared {q0.Sharpness:0}");
    }

    // ---------- shallow depth of field ----------
    [Fact]
    public void A_sharp_subject_in_front_of_a_melted_background_is_not_blurry()
    {
        using var sharp = Scene(1000, 667, 8); using var bg = Blur(sharp, 9); var o = bg.Clone();
        var roi = new Rect(330, 170, 340, 330); using (var src = new Mat(sharp, roi)) using (var dst = new Mat(o, roi)) src.CopyTo(dst);      // the subject: about 25 % of the picture
        using (o) { var q = Q(o, "dof"); Assert.False(q.Blurry, $"{q.Sharpness:0}"); Assert.True(Q(bg, "dofbg").Blurry); }
    }

    // ---------- nothing to judge: fog, sky, wall ----------
    [Fact]
    public void Fog_a_clear_sky_and_a_white_wall_have_no_detail_to_judge_and_are_never_called_blurry()
    {
        var r = new Random(1);
        using var fog = new Mat(667, 1000, MatType.CV_8UC3, Scalar.All(190)); using var fogN = Noise(fog, 1.2, 1);
        using var wall = new Mat(667, 1000, MatType.CV_8UC3, Scalar.All(232)); using var wallN = Noise(wall, 1.5, 2);
        using var sky = new Mat(667, 1000, MatType.CV_8UC3); for (int y = 0; y < 667; y++) sky.Row(y).SetTo(new Scalar(250 - y / 6, 200 - y / 10, 120 - y / 8));
        foreach (var (m, n) in new[] { (fogN, "fog"), (wallN, "wall"), (sky, "sky") })
        {
            var q = Q(m, n); Assert.True(q.Plain, $"{n}: detail {q.Detail:0.0}"); Assert.False(q.Blurry, n); Assert.Equal(float.MaxValue, q.SharpnessForSort);
        }
        // a hazy photograph still has structure to judge: it is not "plain"
        using var scene = Scene(1000, 667); using var haze = new Mat(); scene.ConvertTo(haze, scene.Type(), 0.25, 140);
        var qh = Q(haze, "haze"); Assert.False(qh.Plain); Assert.False(qh.Blurry, $"{qh.Sharpness:0}");
    }

    // ---------- exposure ----------
    [Fact]
    public void A_night_scene_with_lights_a_low_key_portrait_and_a_dark_mode_screenshot_are_not_too_dark()
    {
        var r = new Random(4);
        using var night = new Mat(667, 1000, MatType.CV_8UC3, Scalar.All(6)); for (int i = 0; i < 25; i++) { var c = new Scalar(150 + r.Next(100), 200 + r.Next(55), 255); Cv2.Circle(night, new Point(r.Next(1000), r.Next(667)), 3 + r.Next(9), c, -1, LineTypes.AntiAlias); }
        using var nightN = Noise(night, 3, 1); var qn = Q(nightN, "night");
        Assert.False(qn.Dark, $"night: brightest {qn.Highlight:0}, mean {qn.Brightness:0}"); Assert.False(qn.Blurry, $"night sharpness {qn.Sharpness:0}"); Assert.True(qn.Brightness < 45, "the picture really is dark on average");
        using var sc = Scene(1000, 667); using var dim = new Mat(); sc.ConvertTo(dim, sc.Type(), 0.04, 0); var lit = dim.Clone(); using (var src = new Mat(sc, new Rect(300, 150, 400, 380))) using (var dst = new Mat(lit, new Rect(300, 150, 400, 380))) src.CopyTo(dst);
        using (lit) Assert.False(Q(lit, "lowkey").Dark);
        using var ui = new Mat(800, 1280, MatType.CV_8UC3, Scalar.All(30)); for (int i = 0; i < 18; i++) Cv2.PutText(ui, "Settings and options " + i, new Point(40, 60 + i * 38), HersheyFonts.HersheySimplex, 0.9, Scalar.All(225), 2, LineTypes.AntiAlias);
        Assert.False(Q(ui, "darkmode").Dark);
    }

    [Fact]
    public void A_picture_with_nothing_bright_is_too_dark_whatever_its_contrast_and_a_black_frame_too()
    {
        using var sc = Scene(1000, 667); using var d1 = new Mat(); sc.ConvertTo(d1, sc.Type(), 0.30, 0); using var d2 = new Mat(); sc.ConvertTo(d2, sc.Type(), 0.18, 0);
        Assert.True(Q(d1, "d30").Dark); Assert.True(Q(d2, "d18").Dark); Assert.False(Q(d1, "d30b").Blurry, "darkness alone is not blur");
        using var black = new Mat(667, 1000, MatType.CV_8UC3, Scalar.All(3)); var qb = Q(black, "black"); Assert.True(qb.Dark); Assert.False(qb.Blurry);
        using var half = new Mat(); sc.ConvertTo(half, sc.Type(), 0.5, 0); Assert.False(Q(half, "d50").Dark, "a picture at half brightness still has bright parts");
    }

    [Fact]
    public void A_washed_out_picture_is_over_exposed_but_a_high_key_picture_with_real_shadows_is_not()
    {
        using var sc = Scene(1000, 667); using var washed = new Mat(); sc.ConvertTo(washed, sc.Type(), 1.0, 120);
        var qw = Q(washed, "washed"); Assert.True(qw.Overexposed, $"median {qw.Median:0}, shadow {qw.Shadow:0}");
        using var white = new Mat(667, 1000, MatType.CV_8UC3, Scalar.All(250)); using (var src = new Mat(sc, new Rect(350, 160, 300, 340))) using (var dst = new Mat(white, new Rect(350, 160, 300, 340))) src.CopyTo(dst);
        var qh = Q(white, "highkey"); Assert.True(qh.BrightShare > 0.6, "mostly white"); Assert.False(qh.Overexposed, $"shadow {qh.Shadow:0}");
        using var mid = new Mat(); sc.ConvertTo(mid, sc.Type(), 1.0, 40); Assert.False(Q(mid, "mid").Overexposed, "a bit bright is not over-exposed");
    }

    // ---------- storage and versions ----------
    [Fact]
    public void The_stored_form_keeps_every_number_and_results_of_5_1_0_are_not_read_so_they_count_as_not_measured()
    {
        var q = new PhotoQuality(55.5f, 101f, .12f, .23f, 44f, 9f, 233f, 120f, 321f, 7.5f);
        Assert.Equal(q, PhotoQuality.FromBlob(PhotoQuality.ToBlob(q)));
        var v1 = new byte[21]; v1[0] = 1; Assert.Null(PhotoQuality.FromBlob(v1));                    // the 5.1.0 layout: another measure, never mixed with the new one
        var v2 = PhotoQuality.ToBlob(q); v2[0] = 2; Assert.Null(PhotoQuality.FromBlob(v2));          // and the first 5.1.1 layout
        Assert.Equal(3, new QualityAnalyzer().Version);                                              // so the analysis step recomputes older results
        Assert.Equal(PhotoQuality.BlobBytes, PhotoQuality.ToBlob(q).Length);
    }

    // ---------- "marked fine" persists by content signature ----------
    [Fact]
    public void A_photo_marked_fine_stays_marked_across_restarts_follows_identical_copies_and_is_not_inherited_by_other_pictures()
    {
        string photos = Path.Combine(_dir, "photos"); Directory.CreateDirectory(photos);
        using (var a = Blur(Scene(640, 480, 1), 7)) Cv2.ImWrite(Path.Combine(photos, "a.jpg"), a);
        using (var b = Blur(Scene(640, 480, 2), 7)) Cv2.ImWrite(Path.Combine(photos, "b.jpg"), b);
        File.Copy(Path.Combine(photos, "a.jpg"), Path.Combine(photos, "a-copy.jpg"));
        string data = _dir + "-data"; var opts = new IndexOptions(false, false, false, false, Quality: true);
        try
        {
            using (var svc = new AppServices(data))
            {
                svc.Photos.IndexAsync(new[] { photos }, opts, svc.Settings.LastScan.Performance, null, CancellationToken.None).GetAwaiter().GetResult();
                var cat = svc.Photos.Catalog(new[] { photos }, classify: false);
                Assert.All(cat, p => { Assert.Contains("Blurry", p.Technical!); Assert.False(p.MarkedFine); Assert.NotNull(p.Quality); Assert.NotNull(p.Sig); });
                var a = cat.Single(p => p.Path.EndsWith("a.jpg", StringComparison.OrdinalIgnoreCase));
                Assert.Equal(1, svc.Photos.MarkQualityFine(new[] { a.Sig! }, true));
            }
            using (var svc = new AppServices(data))        // a new session: the mark is in the database
            {
                var cat = svc.Photos.Catalog(new[] { photos }, classify: false);
                Assert.True(cat.Single(p => p.Path.EndsWith("a.jpg", StringComparison.OrdinalIgnoreCase)).MarkedFine);
                Assert.True(cat.Single(p => p.Path.EndsWith("a-copy.jpg", StringComparison.OrdinalIgnoreCase)).MarkedFine);      // identical bytes: the same photograph
                Assert.False(cat.Single(p => p.Path.EndsWith("b.jpg", StringComparison.OrdinalIgnoreCase)).MarkedFine);           // another picture never inherits it
                Assert.All(cat, p => Assert.Contains("Blurry", p.Technical!));                                                     // the measurement itself is untouched
                svc.Photos.MarkQualityFine(cat.Where(p => p.MarkedFine).Select(p => p.Sig!), false);
                Assert.DoesNotContain(svc.Photos.Catalog(new[] { photos }, classify: false), p => p.MarkedFine);
            }
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }

    // ---------- review follow-up: heavy defocus, fine texture, unreadable pictures ----------
    [Theory]
    [InlineData(12)]
    [InlineData(20)]
    [InlineData(30)]
    public void A_heavily_defocused_picture_is_blurry_not_plain(double sigma)
    {
        using var sc = Scene(1000, 667, 5); using var soft = Blur(sc, sigma); var q = Q(soft, "heavy" + sigma);
        Assert.False(q.Plain, $"residual {q.Residual:0.0}, detail {q.Detail:0.0}"); Assert.True(q.Blurry, $"sharpness {q.Sharpness:0.0}");
        using var noisy = Noise(soft, 8, 3); Assert.True(Q(noisy, "heavyn" + sigma).Blurry);
        // a ramp and nothing else (clear sky) is still plain although its contrast is large: only the brightness ramp, no blobs
        using var ramp = new Mat(667, 1000, MatType.CV_8UC3); for (int y = 0; y < 667; y++) ramp.Row(y).SetTo(new Scalar(240 - y / 4, 190 - y / 6, 110 - y / 8));
        var qr = Q(ramp, "ramp"); Assert.True(qr.Plain, $"ramp: residual {qr.Residual:0.0}, detail {qr.Detail:0.0}, contrast {qr.Contrast:0}"); Assert.False(qr.Blurry);
    }

    static Mat Texture(int seed, double sigmaG, double sd, bool crisp)
    {
        var r = new Random(seed); var buf = new float[1000 * 667]; for (int i = 0; i < buf.Length; i++) buf[i] = (float)r.NextDouble();
        using var f = Mat.FromPixelData(667, 1000, MatType.CV_32FC1, buf); using var g = new Mat(); Cv2.GaussianBlur(f, g, new Size(0, 0), sigmaG); Cv2.MeanStdDev(g, out var m, out var s);
        using var z = new Mat(); g.ConvertTo(z, MatType.CV_32F, 1.0 / s.Val0, -m.Val0 / s.Val0); using var lum = new Mat();
        if (crisp) { for (int y = 0; y < z.Rows; y++) for (int x = 0; x < z.Cols; x++) z.Set(y, x, (float)Math.Tanh(4 * z.Get<float>(y, x))); }
        z.ConvertTo(lum, MatType.CV_8U, sd, 128); var o = new Mat(); Cv2.Merge(new[] { lum, lum, lum }, o); return o;
    }

    [Theory]
    [InlineData(1.5, false)]
    [InlineData(3.0, false)]
    [InlineData(5.0, false)]
    [InlineData(3.0, true)]
    [InlineData(5.0, true)]
    [InlineData(8.0, true)]
    public void Homogeneous_fine_texture_sand_gravel_grass_grain_is_not_called_blurry(double sigmaG, bool crisp)
    {
        for (int seed = 1; seed <= 3; seed++) { using var t = Texture(seed * 11, sigmaG, 30 + 6 * seed, crisp); var q = Q(t, $"tex{sigmaG}{crisp}{seed}"); Assert.False(q.Blurry, $"texture sigma {sigmaG} crisp {crisp} seed {seed}: sharpness {q.Sharpness:0.0}"); }
    }

    [Fact]
    public void Unreadable_pictures_get_an_empty_result_once_and_the_catalog_calls_them_unmeasurable()
    {
        string photos = Path.Combine(_dir, "photos2"); Directory.CreateDirectory(photos);
        using (var a = Blur(Scene(640, 480, 1), 7)) Cv2.ImWrite(Path.Combine(photos, "a.jpg"), a);
        File.WriteAllText(Path.Combine(photos, "broken.jpg"), "not a picture"); string data = _dir + "-data2"; var opts = new IndexOptions(false, false, false, false, Quality: true);
        try
        {
            using var svc = new AppServices(data);
            svc.Photos.IndexAsync(new[] { photos }, opts, svc.Settings.LastScan.Performance, null, CancellationToken.None).GetAwaiter().GetResult();
            var cat = svc.Photos.Catalog(new[] { photos }, classify: false);
            var broken = cat.Single(p => p.Path.EndsWith("broken.jpg", StringComparison.OrdinalIgnoreCase)); var ok = cat.Single(p => p.Path.EndsWith("a.jpg", StringComparison.OrdinalIgnoreCase));
            Assert.True(broken.Unmeasurable); Assert.Null(broken.Technical); Assert.False(ok.Unmeasurable); Assert.NotNull(ok.Technical);
            var again = svc.Photos.IndexAsync(new[] { photos }, opts, svc.Settings.LastScan.Performance, null, CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(0, again.NewlyAnalysed);                                                   // the marker settles it: measuring again changes nothing
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }
}
