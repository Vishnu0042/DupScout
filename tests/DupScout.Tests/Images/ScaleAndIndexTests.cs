using System.Diagnostics;
using System.Numerics;
using System.Windows.Media.Imaging;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Models;
using Xunit.Abstractions;

namespace DupScout.Tests.Images;

[Collection("Timing")]
public class ScaleAndIndexTests
{
    private readonly ITestOutputHelper _out;
    public ScaleAndIndexTests(ITestOutputHelper o) { _out = o; }

    static ulong Rnd(Random r) => (ulong)r.NextInt64() ^ ((ulong)r.NextInt64() << 1);

    /// <summary>Minimal BK-tree, test-only: used to show why the shipping index is multi-index hashing.</summary>
    sealed class BkTree
    {
        sealed class Node { public ulong H; public int Id; public Dictionary<int, Node>? Kids; }
        Node? _root;
        public void Add(ulong h, int id)
        {
            if (_root == null) { _root = new Node { H = h, Id = id }; return; }
            var n = _root;
            while (true)
            {
                int d = BitOperations.PopCount(n.H ^ h);
                n.Kids ??= new();
                if (n.Kids.TryGetValue(d, out var k)) n = k; else { n.Kids[d] = new Node { H = h, Id = id }; return; }
            }
        }
        public void Query(ulong q, int r, List<int> hits)
        {
            var stack = new Stack<Node>(); if (_root != null) stack.Push(_root);
            while (stack.Count > 0)
            {
                var n = stack.Pop(); int d = BitOperations.PopCount(n.H ^ q);
                if (d <= r) hits.Add(n.Id);
                if (n.Kids == null) continue;
                foreach (var (kd, kn) in n.Kids) if (kd >= d - r && kd <= d + r) stack.Push(kn);
            }
        }
    }

    [Theory]
    [InlineData(0), InlineData(3), InlineData(8), InlineData(16)]
    public void Index_matches_brute_force_on_10k_random_hashes(int radius)
    {
        var rnd = new Random(42);
        var h = new ulong[10_000];
        for (int i = 0; i < h.Length; i++)   // mix of uniform and clustered (near-duplicate) hashes
            h[i] = i % 5 == 0 && i > 0 ? h[rnd.Next(i)] ^ (1UL << rnd.Next(64)) ^ (1UL << rnd.Next(64)) : Rnd(rnd);
        var idx = new HammingIndex(h, radius);
        var hits = new List<int>();
        for (int q = 0; q < 300; q++)
        {
            ulong qh = q % 2 == 0 ? Rnd(rnd) : h[rnd.Next(h.Length)] ^ (1UL << rnd.Next(64));
            hits.Clear(); idx.Query(qh, radius, hits);
            var expect = Enumerable.Range(0, h.Length).Where(i => BitOperations.PopCount(h[i] ^ qh) <= radius).ToList();
            Assert.Equal(expect, hits.OrderBy(x => x).ToList());
            Assert.Equal(hits.Count, hits.Distinct().Count());
        }
    }

    [Fact]
    public void Index_vs_BkTree_timing_for_20k_hashes_radius_8()
    {
        var rnd = new Random(7); int n = 20_000;
        var h = Enumerable.Range(0, n).Select(_ => Rnd(rnd)).ToArray();
        var bk = new BkTree(); for (int i = 0; i < n; i++) bk.Add(h[i], i);
        var idx = new HammingIndex(h, 8);
        var a = new List<int>(); var b = new List<int>();
        var sw = Stopwatch.StartNew(); long ca = 0;
        for (int q = 0; q < 2000; q++) { a.Clear(); bk.Query(h[q], 8, a); ca += a.Count; }
        long bkMs = sw.ElapsedMilliseconds; sw.Restart(); long cb = 0;
        for (int q = 0; q < 2000; q++) { b.Clear(); idx.Query(h[q], 8, b); cb += b.Count; }
        long ixMs = sw.ElapsedMilliseconds;
        _out.WriteLine($"2000 queries r=8 over 20k hashes: BK-tree {bkMs} ms, multi-index {ixMs} ms (hits {ca}/{cb})");
        Assert.Equal(ca, cb);
    }

    static ImageFeatures Synthetic(Random r, int w, int h)
    {
        var f = new ImageFeatures { Width = w, Height = h, AHash = Rnd(r), WHash = Rnd(r), WindowMask = (1L << ImageFeatures.WindowCount) - 1 };
        for (int i = 0; i < 8; i++) { f.P[i] = Rnd(r); f.D[i] = Rnd(r); }
        r.NextBytes(f.Color);
        for (int i = 0; i < ImageFeatures.WindowCount; i++) { f.WinP[i] = Rnd(r); f.WinD[i] = Rnd(r); }
        return f;
    }

    static ulong Flip(Random r, ulong v, int bits) { for (int i = 0; i < bits; i++) v ^= 1UL << r.Next(64); return v; }

    [Fact]
    public void Serialization_round_trips()
    {
        var f = Synthetic(new Random(1), 4032, 3024); f.Flat = false; f.WindowMask = 0x1A5F1_2A5F1L;
        var bytes = f.Serialize();
        Assert.Equal(ImageFeatures.SerializedSize, bytes.Length);
        Assert.True(bytes.Length < 1000);
        var g = ImageFeatures.Parse(bytes)!;
        Assert.Equal((f.Width, f.Height, f.Flat, f.WindowMask, f.AHash, f.WHash), (g.Width, g.Height, g.Flat, g.WindowMask, g.AHash, g.WHash));
        Assert.Equal(f.P, g.P); Assert.Equal(f.D, g.D); Assert.Equal(f.Color, g.Color); Assert.Equal(f.WinP, g.WinP); Assert.Equal(f.WinD, g.WinD);
        Assert.Equal(bytes, g.Serialize());
        Assert.Null(ImageFeatures.Parse(bytes[..100]));
        var bad = (byte[])bytes.Clone(); bad[0] = 99; Assert.Null(ImageFeatures.Parse(bad));
        f.Flat = true; Assert.True(ImageFeatures.Parse(f.Serialize())!.Flat);
    }

    [Fact]
    public void Match_20k_synthetic_images_is_fast_and_finds_planted_pairs()
    {
        const int N = 20_000;
        var rnd = new Random(2024);
        var feats = new ImageFeatures[N];
        for (int i = 0; i < N; i++) feats[i] = Synthetic(rnd, 1000 + rnd.Next(3000), 800 + rnd.Next(2000));
        // plant: [0,100) near-dup of i+100.. , rotated, cropped
        var expect = new Dictionary<(long, long), string>();
        int next = 0;
        for (int i = 0; i < 100; i++)
        {
            var src = feats[i];
            int dst = 100 + i;
            var d = Synthetic(rnd, src.Width / 2, src.Height / 2);   // same aspect => "Resized"
            d.P[0] = Flip(rnd, src.P[0], 3); d.D[0] = Flip(rnd, src.D[0], 2); d.AHash = Flip(rnd, src.AHash, 3); d.WHash = Flip(rnd, src.WHash, 3);
            d.Color = (byte[])src.Color.Clone();
            feats[dst] = d; expect[(i + 1, dst + 1)] = ImageAnalyzer.RelResized;

            int rot = 300 + i, o = 1 + i % 7;
            var rt = Synthetic(rnd, src.Height, src.Width);
            rt.P[0] = Flip(rnd, src.P[o], 2); rt.D[0] = Flip(rnd, src.D[o], 2);
            rt.Color = ImageHashing.Orient(src.Color.AsSpan(0, 16).ToArray(), 4, o).Concat(ImageHashing.Orient(src.Color.AsSpan(16, 16).ToArray(), 4, o)).Concat(ImageHashing.Orient(src.Color.AsSpan(32, 16).ToArray(), 4, o)).ToArray();
            feats[rot] = rt; expect[(i + 1, rot + 1)] = o >= 4 ? ImageAnalyzer.RelMirrored : ImageAnalyzer.RelRotated;

            int crop = 500 + i, w = i % ImageFeatures.WindowCount;
            var cr = Synthetic(rnd, (int)(src.Width * .8), (int)(src.Height * .8));
            cr.P[0] = Flip(rnd, src.WinP[w], 2); cr.D[0] = Flip(rnd, src.WinD[w], 2);
            feats[crop] = cr; expect[(i + 1, crop + 1)] = ImageAnalyzer.RelCropped;
            next++;
        }
        var items = feats.Select((f, i) => new FeatureItem(i + 1, new FileRecord { Id = i + 1, Path = $"x{i}.jpg" }, f.Serialize())).ToList();
        var a = new ImageAnalyzer();
        double lastProgress = 0;
        var ctx = new MatchContext { Settings = new SimilaritySettings { VerifyImages = false }, Log = DupScout.Core.Infrastructure.NullLog.Instance, Progress = new Progress<double>(p => lastProgress = p) };   // candidate stage only: the planted features have no real files to verify
        var sw = Stopwatch.StartNew();
        var pairs = a.Match(items, ctx, CancellationToken.None);
        sw.Stop();
        _out.WriteLine($"Match N={N}: {sw.ElapsedMilliseconds} ms, {pairs.Count} pairs ({expect.Count} planted)");
        foreach (var kv in expect)
        {
            var p = pairs.FirstOrDefault(x => x.A == kv.Key.Item1 && x.B == kv.Key.Item2);
            Assert.True(p != null, $"planted pair {kv.Key} ({kv.Value}) not found");
            Assert.Equal(kv.Value, p!.Relation);
        }
        Assert.Equal(expect.Count, pairs.Count);   // uniform random hashes: no accidental pairs expected
        Assert.True(sw.ElapsedMilliseconds < 15_000, $"too slow: {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Match_honours_cancellation()
    {
        var rnd = new Random(1);
        var items = Enumerable.Range(0, 3000).Select(i => new FeatureItem(i + 1, new FileRecord { Id = i + 1 }, Synthetic(rnd, 100, 100).Serialize())).ToList();
        var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => new ImageAnalyzer().Match(items,
            new MatchContext { Settings = new SimilaritySettings(), Log = DupScout.Core.Infrastructure.NullLog.Instance }, cts.Token));
    }

    [Fact]
    public void Invalid_blobs_are_ignored()
    {
        var items = new[] { new FeatureItem(1, new FileRecord { Id = 1 }, new byte[10]), new FeatureItem(2, new FileRecord { Id = 2 }, Array.Empty<byte>()) };
        Assert.Empty(new ImageAnalyzer().Match(items, new MatchContext { Settings = new SimilaritySettings(), Log = DupScout.Core.Infrastructure.NullLog.Instance }, CancellationToken.None));
    }
}
