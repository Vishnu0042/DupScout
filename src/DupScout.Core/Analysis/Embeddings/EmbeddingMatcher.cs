using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using DupScout.Core.Models;

namespace DupScout.Core.Analysis.Embeddings;

/// <summary>Blob format: [1 = float16][dim:uint16 LE][dim x Half]. Vectors are expected L2-normalised.</summary>
public static class EmbeddingBlob
{
    public static byte[] Encode(float[] v)
    {
        var b = new byte[3 + v.Length * 2];
        b[0] = 1; BitConverter.TryWriteBytes(b.AsSpan(1), (ushort)v.Length);
        for (int i = 0; i < v.Length; i++) BitConverter.TryWriteBytes(b.AsSpan(3 + i * 2), (Half)v[i]);
        return b;
    }

    public static float[]? Decode(byte[] b)
    {
        if (b.Length < 5 || b[0] != 1) return null;
        int d = BitConverter.ToUInt16(b, 1);
        if (d == 0 || b.Length != 3 + d * 2) return null;
        var v = new float[d];
        for (int i = 0; i < d; i++) v[i] = (float)BitConverter.ToHalf(b, 3 + i * 2);
        return v;
    }
}

/// <summary>Cosine matching of unit vectors: exact all-pairs for small N, random-hyperplane LSH (multi-table) + exact verification above that.</summary>
public static class EmbeddingMatcher
{
    public const string Method = "ONNX embedding (cosine)";
    private const int Tables = 12, BaseBits = 14, ExtraBits = 6, BucketCap = 256;

    public static IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct)
    {
        var decoded = new List<(FeatureItem Item, float[] V)>(items.Count);
        foreach (var it in items) { var v = EmbeddingBlob.Decode(it.Data); if (v != null) decoded.Add((it, v)); }
        if (decoded.Count < 2) return Array.Empty<SimilarPair>();
        int dim = decoded.GroupBy(x => x.V.Length).OrderByDescending(g => g.Count()).First().Key;   // mixed dims only after a model swap
        decoded = decoded.Where(x => x.V.Length == dim).ToList();
        int n = decoded.Count;
        var flat = new float[n * dim];
        var ok = new List<int>(n);
        for (int i = 0; i < n; i++)
        {
            double ss = 0; foreach (var x in decoded[i].V) ss += (double)x * x;
            if (!(ss > 1e-12) || !double.IsFinite(ss)) continue;
            float inv = (float)(1 / Math.Sqrt(ss));
            for (int k = 0; k < dim; k++) flat[ok.Count * dim + k] = decoded[i].V[k] * inv;
            ok.Add(i);
        }
        var map = ok.Select(i => decoded[i].Item).ToList();
        var pairs = FindPairs(flat, map.Count, dim, EmbeddingConfig.MinCosine, ct, ctx.Progress);
        var res = new List<SimilarPair>(pairs.Count);
        foreach (var (a, b, cos) in pairs)
        {
            var fa = map[a].File; var fb = map[b].File;
            if (fa.Sha256 != null && fa.Sha256 == fb.Sha256) continue;      // byte-identical: the engine's exact stage owns these
            res.Add(new SimilarPair(map[a].FileId, map[b].FileId, cos, "Similar", Method));
        }
        return res;
    }

    /// <summary>flat = n unit vectors of length d. Returns pairs (a &lt; b) with dot >= minCos.</summary>
    public static List<(int A, int B, float Cos)> FindPairs(float[] flat, int n, int d, double minCos, CancellationToken ct,
        IProgress<double>? progress = null, int bruteForceLimit = 4000)
    {
        if (n < 2) return new();
        return n <= bruteForceLimit ? Brute(flat, n, d, (float)minCos, ct, progress) : Lsh(flat, n, d, (float)minCos, ct, progress);
    }

    private static List<(int, int, float)> Brute(float[] f, int n, int d, float min, CancellationToken ct, IProgress<double>? progress)
    {
        var bag = new ConcurrentBag<(int, int, float)>();
        long done = 0;
        Parallel.For(0, n - 1, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var a = f.AsSpan(i * d, d);
            for (int j = i + 1; j < n; j++) { float c = Dot(a, f.AsSpan(j * d, d)); if (c >= min) bag.Add((i, j, c)); }
            long k = Interlocked.Increment(ref done);
            if ((k & 63) == 0) progress?.Report((double)k / n);
        });
        progress?.Report(1);
        return bag.ToList();
    }

    private static List<(int, int, float)> Lsh(float[] f, int n, int d, float min, CancellationToken ct, IProgress<double>? progress)
    {
        int bits = BaseBits + ExtraBits;
        var rng = new Random(0x5EED);
        var planes = new float[Tables * bits * d];
        for (int i = 0; i < planes.Length; i++)
        {
            double u1 = 1 - rng.NextDouble(), u2 = rng.NextDouble();
            planes[i] = (float)(Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2));
        }
        var sig = new uint[Tables][];
        for (int t = 0; t < Tables; t++) sig[t] = new uint[n];
        Parallel.For(0, n, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var v = f.AsSpan(i * d, d);
            for (int t = 0; t < Tables; t++)
            {
                uint s = 0;
                for (int b = 0; b < bits; b++) s = (s << 1) | (Dot(v, planes.AsSpan((t * bits + b) * d, d)) >= 0 ? 1u : 0u);
                sig[t][i] = s;      // first BaseBits bits are the bucket id, the rest only split oversized buckets
            }
        });
        progress?.Report(0.3);

        var found = new ConcurrentDictionary<long, float>();
        int tablesDone = 0;
        Parallel.For(0, Tables, new ParallelOptions { CancellationToken = ct }, t =>
        {
            var keys = (uint[])sig[t].Clone();
            var idx = Enumerable.Range(0, n).ToArray();
            Array.Sort(keys, idx);
            for (int s = 0; s < n;)
            {
                int e = s + 1;
                while (e < n && keys[e] >> ExtraBits == keys[s] >> ExtraBits) e++;
                if (e - s <= BucketCap) AllPairs(s, e);
                else
                    for (int s2 = s; s2 < e;)
                    {
                        int e2 = s2 + 1;
                        while (e2 < e && keys[e2] == keys[s2]) e2++;
                        AllPairs(s2, e2);
                        s2 = e2;
                    }
                s = e; ct.ThrowIfCancellationRequested();
            }
            progress?.Report(0.3 + 0.7 * Interlocked.Increment(ref tablesDone) / Tables);

            void AllPairs(int from, int to)
            {
                for (int x = from; x < to - 1; x++)
                {
                    int i = idx[x];
                    var a = f.AsSpan(i * d, d);
                    for (int y = x + 1; y < to; y++)
                    {
                        int j = idx[y], lo = Math.Min(i, j), hi = Math.Max(i, j);
                        long key = ((long)lo << 32) | (uint)hi;
                        if (found.ContainsKey(key)) continue;
                        float c = Dot(a, f.AsSpan(j * d, d));
                        if (c >= min) found[key] = c;
                    }
                }
            }
        });
        progress?.Report(1);
        return found.Select(kv => ((int)(kv.Key >> 32), (int)(kv.Key & 0xFFFFFFFF), kv.Value)).ToList();
    }

    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int i = 0, w = Vector<float>.Count;
        var acc = Vector<float>.Zero;
        for (; i <= a.Length - w; i += w) acc += new Vector<float>(a.Slice(i)) * new Vector<float>(b.Slice(i));
        float s = Vector.Sum(acc);
        for (; i < a.Length; i++) s += a[i] * b[i];
        return s;
    }
}
