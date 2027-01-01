using System.Windows.Media;
using System.Windows.Media.Imaging;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Models;
using Xunit.Abstractions;

namespace DupScout.Tests.Images;

public sealed class ImageCorpus : IDisposable
{
    public readonly string Dir = ImageFactory.TempDir();
    public readonly ImageAnalyzer A = new();
    public readonly BitmapSource Base = ImageFactory.Render(1, 640, 480);
    public readonly List<FeatureItem> Unrelated = new();

    public ImageCorpus()
    {
        for (int i = 0; i < 30; i++)
        {
            int w = 400 + (i * 37) % 500, h = 300 + (i * 53) % 400;
            var path = Path.Combine(Dir, $"unrelated{i}.jpg");
            ImageFactory.Save(ImageFactory.Render(100 + i, w, h), path);
            Unrelated.Add(ImageFactory.Extract(A, path, 1000 + i));
        }
    }
    public void Dispose() { try { Directory.Delete(Dir, true); } catch { } }
}

public class ImageAnalyzerTests : IClassFixture<ImageCorpus>
{
    private readonly ImageCorpus _c;
    private readonly ITestOutputHelper _out;
    public ImageAnalyzerTests(ImageCorpus c, ITestOutputHelper o) { _c = c; _out = o; }

    FeatureItem Item(BitmapSource src, string name, long id, int q = 90)
    {
        var path = Path.Combine(_c.Dir, name);
        ImageFactory.Save(src, path, q);
        return ImageFactory.Extract(_c.A, path, id);
    }

    IReadOnlyList<SimilarPair> Run(IEnumerable<FeatureItem> mine, SimilaritySettings? s = null)
    {
        var pairs = ImageFactory.Match(_c.A, mine.Concat(_c.Unrelated).ToList(), s);
        foreach (var p in pairs) _out.WriteLine($"{p.A}-{p.B} {p.Relation} score={p.Score:F3} {p.Method}");
        Assert.DoesNotContain(pairs, p => p.A >= 1000 || p.B >= 1000);   // nothing may pair with the unrelated corpus
        return pairs;
    }

    static SimilarPair? Find(IReadOnlyList<SimilarPair> ps, long a, long b) => ps.FirstOrDefault(p => p.A == Math.Min(a, b) && p.B == Math.Max(a, b));

    [Fact]
    public void Same_content_in_different_formats_matches()
    {
        var items = new[] { Item(_c.Base, "b.png", 1), Item(_c.Base, "b.jpg", 2), Item(_c.Base, "b.bmp", 3), Item(_c.Base, "b.tif", 4) };
        var pairs = Run(items);
        Assert.Equal(6, pairs.Count);
        Assert.All(pairs, p => Assert.Equal(ImageAnalyzer.RelRecompressed, p.Relation));
        Assert.Equal("JPEG 640x480", items[1].Meta_Format());
    }

    [Theory]
    [InlineData(320, 240, ImageAnalyzer.RelResized)]
    [InlineData(1280, 960, ImageAnalyzer.RelResized)]
    [InlineData(160, 120, ImageAnalyzer.RelResized)]
    public void Resized_matches(int w, int h, string rel)
    {
        var pairs = Run(new[] { Item(_c.Base, "o.png", 1), Item(ImageFactory.Resize(_c.Base, w, h), $"r{w}.jpg", 2) });
        Assert.Equal(rel, Assert.Single(pairs).Relation);
    }

    [Fact]
    public void Heavy_recompression_matches()
    {
        var pairs = Run(new[] { Item(_c.Base, "o.png", 1), Item(_c.Base, "q8.jpg", 2, 8), Item(ImageFactory.Resize(_c.Base, 320, 240), "q15.jpg", 3, 15) });
        Assert.NotNull(Find(pairs, 1, 2)); Assert.NotNull(Find(pairs, 1, 3));
    }

    [Theory]
    [InlineData(1.0, 25)]
    [InlineData(1.0, -25)]
    [InlineData(1.2, 0)]
    [InlineData(0.8, 10)]
    public void Brightness_contrast_tweak_matches(double contrast, int brightness)
    {
        var pairs = Run(new[] { Item(_c.Base, "o.png", 1), Item(ImageFactory.Tweak(_c.Base, contrast, brightness), "t.png", 2) });
        Assert.NotNull(Find(pairs, 1, 2));
    }

    [Fact]
    public void Rotations_and_mirrors_detected_with_labels()
    {
        var b = _c.Base;
        var items = new[] { Item(b, "o.png", 1), Item(ImageFactory.Rotate(b, 90), "r90.png", 2), Item(ImageFactory.Rotate(b, 180), "r180.png", 3),
            Item(ImageFactory.Rotate(b, 270), "r270.png", 4), Item(ImageFactory.MirrorH(b), "mh.png", 5), Item(ImageFactory.MirrorV(b), "mv.png", 6) };
        var pairs = Run(items);
        foreach (long id in new long[] { 2, 3, 4 }) Assert.Equal(ImageAnalyzer.RelRotated, Find(pairs, 1, id)?.Relation);
        foreach (long id in new long[] { 5, 6 }) Assert.Equal(ImageAnalyzer.RelMirrored, Find(pairs, 1, id)?.Relation);
    }

    [Fact]
    public void Rotations_not_reported_when_disabled()
    {
        var b = _c.Base;
        var items = new[] { Item(b, "o.png", 1), Item(ImageFactory.Rotate(b, 90), "r90.png", 2), Item(ImageFactory.Rotate(b, 180), "r180.png", 3),
            Item(ImageFactory.Rotate(b, 270), "r270.png", 4), Item(ImageFactory.MirrorH(b), "mh.png", 5), Item(ImageFactory.MirrorV(b), "mv.png", 6) };
        Assert.Empty(Run(items, new SimilaritySettings { DetectRotationsAndMirrors = false }));
    }

    [Theory]
    [InlineData(0.1, 0.1, 0.8, 0.8)]      // centre 80%
    [InlineData(0.12, 0.2, 0.75, 0.75)]   // off-centre 75%
    [InlineData(0.075, 0.075, 0.85, 0.85)] // centre 85%
    [InlineData(0.05, 0.05, 0.9, 0.9)]    // centre 90%
    public void Crops_detected(double x, double y, double w, double h)
    {
        var pairs = Run(new[] { Item(_c.Base, "o.png", 1), Item(ImageFactory.Crop(_c.Base, x, y, w, h), "c.jpg", 2) });
        Assert.True(ImageAnalyzer.RelCropped == Find(pairs, 1, 2)?.Relation, Find(pairs, 1, 2)?.Method);
    }

    [Fact]
    public void Random_crops_detection_rate_is_documented_and_never_mislabelled()
    {
        // Crops are found only when close to the stored window grid (scales 90/80/70%), so this is a rate, not a guarantee.
        var rnd = new Random(5); int tried = 0, found = 0;
        for (int img = 0; img < 6; img++)
        {
            var src = ImageFactory.Render(300 + img, 640, 480);
            var items = new List<FeatureItem> { Item(src, $"rc{img}.png", 1) };
            var specs = new List<(double x, double y, double s)>();
            for (int t = 0; t < 8; t++)
            {
                double s = 0.75 + rnd.NextDouble() * 0.2, x = rnd.NextDouble() * (1 - s), y = rnd.NextDouble() * (1 - s);
                specs.Add((x, y, s)); items.Add(Item(ImageFactory.Crop(src, x, y, s, s), $"rc{img}_{t}.jpg", 2 + t));
            }
            var pairs = ImageFactory.Match(_c.A, items);
            for (int t = 0; t < 8; t++)
            {
                tried++;
                var p = Find(pairs, 1, 2 + t);
                if (p != null) { found++; Assert.Contains(p.Relation, new[] { ImageAnalyzer.RelCropped, ImageAnalyzer.RelSimilar, ImageAnalyzer.RelResized }); }
            }
            Assert.DoesNotContain(pairs, p => p.A != 1 && p.B != 1 && p.Relation == ImageAnalyzer.RelRotated);
        }
        _out.WriteLine($"random crops 75-95% found: {found}/{tried}");
        Assert.True(found >= tried / 2, $"{found}/{tried}");
    }

    [Fact]
    public void Many_more_unrelated_images_produce_no_pairs_at_default_settings()
    {
        var items = new List<FeatureItem>();
        for (int i = 0; i < 150; i++)
            items.Add(Item(ImageFactory.Render(2000 + i, 256 + (i % 7) * 20, 192 + (i % 5) * 20), $"u{i}.jpg", 5000 + i));
        var pairs = ImageFactory.Match(_c.A, items.Concat(_c.Unrelated).ToList());
        foreach (var p in pairs) _out.WriteLine($"{p.A}-{p.B} {p.Relation} {p.Score:F3}");
        Assert.Empty(pairs);
    }

    [Fact]
    public void Crops_not_reported_when_disabled()
    {
        var items = new[] { Item(_c.Base, "o.png", 1), Item(ImageFactory.Crop(_c.Base, 0.1, 0.1, 0.8, 0.8), "c1.jpg", 2), Item(ImageFactory.Crop(_c.Base, 0.12, 0.2, 0.75, 0.75), "c2.jpg", 3) };
        Assert.DoesNotContain(Run(items, new SimilaritySettings { DetectCrops = false }), p => p.Relation == ImageAnalyzer.RelCropped);
    }

    [Fact]
    public void Unrelated_images_produce_no_pairs()
    {
        Assert.True(_c.Unrelated.Count >= 20);
        Assert.Empty(ImageFactory.Match(_c.A, _c.Unrelated, new SimilaritySettings { ImageMaxHamming = 10 }));
    }

    [Fact]
    public void Flat_images_do_not_cluster()
    {
        var items = new List<FeatureItem>();
        long id = 1;
        foreach (var col in new[] { Colors.White, Colors.Black, Colors.Gray, Colors.Red, Colors.Blue, Colors.White, Colors.Gray })
        {
            items.Add(Item(ImageFactory.Flat(200 + (int)id * 10, 150, col), $"flat{id}.png", id)); id++;
        }
        Assert.Empty(ImageFactory.Match(_c.A, items));
    }

    [Fact]
    public void Undecodable_files_return_null_without_throwing()
    {
        var good = Path.Combine(_c.Dir, "good.jpg"); ImageFactory.Save(_c.Base, good);
        var bytes = File.ReadAllBytes(good);
        var cases = new Dictionary<string, byte[]>
        {
            ["zero.jpg"] = Array.Empty<byte>(),
            ["text.png"] = System.Text.Encoding.UTF8.GetBytes("this is not an image at all"),
            ["random.bmp"] = new Random(5).NextBytes2(5000),
            ["headeronly.jpg"] = bytes[..20],
            ["truncated.png"] = Truncated(Path.Combine(_c.Dir, "t.png"), 0.4),
        };
        foreach (var (name, data) in cases)
        {
            var p = Path.Combine(_c.Dir, "bad_" + name);
            File.WriteAllBytes(p, data);
            var r = _c.A.Extract(Input(p), CancellationToken.None);
            _out.WriteLine($"{name}: {(r == null ? "null" : "decoded: " + r.Meta.Format)}");
            if (name != "truncated.png") Assert.Null(r);   // partial PNG may legitimately decode a prefix; only must not throw
        }
        Assert.Null(_c.A.Extract(Input(Path.Combine(_c.Dir, "missing.png")), CancellationToken.None));
        Assert.Null(_c.A.Extract(Input(_c.Dir), CancellationToken.None));
    }

    byte[] Truncated(string path, double frac)
    {
        ImageFactory.Save(_c.Base, path);
        var b = File.ReadAllBytes(path); return b[..(int)(b.Length * frac)];
    }

    DupScout.Core.Analysis.AnalysisInput Input(string path) => new()
    {
        File = new FileRecord { Path = path, Extension = Path.GetExtension(path).ToLowerInvariant(), Category = FileCategory.Image },
        Tools = new DupScout.Core.Infrastructure.ToolLocator(), Log = DupScout.Core.Infrastructure.NullLog.Instance, Limits = new PerformanceSettings().Resolve()
    };

    [Fact]
    public void Huge_dimension_header_is_refused_before_decoding()
    {
        var p = Path.Combine(_c.Dir, "bomb.png");
        File.WriteAllBytes(p, CraftPng(30000, 30000));   // 900 MP header, no pixel data
        var hdr = WicDecoder.ReadHeader(p);
        _out.WriteLine($"header read: {hdr}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(_c.A.Extract(Input(p), CancellationToken.None));
        Assert.True(sw.ElapsedMilliseconds < 2000, $"took {sw.ElapsedMilliseconds} ms");
        if (hdr is { } h) Assert.Equal((30000, 30000), (h.Width, h.Height));
    }

    [Fact]
    public void Header_reports_dimensions_and_format()
    {
        var p = Path.Combine(_c.Dir, "h.png"); ImageFactory.Save(_c.Base, p);
        Assert.Equal(new ImageHeader(640, 480, "PNG"), WicDecoder.ReadHeader(p));
    }

    static byte[] CraftPng(int w, int h)
    {
        var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        void Chunk(string type, byte[] data)
        {
            var be = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(be, data.Length); ms.Write(be);
            var td = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray(); ms.Write(td);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(be, System.IO.Hashing.Crc32.HashToUInt32(td)); ms.Write(be);
        }
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, w); System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8; ihdr[9] = 2;
        Chunk("IHDR", ihdr); Chunk("IDAT", new byte[] { 0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01 }); Chunk("IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    [Fact]
    public void Extract_honours_cancellation()
    {
        var p = Path.Combine(_c.Dir, "c.png"); ImageFactory.Save(_c.Base, p);
        var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => _c.A.Extract(Input(p), cts.Token));
    }

    [Fact]
    public void Identical_sha_pairs_are_skipped()
    {
        var path = Path.Combine(_c.Dir, "s.png"); ImageFactory.Save(_c.Base, path);
        var items = new[] { ImageFactory.Extract(_c.A, path, 1, "AB"), ImageFactory.Extract(_c.A, path, 2, "ab") };
        Assert.Empty(ImageFactory.Match(_c.A, items));
    }

    [Fact]
    public void Output_is_deterministic_and_each_pair_reported_once()
    {
        var b = _c.Base;
        var items = new[] { Item(b, "o.png", 1), Item(b, "o.jpg", 2), Item(ImageFactory.Rotate(b, 90), "r.png", 3), Item(ImageFactory.Crop(b, .1, .1, .8, .8), "c.png", 4) };
        var p1 = Run(items); var p2 = Run(items.Reverse());
        Assert.Equal(p1, p2);
        Assert.Equal(p1.Count, p1.Select(p => (p.A, p.B)).Distinct().Count());
        Assert.All(p1, p => Assert.True(p.A < p.B));
    }

    [Fact]
    public void Decodes_on_any_thread_in_parallel()
    {
        var paths = Enumerable.Range(0, 8).Select(i => { var p = Path.Combine(_c.Dir, $"par{i}.jpg"); ImageFactory.Save(ImageFactory.Render(500 + i, 800, 600), p); return p; }).ToArray();
        var res = new FeatureItem?[8];
        Parallel.For(0, 8, i => res[i] = ImageFactory.Extract(_c.A, paths[i], i + 1));
        Assert.All(res, r => Assert.NotNull(r));
    }

    [Fact]
    public void Difference_map_highlights_changes()
    {
        var a = Path.Combine(_c.Dir, "da.png"); var b = Path.Combine(_c.Dir, "db.png");
        ImageFactory.Save(_c.Base, a); ImageFactory.Save(ImageFactory.Tweak(_c.Base, 1.0, 60), b);
        var map = ImageTools.DifferenceMap(a, b, 200);
        Assert.NotNull(map); Assert.True(map!.IsFrozen); Assert.Equal(200, map.PixelWidth);
        var same = ImageTools.DifferenceMap(a, a, 200)!;
        Assert.True(Mean(map) > Mean(same) + 10);
        var thumb = ImageTools.LoadScaled(a, 100);
        Assert.Equal(100, thumb!.PixelWidth); Assert.True(thumb.IsFrozen);
        Assert.Null(ImageTools.LoadScaled(Path.Combine(_c.Dir, "nope.png"), 100));
    }

    static double Mean(BitmapSource s) { var px = new byte[s.PixelWidth * s.PixelHeight * 4]; s.CopyPixels(px, s.PixelWidth * 4, 0); return px.Average(x => (double)x); }
}

static class TestExt
{
    public static string? Meta_Format(this FeatureItem i) => i.File.Meta?.Format;
    public static byte[] NextBytes2(this Random r, int n) { var b = new byte[n]; r.NextBytes(b); return b; }
}
