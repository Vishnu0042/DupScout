using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace DupScout.Core.Analysis.Documents;

/// <summary>
/// MinHash + LSH banding shared by the document and archive analyzers.
/// Estimated Jaccard = fraction of equal signature slots (standard error ~ sqrt(J(1-J)/128) ~ 0.035 at J = 0.8).
/// It estimates set overlap of shingles/entries; it is not a probability.
/// </summary>
public static class SimilarityKit
{
    public const int SigLen = 128;
    public const int Rows = 4;                      // r
    public const int Bands = SigLen / Rows;         // b = 32 => P(candidate) = 1-(1-J^4)^32: 0.999 at J=0.7, 0.99 at 0.6, 0.87 at 0.5
    private const int FullPairLimit = 40;           // buckets up to this size are compared exhaustively
    private const int Window = 4;                   // larger buckets: each member vs the next 4 in a per-band shuffled order

    private static readonly ulong[] MulA = new ulong[SigLen], AddB = new ulong[SigLen];
    static SimilarityKit()
    {
        ulong s = 0x9E3779B97F4A7C15UL;
        for (int i = 0; i < SigLen; i++) { MulA[i] = Mix(ref s) | 1UL; AddB[i] = Mix(ref s); }
    }
    private static ulong Mix(ref ulong s)
    {
        ulong z = (s += 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL; z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public static uint[] MinHash(ReadOnlySpan<ulong> items)
    {
        var sig = new uint[SigLen]; Array.Fill(sig, uint.MaxValue);
        var a = MulA; var b = AddB;
        foreach (var x in items)
            for (int i = 0; i < sig.Length; i++)
            {
                uint v = (uint)((x * a[i] + b[i]) >> 32);
                if (v < sig[i]) sig[i] = v;
            }
        return sig;
    }

    public static double Jaccard(uint[] a, uint[] b)
    {
        int eq = 0;
        for (int i = 0; i < SigLen; i++) if (a[i] == b[i]) eq++;
        return eq / (double)SigLen;
    }

    public static byte[] ToBytes(uint[] sig)
    {
        var r = new byte[SigLen * 4];
        for (int i = 0; i < SigLen; i++) BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(i * 4), sig[i]);
        return r;
    }
    public static uint[] FromBytes(ReadOnlySpan<byte> b)
    {
        var s = new uint[SigLen];
        for (int i = 0; i < SigLen; i++) s[i] = BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(i * 4));
        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BandKey(uint[] s, int band)
    {
        ulong h = 0xCBF29CE484222325UL ^ (ulong)band;
        for (int k = band * Rows; k < band * Rows + Rows; k++) { h = (h ^ s[k]) * 0x100000001B3UL; h ^= h >> 29; }
        return h;
    }

    /// <summary>
    /// Sub-quadratic similar-pair search. Buckets larger than 40 are compared only through a sliding window and, once two
    /// members are already connected by accepted pairs, further pairs between them are skipped (spanning-forest links),
    /// so a giant near-duplicate cluster costs O(n * bands * window) instead of O(n^2).
    /// </summary>
    public static List<(int A, int B, double J)> FindSimilar(IReadOnlyList<uint[]> sigs, double minJ, CancellationToken ct, IProgress<double>? progress = null)
    {
        int n = sigs.Count; var res = new List<(int, int, double)>();
        if (n < 2) return res;
        var accepted = new HashSet<ulong>(); var uf = new int[n];
        for (int i = 0; i < n; i++) uf[i] = i;
        int Find(int x) { while (uf[x] != x) { uf[x] = uf[uf[x]]; x = uf[x]; } return x; }
        var keys = new ulong[n]; var idx = new int[n]; var tmpKeys = new ulong[n];
        for (int band = 0; band < Bands; band++)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < n; i++) { keys[i] = BandKey(sigs[i], band); idx[i] = i; }
            Array.Sort(keys, idx);
            for (int s = 0; s < n;)
            {
                int e = s + 1; while (e < n && keys[e] == keys[s]) e++;
                int g = e - s;
                if (g >= 2)
                {
                    if (g <= FullPairLimit)
                    {
                        for (int p = s; p < e; p++)
                            for (int q = p + 1; q < e; q++)
                            {
                                int x = idx[p], y = idx[q]; if (x > y) (x, y) = (y, x);
                                ulong k = ((ulong)x << 32) | (uint)y;
                                if (accepted.Contains(k)) continue;
                                double j = Jaccard(sigs[x], sigs[y]);
                                if (j >= minJ) { accepted.Add(k); res.Add((x, y, j)); uf[Find(x)] = Find(y); }
                            }
                    }
                    else
                    {
                        for (int p = s; p < e; p++) tmpKeys[p] = Mix64((ulong)idx[p] * 0x9E3779B97F4A7C15UL + (ulong)band);
                        Array.Sort(tmpKeys, idx, s, g);
                        for (int p = s; p < e; p++)
                            for (int q = p + 1; q < Math.Min(e, p + 1 + Window); q++)
                            {
                                int x = idx[p], y = idx[q]; if (x > y) (x, y) = (y, x);
                                if (Find(x) == Find(y)) continue;
                                double j = Jaccard(sigs[x], sigs[y]);
                                if (j >= minJ) { accepted.Add(((ulong)x << 32) | (uint)y); res.Add((x, y, j)); uf[Find(x)] = Find(y); }
                            }
                    }
                }
                s = e;
            }
            progress?.Report((band + 1) / (double)Bands);
        }
        return res;
    }

    private static ulong Mix64(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL; z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>
    /// Links a set of items that all have the same content (text / entry set) with O(n) pairs: every member to a representative A,
    /// members byte-identical to A (same non-null SHA-256) to a representative B of a different byte class instead.
    /// Pairs of byte-identical files are never emitted (the engine reports those as exact duplicates).
    /// </summary>
    public static void LinkIdentical(IReadOnlyList<int> members, Func<int, string?> sha, Action<int, int> link)
    {
        if (members.Count < 2) return;
        int a = members[0]; var shaA = sha(a);
        int b = -1;
        foreach (var m in members) { var sm = sha(m); if (shaA == null || sm == null || sm != shaA) { b = m; break; } }
        if (b < 0) return;                                  // everything byte-identical
        foreach (var m in members)
        {
            if (m == a) continue;
            var sm = sha(m);
            if (shaA == null || sm == null || sm != shaA) link(a, m);
            else link(b, m);
        }
    }
}
