using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Embeddings;
using DupScout.Core.Models;

namespace DupScout.Tests.Gpu;

[Collection("EmbeddingConfig")]
public class EmbeddingMatcherTests
{
    private static float[] Unit(Random r, int d)
    {
        var v = new float[d]; double s = 0;
        for (int i = 0; i < d; i++) { v[i] = (float)(Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble())); s += v[i] * v[i]; }
        for (int i = 0; i < d; i++) v[i] /= (float)Math.Sqrt(s);
        return v;
    }

    private static float[] Perturb(float[] v, Random r, double eps)
    {
        var o = (float[])v.Clone(); double s = 0;
        var n = Unit(r, v.Length);
        for (int i = 0; i < o.Length; i++) { o[i] += (float)(eps * n[i]); s += o[i] * o[i]; }
        for (int i = 0; i < o.Length; i++) o[i] /= (float)Math.Sqrt(s);
        return o;
    }

    [Fact]
    public void Blob_roundtrip_is_compact_and_accurate()
    {
        var v = Unit(new Random(1), 512);
        var b = EmbeddingBlob.Encode(v);
        Assert.True(b.Length <= 4096);
        var back = EmbeddingBlob.Decode(b)!;
        Assert.True(GpuFixture.Cos(v, back) > 0.99999);
        Assert.Null(EmbeddingBlob.Decode(new byte[] { 1, 2 }));
        Assert.Null(EmbeddingBlob.Decode(Array.Empty<byte>()));
    }

    [Fact]
    public void Lsh_finds_the_same_pairs_as_exact_search()
    {
        const int d = 64, groups = 1500, n = 6000;           // 1500 families of 2-3 near-identical vectors + 1500 singletons
        var r = new Random(5); var vs = new List<float[]>();
        for (int g = 0; g < groups; g++) { var b = Unit(r, d); vs.Add(b); vs.Add(Perturb(b, r, 0.15)); if (g % 2 == 0) vs.Add(Perturb(b, r, 0.25)); }
        while (vs.Count < n) vs.Add(Unit(r, d));
        var flat = new float[n * d]; for (int i = 0; i < n; i++) Array.Copy(vs[i], 0, flat, i * d, d);

        var exact = EmbeddingMatcher.FindPairs(flat, n, d, 0.92, default, bruteForceLimit: int.MaxValue);
        var lsh = EmbeddingMatcher.FindPairs(flat, n, d, 0.92, default, bruteForceLimit: 10);
        var ek = exact.Select(p => (p.A, p.B)).ToHashSet(); var lk = lsh.Select(p => (p.A, p.B)).ToHashSet();
        Assert.True(ek.Count >= 1500);
        Assert.True(lk.IsSubsetOf(ek), "LSH must not report anything below the threshold");
        double recall = (double)lk.Count(ek.Contains) / ek.Count;
        Assert.True(recall > 0.97, $"LSH recall {recall:P2} ({lk.Count}/{ek.Count})");
    }

    [Fact]
    public void Match_reports_Similar_with_cosine_score_skips_identical_sha_and_mixed_dims()
    {
        var r = new Random(9); var a = Unit(r, 32); var b = Perturb(a, r, 0.1); var c = Unit(r, 32); var d = Unit(r, 16);
        FeatureItem Item(long id, float[] v, string? sha = null) =>
            new(id, new FileRecord { Id = id, Path = $"C:\\x\\{id}.jpg", Sha256 = sha }, EmbeddingBlob.Encode(v));
        var items = new[] { Item(1, a), Item(2, b), Item(3, c), Item(4, d), Item(5, a, "same"), Item(6, a, "same") };
        EmbeddingConfig.MinCosine = 0.92;
        var pairs = new EmbeddingMatcher_Wrapper().Run(items);
        Assert.All(pairs, p => { Assert.Equal("Similar", p.Relation); Assert.Equal("ONNX embedding (cosine)", p.Method); Assert.InRange(p.Score!.Value, 0.92, 1.0001); });
        Assert.Contains(pairs, p => (p.A, p.B) is (1, 2) or (2, 1));
        Assert.DoesNotContain(pairs, p => (p.A, p.B) is (5, 6) or (6, 5));          // identical SHA-256
        Assert.DoesNotContain(pairs, p => p.A == 3 || p.B == 3 || p.A == 4 || p.B == 4);
        EmbeddingConfig.MinCosine = 0.92;
    }

    private sealed class EmbeddingMatcher_Wrapper
    {
        public IReadOnlyList<SimilarPair> Run(IReadOnlyList<FeatureItem> items) =>
            new ImageEmbeddingAnalyzer().Match(items, new MatchContext { Settings = new SimilaritySettings(), Log = DupScout.Core.Infrastructure.NullLog.Instance }, default);
    }
}
