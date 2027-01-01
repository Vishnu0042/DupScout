namespace DupScout.Core.Analysis.Images;

/// <summary>
/// Candidate retrieval for pictures that global hashes miss (small rotations, heavy crops, partial overlaps, perspective): bit-sampling
/// locality-sensitive hashing over ORB descriptors. Each descriptor is keyed by <see cref="Bits"/> randomly chosen bits in each of
/// <see cref="Tables"/> tables (keys are hashed into 2^20 buckets and compared exactly inside a bucket); an image votes for another image once per
/// query descriptor that collides in any table. Images with enough votes are only *nominated*: the geometry decides.
/// </summary>
public sealed class OrbLsh
{
    public static int Tables = 16, Bits = 28, MaxBucket = 64, MinVotes = 4;
    /// <summary>Per-query nomination cap and background rule (4.0): with thousands of photos a random picture collides with ~100 others on common textures, which
    /// made geometric verification run for hours. Votes must stand out from this query's own background (median + <see cref="MadK"/> x MAD) and at most <see cref="TopK"/> are kept.</summary>
    public static int TopK = 48, MadK = 2;
    const int BucketBits = 20;
    private readonly int[][] _pos; private readonly int[][] _start;
    // Entries: with fewer than 2^20 pictures one uint per entry (image index << 12 | 12-bit check = 4 bytes); beyond that two arrays (index int + check ushort = 6 bytes). Same semantics either way.
    private readonly uint[][]? _packed; private readonly int[][]? _imgs; private readonly ushort[][]? _checks;
    /// <summary>Tests only: use the unpacked layout even for a small library.</summary>
    public static bool ForceWideEntries;
    private readonly byte[]?[] _sigs;
    public int Images => _sigs.Length;

    public OrbLsh(byte[]?[] signatures)
    {
        _sigs = signatures; int T = Tables, B = Bits;
        _pos = new int[T][]; _start = new int[T][];
        bool packed = signatures.Length < (1 << 20) && !ForceWideEntries;
        if (packed) _packed = new uint[T][]; else { _checks = new ushort[T][]; _imgs = new int[T][]; }
        var rnd = new Random(20261206);
        for (int t = 0; t < T; t++)
        {
            var pos = Enumerable.Range(0, 256).OrderBy(_ => rnd.Next()).Take(B).ToArray(); _pos[t] = pos;
            var count = new int[(1 << BucketBits) + 1];
            for (int i = 0; i < signatures.Length; i++)
            {
                var s = signatures[i]; if (s == null) continue;
                for (int d = 0; d + 32 <= s.Length; d += 32) count[Bucket(Key(s, d, pos)) + 1]++;
            }
            for (int k = 0; k < 1 << BucketBits; k++) count[k + 1] += count[k];
            var pk = packed ? new uint[count[^1]] : null; var checks = packed ? null : new ushort[count[^1]]; var imgs = packed ? null : new int[count[^1]]; var fill = new int[1 << BucketBits];
            for (int i = 0; i < signatures.Length; i++)
            {
                var s = signatures[i]; if (s == null) continue;
                for (int d = 0; d + 32 <= s.Length; d += 32) { uint h = Hash(Key(s, d, pos)); int b = (int)(h >> (32 - BucketBits)); int at = count[b] + fill[b]++; if (pk != null) pk[at] = ((uint)i << 12) | Check(h); else { checks![at] = Check(h); imgs![at] = i; } }
            }
            _start[t] = count; if (pk != null) _packed![t] = pk; else { _checks![t] = checks!; _imgs![t] = imgs!; }
        }
    }

    private static uint Hash(int key) => (uint)key * 2654435761u;
    private static int Bucket(int key) => (int)(Hash(key) >> (32 - BucketBits));
    /// <summary>The bits of the hash that the bucket number does not carry. The multiplier is odd, so key -> hash is a bijection on 32 bits: two keys are equal exactly when
    /// their buckets AND these low bits are equal. Storing these 12 bits (2 bytes) instead of the 28-bit key (4 bytes) therefore changes no collision, no vote and no
    /// nomination (tested against the previous implementation), and saves 2 bytes per stored descriptor key (3.2 KB per picture with 16 tables x 100 descriptors).</summary>
    private static ushort Check(uint hash) => (ushort)(hash & ((1u << (32 - BucketBits)) - 1));

    private static int Key(byte[] s, int off, int[] pos)
    {
        uint k = 0;
        for (int i = 0; i < pos.Length; i++) k = (k << 1) | (uint)((s[off + (pos[i] >> 3)] >> (pos[i] & 7)) & 1);
        return (int)k;
    }

    /// <summary>Second, direct gate (4.0): descriptors of A that have a clearly best partner in B (Hamming <= 64, best < 0.8 x second best).
    /// Costs ~30 microseconds for two 100-descriptor signatures, so it can be applied to every LSH nomination before the expensive decode + RANSAC.</summary>
    public static int SigGate = 6, VerifyCap = 16;
    public static int SigMatches(byte[] a, byte[] b)
    {
        int na = a.Length / 32, nb = b.Length / 32, good = 0;
        if (na == 0 || nb < 2) return 0;
        var ua = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(a.AsSpan(0, na * 32));
        var ub = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(b.AsSpan(0, nb * 32));
        for (int i = 0; i < na; i++)
        {
            int best = 999, second = 999; ulong a0 = ua[i * 4], a1 = ua[i * 4 + 1], a2 = ua[i * 4 + 2], a3 = ua[i * 4 + 3];
            for (int j = 0; j < nb; j++)
            {
                int d = System.Numerics.BitOperations.PopCount(a0 ^ ub[j * 4]) + System.Numerics.BitOperations.PopCount(a1 ^ ub[j * 4 + 1])
                      + System.Numerics.BitOperations.PopCount(a2 ^ ub[j * 4 + 2]) + System.Numerics.BitOperations.PopCount(a3 ^ ub[j * 4 + 3]);
                if (d < best) { second = best; best = d; } else if (d < second) second = d;
            }
            if (best <= 64 && best < 0.8 * second) good++;
        }
        return good;
    }

    /// <summary>Per-thread working memory for queries.</summary>
    public sealed class Scratch
    {
        public readonly int[] Votes; public readonly int[] Last; public readonly List<int> Touched = new();
        public Scratch(int n) { Votes = new int[n]; Last = new int[n]; Array.Fill(Last, -1); }
    }

    /// <summary>Counts descriptor collisions of <paramref name="self"/> with every other image into <paramref name="sc"/> (Votes / Touched).</summary>
    private void Collect(int self, Scratch sc, byte[]? query = null)
    {
        foreach (int i in sc.Touched) { sc.Votes[i] = 0; sc.Last[i] = -1; }
        sc.Touched.Clear();
        var s = query ?? _sigs[self]; if (s == null) return;
        int nd = s.Length / 32;
        for (int d = 0; d < nd; d++)
            for (int t = 0; t < _pos.Length; t++)
            {
                uint h = Hash(Key(s, d * 32, _pos[t])); int b = (int)(h >> (32 - BucketBits)); ushort chk = Check(h);
                int a = _start[t][b], e1 = _start[t][b + 1];
                if (e1 - a > MaxBucket) continue;                      // a bucket this full is a common texture (sky, wall), not evidence
                for (int e = a; e < e1; e++)
                {
                    int j;
                    if (_packed != null) { uint v = _packed[t][e]; if ((ushort)(v & 0xFFF) != chk) continue; j = (int)(v >> 12); }
                    else { if (_checks![t][e] != chk) continue; j = _imgs![t][e]; }
                    if (j == self || sc.Last[j] == d) continue;
                    sc.Last[j] = d;
                    if (sc.Votes[j]++ == 0) sc.Touched.Add(j);
                }
            }
    }

    /// <summary>Diagnostics: every image that shares at least one descriptor collision with <paramref name="self"/>, with its vote count.</summary>
    public List<(int Image, int Votes)> RawVotes(int self, Scratch sc) { Collect(self, sc); return sc.Touched.Select(j => (j, sc.Votes[j])).ToList(); }

    /// <summary>Images (other than <paramref name="self"/>) that share at least <see cref="MinVotes"/> descriptor collisions with image <paramref name="self"/>
    /// and stand out from the background of chance collisions (see <see cref="TopK"/>).</summary>
    public void Query(int self, Scratch sc, List<int> result, byte[]? query = null)
    {
        result.Clear(); Collect(self, sc, query);
        int floor = MinVotes;
        if (sc.Touched.Count > 12)
        {
            var v = new int[sc.Touched.Count]; for (int i = 0; i < v.Length; i++) v[i] = sc.Votes[sc.Touched[i]];
            Array.Sort(v); int med = v[v.Length / 2];
            var dev = new int[v.Length]; for (int i = 0; i < v.Length; i++) dev[i] = Math.Abs(v[i] - med);
            Array.Sort(dev); int mad = Math.Max(1, dev[dev.Length / 2]);
            floor = Math.Max(floor, med + MadK * mad);
        }
        foreach (int j in sc.Touched) if (sc.Votes[j] >= floor) result.Add(j);
        if (result.Count > TopK) { result.Sort((a, b) => sc.Votes[b].CompareTo(sc.Votes[a])); result.RemoveRange(TopK, result.Count - TopK); }
    }
}
