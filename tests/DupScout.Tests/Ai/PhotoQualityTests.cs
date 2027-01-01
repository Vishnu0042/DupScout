using DupScout.Core;
using DupScout.Core.Ai;
using DupScout.Core.Models;
using OpenCvSharp;

namespace DupScout.Tests.Ai;

/// <summary>Technical quality flags (sharpness, brightness, exposure): measured numbers on generated pictures, stored in the feature cache, no model needed.</summary>
public class PhotoQualityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-quality-" + Guid.NewGuid().ToString("N")[..8]);
    public PhotoQualityTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>A detailed picture: random blobs and edges (sharp), 640 x 480.</summary>
    string Make(string name, Func<Mat, Mat>? change = null, int seed = 1)
    {
        var r = new Random(seed); using var m = new Mat(480, 640, MatType.CV_8UC3, new Scalar(120, 130, 110));
        for (int i = 0; i < 140; i++)
            Cv2.Rectangle(m, new Rect(r.Next(600), r.Next(440), 10 + r.Next(80), 10 + r.Next(60)), new Scalar(r.Next(256), r.Next(256), r.Next(256)), r.Next(2) == 0 ? -1 : 2);
        for (int i = 0; i < 60; i++) Cv2.Line(m, new Point(r.Next(640), r.Next(480)), new Point(r.Next(640), r.Next(480)), new Scalar(r.Next(256), r.Next(256), r.Next(256)), 1 + r.Next(2));
        using var outM = change == null ? m.Clone() : change(m);
        var p = Path.Combine(_dir, name + ".jpg"); Cv2.ImWrite(p, outM, new[] { new ImageEncodingParam(ImwriteFlags.JpegQuality, 92) }); return p;
    }

    [Fact]
    public void A_detailed_picture_is_sharp_and_a_blurred_copy_is_flagged_blurry()
    {
        var sharp = PhotoQuality.Measure(Make("sharp"))!; var blurred = PhotoQuality.Measure(Make("blur", m => { var o = new Mat(); Cv2.GaussianBlur(m, o, new Size(0, 0), 6); return o; }))!;
        Assert.False(sharp.Blurry); Assert.True(blurred.Blurry);
        Assert.True(sharp.Sharpness > 10 * blurred.Sharpness, $"sharp {sharp.Sharpness:0}, blurred {blurred.Sharpness:0}");
    }

    [Fact]
    public void A_dark_picture_is_dark_but_not_called_blurry_for_being_dark()
    {
        var dark = PhotoQuality.Measure(Make("dark", m => { var o = new Mat(); m.ConvertTo(o, MatType.CV_8UC3, 0.18, 0); return o; }))!;
        Assert.True(dark.Dark); Assert.False(dark.Blurry); Assert.False(dark.Overexposed);
    }

    [Fact]
    public void A_washed_out_picture_is_overexposed()
    {
        var bright = PhotoQuality.Measure(Make("bright", m => { var o = new Mat(); m.ConvertTo(o, MatType.CV_8UC3, 1.0, 140); return o; }))!;
        Assert.True(bright.Overexposed); Assert.False(bright.Dark);
    }

    [Fact]
    public void The_measure_does_not_depend_on_the_pixel_size_much_and_unreadable_files_give_null()
    {
        var big = PhotoQuality.Measure(Make("big", m => { var o = new Mat(); Cv2.Resize(m, o, new Size(1600, 1200)); return o; }))!; var small = PhotoQuality.Measure(Make("small", m => { var o = new Mat(); Cv2.Resize(m, o, new Size(400, 300)); return o; }))!;
        Assert.False(big.Blurry); Assert.False(small.Blurry);
        var junk = Path.Combine(_dir, "junk.jpg"); File.WriteAllText(junk, "not a picture"); Assert.Null(PhotoQuality.Measure(junk));
        Assert.Null(PhotoQuality.Measure(Path.Combine(_dir, "missing.jpg")));
    }

    [Fact]
    public void The_stored_form_round_trips_and_damaged_data_is_refused()
    {
        var q = new PhotoQuality(12.5f, 100f, .1f, .2f, 33f);
        Assert.Equal(q, PhotoQuality.FromBlob(PhotoQuality.ToBlob(q)));
        Assert.Null(PhotoQuality.FromBlob(new byte[] { 1, 2, 3 })); Assert.Null(PhotoQuality.FromBlob(Array.Empty<byte>()));
    }

    [Fact]
    public void Indexing_with_quality_measures_every_readable_picture_once_and_needs_no_model()
    {
        Make("a", null, 1); Make("b", m => { var o = new Mat(); Cv2.GaussianBlur(m, o, new Size(0, 0), 7); return o; }, 2); File.WriteAllText(Path.Combine(_dir, "broken.jpg"), "nope");
        var data = Path.Combine(_dir + "-data"); using var svc = new AppServices(data);
        try
        {
            var sum = svc.Photos.IndexAsync(new[] { _dir }, new IndexOptions(false, false, false, false, Quality: true), svc.Settings.LastScan.Performance, null, CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(3, sum.Photos);                                                                // the broken file is listed but gets no measurement (below), never a guessed one
            var q = svc.Photos.QualityOf(new[] { _dir });
            Assert.Equal(2, q.Count);
            Assert.Single(q.Values, v => v.Blurry);
            var again = svc.Photos.IndexAsync(new[] { _dir }, new IndexOptions(false, false, false, false, Quality: true), svc.Settings.LastScan.Performance, null, CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(0, again.NewlyAnalysed);                                                       // nothing is measured twice
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }
}
