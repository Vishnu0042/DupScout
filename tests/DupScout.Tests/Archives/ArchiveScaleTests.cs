using System.Diagnostics;
using DupScout.Core.Analysis.Archives;
using DupScout.Core.Analysis.Documents;
using DupScout.Core.Models;
using DupScout.Tests.Documents;
using Xunit.Abstractions;

namespace DupScout.Tests.Archives;

public class ArchiveScaleTests
{
    private readonly ITestOutputHelper _out;
    private readonly ArchiveAnalyzer _a = new();
    public ArchiveScaleTests(ITestOutputHelper o) { _out = o; }

    private static uint[] RandSig(Random r) { var s = new uint[SimilarityKit.SigLen]; for (int i = 0; i < s.Length; i++) s[i] = (uint)r.NextInt64(); return s; }
    private static uint[] Perturb(uint[] s, Random r, double f) { var c = (uint[])s.Clone(); for (int i = 0; i < c.Length; i++) if (r.NextDouble() < f) c[i] = (uint)r.NextInt64(); return c; }
    private static UInt128 H(Random r) => new((ulong)r.NextInt64(), (ulong)r.NextInt64());
    private static FeatureItem Item(long id, ArchiveFeatures f) =>
        new(id, new FileRecord { Id = id, Path = $"c:\\x\\{id}.zip", Extension = ".zip", Size = 5000 + id }, ArchiveBlob.Write(f));

    [Fact]
    public void Match_20kBlobs_MixedWorkload_IsFastAndExact()
    {
        var r = new Random(99); var items = new List<FeatureItem>(); long id = 1; var bases = new List<(long, uint[])>();
        for (int i = 0; i < 16000; i++) { var s = RandSig(r); bases.Add((id, s)); items.Add(Item(id++, new ArchiveFeatures(20, 1 << 20, H(r), H(r), s))); }
        var planted = new HashSet<(long, long)>();
        for (int i = 0; i < 2000; i++) { items.Add(Item(id, new ArchiveFeatures(21, 1 << 20, H(r), H(r), Perturb(bases[i].Item2, r, 0.08)))); planted.Add((bases[i].Item1, id)); id++; }
        var same = new HashSet<(long, long)>();
        for (int i = 0; i < 1000; i++) { var h = H(r); var s = RandSig(r); items.Add(Item(id, new ArchiveFeatures(8, 4096, h, H(r), s))); items.Add(Item(id + 1, new ArchiveFeatures(8, 4096, h, H(r), s))); same.Add((id, id + 1)); id += 2; }
        Assert.Equal(20000, items.Count);
        var sw = Stopwatch.StartNew(); var pairs = Harness.MatchBlobs(_a, items); sw.Stop();
        _out.WriteLine($"[scale] archives Match(20,000 blobs: 16k random + 2k overlapping + 1k same-content pairs) = {sw.ElapsedMilliseconds} ms, {pairs.Count} pairs");
        var found = pairs.Select(p => (p.A, p.B)).ToHashSet();
        Assert.True(planted.Count(found.Contains) >= 1980);
        Assert.All(same, p => Assert.Contains(p, found));
        Assert.Equal(planted.Count(found.Contains) + same.Count, pairs.Count);
        Assert.Contains(pairs, p => p.Relation == ArchiveAnalyzer.RelOverlap);
        Assert.True(sw.ElapsedMilliseconds < 8000);
    }

    [Fact]
    public void Match_DegenerateBucket_10kIdenticalContentSets()
    {
        var r = new Random(3); var items = new List<FeatureItem>(); var h = H(r); var sig = RandSig(r);
        for (int i = 1; i <= 10000; i++) items.Add(Item(i, new ArchiveFeatures(40, 1 << 22, h, H(r), sig)));
        for (int i = 10001; i <= 20000; i++) items.Add(Item(i, new ArchiveFeatures(20, 1 << 20, H(r), H(r), RandSig(r))));
        var sw = Stopwatch.StartNew(); var pairs = Harness.MatchBlobs(_a, items); sw.Stop();
        _out.WriteLine($"[scale] archives Match(10,000 identical content sets + 10,000 random) = {sw.ElapsedMilliseconds} ms, {pairs.Count} pairs");
        Assert.Equal(9999, pairs.Count); Assert.All(pairs, p => Assert.Equal(ArchiveAnalyzer.RelSame, p.Relation));
        Assert.True(Harness.AllConnected(pairs, 10000)); Assert.True(sw.ElapsedMilliseconds < 5000);
    }

    [Fact]
    public void Match_DegenerateCluster_10kOverlappingSets_StaysSubQuadratic()
    {
        var r = new Random(4); var items = new List<FeatureItem>(); var core = RandSig(r);
        for (int i = 1; i <= 10000; i++) items.Add(Item(i, new ArchiveFeatures(40, 1 << 22, H(r), H(r), Perturb(core, r, 0.03))));
        for (int i = 10001; i <= 20000; i++) items.Add(Item(i, new ArchiveFeatures(20, 1 << 20, H(r), H(r), RandSig(r))));
        var sw = Stopwatch.StartNew(); var pairs = Harness.MatchBlobs(_a, items); sw.Stop();
        _out.WriteLine($"[scale] archives Match(10,000 overlapping cluster + 10,000 random) = {sw.ElapsedMilliseconds} ms, {pairs.Count} pairs");
        Assert.True(Harness.AllConnected(pairs, 10000)); Assert.True(pairs.Count < 200_000); Assert.True(sw.ElapsedMilliseconds < 8000);
    }
}
