using System.Numerics;

namespace DupScout.Core.Analysis.Images;

/// <summary>
/// Exact radius-search index over 64-bit hashes under Hamming distance (multi-index hashing with substitutions).
/// The 64 bits are split into c chunks (4..16 bits wide each). If two hashes differ in at most r bits, then by pigeonhole
/// some chunk differs in at most e = floor(r/c) bits, so a query probes, per chunk, every bucket within e bit flips and
/// verifies the few candidates with a popcount; c is picked by a small cost model.
/// Chosen over a BK-tree: with r ~ 8 of 64 bits a BK-tree visits most nodes (distances of unrelated hashes concentrate at
/// 32 +- 4), i.e. a linear scan with pointer chasing (measured 180x slower on 20k hashes, see tests).
/// </summary>
public sealed class HammingIndex
{
    private readonly ulong[] _h;
    private readonly int _c, _e, _maxRadius;
    private readonly int[] _shift;
    private readonly ulong[] _mask;
    private readonly int[][] _start, _items, _deltas;   // per chunk: bucket offsets, item ids, bit-flip patterns to probe

    public int Count => _h.Length;

    public HammingIndex(ulong[] hashes, int maxRadius)
    {
        _h = hashes; _maxRadius = Math.Clamp(maxRadius, 0, 63);
        ChooseLayout(hashes.Length, _maxRadius, out _c, out _e);
        _shift = new int[_c]; _mask = new ulong[_c]; _start = new int[_c][]; _items = new int[_c][]; _deltas = new int[_c][];
        var deltaCache = new Dictionary<int, int[]>();
        for (int c = 0; c < _c; c++)
        {
            int lo = 64 * c / _c, hi = 64 * (c + 1) / _c, bits = hi - lo;
            _shift[c] = lo; _mask[c] = (1UL << bits) - 1;
            if (!deltaCache.TryGetValue(bits, out var d)) deltaCache[bits] = d = Deltas(bits, _e);
            _deltas[c] = d;
            var start = new int[(1 << bits) + 1];
            foreach (var h in hashes) start[(int)((h >> lo) & _mask[c]) + 1]++;
            for (int i = 1; i < start.Length; i++) start[i] += start[i - 1];
            var fill = (int[])start.Clone();
            var items = new int[hashes.Length];
            for (int i = 0; i < hashes.Length; i++) items[fill[(int)((hashes[i] >> lo) & _mask[c])]++] = i;
            _start[c] = start; _items[c] = items;
        }
    }

    private static void ChooseLayout(int n, int r, out int chunks, out int errors)
    {
        chunks = 4; errors = r / 4; double best = double.MaxValue;
        for (int c = 4; c <= 16; c++)
        {
            int e = r / c, bits = 64 / c;
            double variants = 0, term = 1;   // sum_{k<=e} C(bits,k)
            for (int k = 0; k <= e; k++) { variants += term; term = term * (bits - k) / (k + 1); }
            double lookups = c * variants, cost = lookups * 20 + lookups * n / Math.Pow(2, bits);
            if (cost < best) { best = cost; chunks = c; errors = e; }
        }
    }

    private static int[] Deltas(int bits, int maxFlips)
    {
        var list = new List<int> { 0 };
        void Rec(int from, int val, int left)
        {
            if (left == 0) return;
            for (int b = from; b < bits; b++) { int v = val | (1 << b); list.Add(v); Rec(b + 1, v, left - 1); }
        }
        Rec(0, 0, Math.Min(maxFlips, bits));
        return list.ToArray();
    }

    /// <summary>Appends the position of every indexed hash within <paramref name="radius"/> of <paramref name="q"/> (each once).</summary>
    public void Query(ulong q, int radius, List<int> hits)
    {
        if (radius > _maxRadius) throw new ArgumentOutOfRangeException(nameof(radius));
        for (int c = 0; c < _c; c++)
        {
            int key = (int)((q >> _shift[c]) & _mask[c]);
            var items = _items[c]; var start = _start[c];
            foreach (int delta in _deltas[c])
            {
                int k = key ^ delta;
                for (int p = start[k], end = start[k + 1]; p < end; p++)
                {
                    int id = items[p];
                    ulong x = _h[id] ^ q;
                    if (BitOperations.PopCount(x) > radius) continue;
                    bool seen = false;   // report only from the first chunk whose difference is within e bits
                    for (int c2 = 0; c2 < c && !seen; c2++) seen = BitOperations.PopCount((x >> _shift[c2]) & _mask[c2]) <= _e;
                    if (!seen) hits.Add(id);
                }
            }
        }
    }
}
