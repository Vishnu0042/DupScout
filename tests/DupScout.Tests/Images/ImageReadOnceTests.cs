using System.Windows.Media;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Tests.Images;

/// <summary>
/// 5.2: the analysis step reads a picture from disk once and runs both decodes (128 px hashes, 320 px local-feature signature) from memory. The stored features
/// must be byte-for-byte what 5.1.3 computed with two reads from disk, otherwise every cached feature and verdict would silently mean something else.
/// </summary>
public class ImageReadOnceTests
{
    private static byte[] Old(string path)
    {
        var bmp = WicDecoder.Load(path, h => (Math.Clamp(h.Width, 64, 128), Math.Clamp(h.Height, 64, 128)), out var hdr)!;
        var bgra = WicDecoder.ToBgra(bmp, out int w, out int h2);
        var f = ImageHashing.Compute(bgra, w, h2, hdr.Width, hdr.Height);
        if (!f.Flat) (f.Orb, f.OrbFlip) = GeometricVerifier.Signatures(path);
        return f.Serialize();
    }

    private static byte[]? New(string path) => new ImageAnalyzer().Extract(new AnalysisInput
    {
        File = new FileRecord { Path = path, Size = new FileInfo(path).Length, Extension = Path.GetExtension(path).ToLowerInvariant() },
        Tools = new ToolLocator(), Log = NullLog.Instance, Limits = new PerformanceSettings().Resolve(), ExternalProcessGate = new SemaphoreSlim(1),
    }, CancellationToken.None)?.Data;

    [Fact]
    public void Read_once_features_equal_the_two_read_features_for_every_format()
    {
        var dir = ImageFactory.TempDir();
        try
        {
            var photo = ImageFactory.Render(901, 1600, 1200);
            var files = new List<string>();
            foreach (var ext in new[] { ".jpg", ".png", ".bmp", ".tif", ".gif" }) { var p = Path.Combine(dir, "photo" + ext); ImageFactory.Save(photo, p); files.Add(p); }
            var q40 = Path.Combine(dir, "q40.jpg"); ImageFactory.Save(ImageFactory.Render(902, 1024, 768), q40, 40); files.Add(q40);
            var tall = Path.Combine(dir, "tall.jpg"); ImageFactory.Save(ImageFactory.Render(903, 600, 1800), tall); files.Add(tall);
            var tiny = Path.Combine(dir, "tiny.png"); ImageFactory.Save(ImageFactory.Render(904, 40, 30), tiny); files.Add(tiny);
            var flat = Path.Combine(dir, "flat.png"); ImageFactory.Save(ImageFactory.Flat(800, 600, Colors.SteelBlue), flat); files.Add(flat);
            var exif = Path.Combine(dir, "exif6.jpg"); var px = new byte[640 * 480 * 4]; new Random(5).NextBytes(px);
            ImageFactory.Sta(() => { Ai.FaceRecognitionTests.WriteJpeg(exif, px, 640, 480, 6); return 0; }); files.Add(exif);
            foreach (var f in files)
            {
                var n = New(f);
                Assert.NotNull(n);
                Assert.True(Old(f).AsSpan().SequenceEqual(n), "features differ for " + Path.GetFileName(f));
                // the verification step's 640-px ORB features: decoded from the bytes in memory (hard-disk friendly) = decoded from the file
                using var a = GeometricVerifier.Extract(f, out bool ra);
                using var mem = WicDecoder.ReadAll(f, 64 << 20)!;
                using var b = GeometricVerifier.Extract(mem, out bool rb);
                Assert.Equal(ra, rb); Assert.Equal(a == null, b == null);
                if (a != null)
                {
                    Assert.Equal((a.W, a.H), (b!.W, b.H));
                    Assert.Equal(a.Kps.Select(k => (k.Pt.X, k.Pt.Y, k.Size, k.Angle, k.Octave)), b.Kps.Select(k => (k.Pt.X, k.Pt.Y, k.Size, k.Angle, k.Octave)));
                    Assert.True(a.Raw.AsSpan().SequenceEqual(b.Raw), "ORB descriptors differ for " + Path.GetFileName(f));
                }
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Geometric_verdicts_from_shared_snapshots_equal_verdicts_from_fresh_features()
    {
        var dir = ImageFactory.TempDir();
        try
        {
            var src = ImageFactory.Render(911, 1400, 1000);
            var pics = new Dictionary<string, System.Windows.Media.Imaging.BitmapSource>
            {
                ["orig.jpg"] = src, ["rot90.jpg"] = ImageFactory.Rotate(src, 90), ["tweak.jpg"] = ImageFactory.Tweak(ImageFactory.Resize(src, 900, 643), 1.2, 12), ["mirror.jpg"] = ImageFactory.MirrorH(src),
                ["crop.jpg"] = ImageFactory.Crop(src, 0.1, 0.1, 0.7, 0.7), ["other.jpg"] = ImageFactory.Render(912, 1400, 1000),
            };
            foreach (var (n, b) in pics) ImageFactory.Save(b, Path.Combine(dir, n));
            var names = pics.Keys.ToList(); int compared = 0;
            foreach (var x in names) foreach (var y in names)
            {
                if (x == y) continue;
                using var fa = GeometricVerifier.Extract(Path.Combine(dir, x)); using var fb = GeometricVerifier.Extract(Path.Combine(dir, y));
                Assert.NotNull(fa); Assert.NotNull(fb);
                var fresh = GeometricVerifier.Compare(fa!, fb!);
                using var ra = GeometricVerifier.FromSnapshot(GeometricVerifier.Snap(fa!)); using var rb = GeometricVerifier.FromSnapshot(GeometricVerifier.Snap(fb!));
                Assert.Equal(fresh, GeometricVerifier.Compare(ra, rb));
                // 5.2 (D38): a confirmed perspective match holds in both directions; anything else is exactly the one-way result
                var both = GeometricVerifier.CompareBoth(fa!, fb!);
                if (fresh.Verified && fresh.Model == "perspective") Assert.Equal(GeometricVerifier.Compare(fb!, fa!).Verified, both.Verified);
                else Assert.Equal(fresh, both);
                compared++;
            }
            Assert.Equal(30, compared);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Read_all_refuses_files_over_the_limit_and_never_holds_them_open()
    {
        var dir = ImageFactory.TempDir();
        try
        {
            var p = Path.Combine(dir, "big.bin"); File.WriteAllBytes(p, new byte[4096]);
            Assert.Null(WicDecoder.ReadAll(p, 1000));
            using (var m = WicDecoder.ReadAll(p, 1 << 20)) Assert.Equal(4096, m!.Length);
            File.Delete(p);                                          // nothing keeps the file open
            Assert.Null(WicDecoder.ReadAll(p, 1 << 20));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
