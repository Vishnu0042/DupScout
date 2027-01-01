using System.Windows.Media.Imaging;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Compare;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Images;

/// <summary>
/// Pictures that look alike but were taken at different moments (burst frames, a subject that moved) are different photographs: the duplicate engine must not call them copies, however well they line up.
/// A resize, re-compression or edit of one photograph keeps its capture time and stays a confirmed copy. Without capture times nothing is decided from time.
/// </summary>
public class CaptureTimeTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private readonly string _tmp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dupscout-ct-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly bool _init = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dupscout-ct-init")).Exists;
    public void Dispose() { try { Directory.Delete(_tmp, true); } catch { } }

    /// <summary>Saves a JPEG with EXIF DateTimeOriginal (and SubSecTimeOriginal when given).</summary>
    static void Save(BitmapSource img, string path, DateTime? taken, string? subsec = null, int quality = 92)
    {
        ImageFactory.Sta(() =>
        {
            BitmapMetadata? md = null;
            if (taken != null) { md = new BitmapMetadata("jpg"); md.SetQuery("/app1/ifd/exif/{ushort=36867}", taken.Value.ToString("yyyy:MM:dd HH:mm:ss")); if (subsec != null) md.SetQuery("/app1/ifd/exif/{ushort=37521}", subsec); }
            var enc = new JpegBitmapEncoder { QualityLevel = quality }; enc.Frames.Add(BitmapFrame.Create(img, null, md, null));
            using var fs = File.Create(path); enc.Save(fs); return 0;
        });
    }

    static readonly DateTime T0 = new(2026, 6, 1, 10, 0, 0);

    [Fact]
    public void Capture_times_are_read_with_sub_second_precision_and_compared_conservatively()
    {
        var img = ImageFactory.Render(1, 200, 150);
        Save(img, Path.Combine(_tmp, "a.jpg"), T0, "120"); Save(img, Path.Combine(_tmp, "b.jpg"), T0, "300"); Save(img, Path.Combine(_tmp, "c.jpg"), T0.AddSeconds(5), "120");
        Save(img, Path.Combine(_tmp, "d.jpg"), T0); Save(img, Path.Combine(_tmp, "e.jpg"), null); Save(img, Path.Combine(_tmp, "f.jpg"), T0, "125");
        string P(string n) => Path.Combine(_tmp, n + ".jpg");
        var t = CaptureTime.Read(P("a"))!.Value; Assert.True(t.Sub); Assert.Equal(T0.AddMilliseconds(120), t.Time);
        Assert.True(CaptureTime.DifferentMoments(P("a"), P("b"), out var why)); Assert.Contains("different photographs", why);   // 180 ms apart, both with sub-seconds
        Assert.True(CaptureTime.DifferentMoments(P("a"), P("c"), out _));                                                      // 5 s apart
        Assert.False(CaptureTime.DifferentMoments(P("a"), P("d"), out _));                                                     // one has no sub-second: same whole second, not decided
        Assert.False(CaptureTime.DifferentMoments(P("a"), P("e"), out _));                                                     // no capture time: nothing decided
        Assert.False(CaptureTime.DifferentMoments(P("a"), P("f"), out _));                                                     // 5 ms apart: the same instant as far as EXIF can tell
        Assert.False(CaptureTime.DifferentMoments(P("a"), P("a"), out _));
        Assert.Null(CaptureTime.Read(Path.Combine(_tmp, "missing.jpg")));
        var junk = Path.Combine(_tmp, "junk.jpg"); File.WriteAllText(junk, "not a jpeg"); Assert.Null(CaptureTime.Read(junk));
    }

    [Theory]
    [InlineData("00001IMG_00001_BURST20190101123456", "00002IMG_00002_BURST20190101123456", true)]
    [InlineData("IMG_20240101_BURST001", "IMG_20240101_BURST002", true)]
    [InlineData("IMG_20240101_BURST001", "IMG_20240101_BURST001 - Copy", false)]       // a copy, not another frame
    [InlineData("IMG_BURST001", "IMG_BURST001_resized", false)]
    [InlineData("IMG_0001", "IMG_0002", false)]                                         // no "burst" in the names: nothing is decided from names
    [InlineData("IMG_BURST001", "IMG_BURST001", false)]
    public void Burst_frames_are_recognised_from_phone_file_names_only_when_the_names_differ_in_numbers_alone(string a, string b, bool expected)
        => Assert.Equal(expected, CaptureTime.DifferentBurstFrames(a + ".jpg", b + ".jpg", out _));

    static ScanEngine Engine(TestEnv e) => new(e.Store, NullLog.Instance, new ToolLocator(), new IContentAnalyzer[] { new ImageAnalyzer() });
    static List<DuplicateGroup> Scan(TestEnv e)
    {
        var s = Engine(e).RunAsync(e.Options()).GetAwaiter().GetResult();
        return e.Store.QueryGroups(new GroupQuery { ScanId = s.ScanId, Take = 1000 }).Select(g => e.Store.LoadGroup(g.Id)!).ToList();
    }
    static bool Confirmed(DuplicateGroup g) => g.Kind == GroupKind.Exact || g.Members.All(m => m.Relation != "Similar");

    [Fact]
    public void A_recompressed_copy_with_the_same_capture_time_stays_confirmed_but_a_frame_taken_a_moment_later_does_not()
    {
        using var e = new TestEnv();
        var img = ImageFactory.Render(77, 480, 360);
        Save(img, Path.Combine(e.Files, "orig.jpg"), T0, "100");
        Save(img, Path.Combine(e.Files, "same_moment_q40.jpg"), T0, "100", quality: 40);          // a re-compressed copy of the same photograph
        var shifted = ImageFactory.Crop(img, 0.0, 0.0, 0.995, 0.995);                              // practically the same picture, one instant later
        Save(shifted, Path.Combine(e.Files, "next_frame.jpg"), T0, "300");
        var groups = Scan(e).Where(g => g.Kind == GroupKind.SimilarImage).ToList();
        var withNext = groups.Where(g => g.Members.Any(m => m.File.Path.EndsWith("next_frame.jpg"))).ToList();
        output.WriteLine(string.Join(Environment.NewLine, groups.Select(g => g.Summary + ": " + string.Join(" | ", g.Members.Select(m => Path.GetFileName(m.File.Path) + " [" + m.Relation + "; " + m.Method + "]")))));
        Assert.NotEmpty(withNext); Assert.All(withNext, g => Assert.False(Confirmed(g)));            // listed for review as a look-alike, never claimed as a copy
        Assert.Contains(withNext.SelectMany(g => g.Members), m => m.File.Path.EndsWith("next_frame.jpg") && m.Relation == "Similar" && m.Method.Contains("taken at different times"));
        var confirmed = groups.Where(Confirmed).ToList();                                            // the re-compressed copy of the same moment keeps its confirmed verdict
        Assert.Single(confirmed);
        Assert.Equal(new[] { "orig.jpg", "same_moment_q40.jpg" }, confirmed[0].Members.Select(m => Path.GetFileName(m.File.Path)).OrderBy(x => x).ToArray());
        Assert.All(confirmed[0].Members, m => Assert.DoesNotContain("taken at different times", m.Method));
    }

    [Fact]
    public void Without_capture_times_a_look_alike_is_judged_by_the_pictures_alone_as_before()
    {
        using var e = new TestEnv();
        var img = ImageFactory.Render(78, 480, 360);
        Save(img, Path.Combine(e.Files, "orig.jpg"), null); Save(img, Path.Combine(e.Files, "q40.jpg"), null, quality: 40);
        var g = Scan(e).Single(x => x.Kind == GroupKind.SimilarImage);
        Assert.True(Confirmed(g));
    }
}
