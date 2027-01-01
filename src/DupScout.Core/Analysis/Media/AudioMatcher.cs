using System.Collections.Concurrent;
using System.Numerics;
using DupScout.Core.Models;

namespace DupScout.Core.Analysis.Media;

/// <summary>
/// Audio matching over Haitsma-Kalker fingerprints.
///
/// Candidates (sub-quadratic): a hashed inverted index over two 24-bit sub-words of every IndexStride-th frame word
/// (bits 0-23 and 8-31; tolerant to a few flipped bits as at least one half is usually intact). Every frame of every file
/// is looked up; each hit votes for a (file, time offset) pair, and offsets with >= MinVotes consistent votes are verified.
/// Verification computes the bit error rate over the overlap at the voted offset (+-2 frames). Score = 1 - BER.
///
/// Duration: within 10% => ordinary comparison. Otherwise (or when the voted offset exceeds ~4.6 s) the pair is accepted only
/// as "Trimmed" (prefix/cut/shifted start) and still needs a verified overlap of >= 40% of the shorter fingerprint
/// (capped at ~15 s). Only the first 60 s of each file are fingerprinted, so a pair that differs only after that window,
/// or whose shared part lies beyond it, cannot be detected.
/// </summary>
public static class AudioMatcher
{
    public const double DurationTolerance = 1.10;
    public const int MinVotes = 2, ShiftFramesForTrim = 100;
    private const int LongStride = 8, ShortFrames = 400, MaxHitsPerQuery = 400_000;
    private const string Method = "audio-hk-fingerprint";

    private sealed class Entry { public required FeatureItem Item; public required AudioFeatures F; }

    public static IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct)
    {
        var list = new List<Entry>(items.Count);
        foreach (var it in items)
        {
            var f = AudioFeatures.Decode(it.Data);
            if (f != null && f.ValidCount >= AudioAnalyzer.MinValidFrames) list.Add(new Entry { Item = it, F = f });
        }
        var result = new ConcurrentBag<SimilarPair>();
        if (list.Count < 2) return Array.Empty<SimilarPair>();
        ct.ThrowIfCancellationRequested();

        var index = new WordIndex(list.Select(e => e.F).ToList());
        int done = 0;
        var opts = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };
        Parallel.For(0, list.Count, opts, () => new List<long>(1024), (q, _, hits) =>
        {
            QueryOne(list, index, q, ctx.Settings, hits, result);
            int d = Interlocked.Increment(ref done);
            if ((d & 127) == 0) ctx.Progress?.Report((double)d / list.Count);
            return hits;
        }, _ => { });
        ctx.Progress?.Report(1);
        return result.OrderBy(p => p.A).ThenBy(p => p.B).ToList();
    }

    private static void QueryOne(List<Entry> list, WordIndex index, int q, SimilaritySettings s, List<long> hits, ConcurrentBag<SimilarPair> result)
    {
        var fq = list[q].F;
        hits.Clear();
        for (int p = 0; p < fq.Words.Length && hits.Count < MaxHitsPerQuery; p++)
        {
            if (!fq.Valid[p]) continue;
            index.Lookup(fq.Words[p], q, p, hits);
        }
        if (hits.Count < MinVotes) return;
        hits.Sort();

        int i = 0;
        while (i < hits.Count)
        {
            int v = (int)(hits[i] >> 20);
            int j = i;
            while (j < hits.Count && (int)(hits[j] >> 20) == v) j++;
            // offsets (p - e, biased) of this candidate are hits[i..j), sorted; densest +-2 window
            int best = 0, bestStart = i;
            for (int a = i, b = i; a < j; a++)
            {
                while (b < j && Off(hits[b]) - Off(hits[a]) <= 4) b++;
                if (b - a > best) { best = b - a; bestStart = a; }
            }
            if (best >= MinVotes)
            {
                int center = Off(hits[bestStart]) + 2;
                var pair = Verify(list[v], list[q], center, s);
                if (pair != null) result.Add(pair);
            }
            i = j;
        }
    }

    internal static int Off(long hit) => (int)(hit & 0xFFFFF) - (1 << 19);
    internal static long Pack(int video, int offset) => ((long)video << 20) | (uint)(offset + (1 << 19));

    /// <summary>a[i] aligned with b[i+d]; returns BER and number of compared (both valid) frames plus overlap length.</summary>
    public static (double ber, int compared, int overlap) Ber(AudioFeatures a, AudioFeatures b, int d)
    {
        int lo = Math.Max(0, -d), hi = Math.Min(a.Words.Length, b.Words.Length - d);
        if (hi <= lo) return (1, 0, 0);
        long bits = 0; int n = 0;
        for (int i = lo; i < hi; i++)
        {
            if (!a.Valid[i] || !b.Valid[i + d]) continue;
            bits += BitOperations.PopCount(a.Words[i] ^ b.Words[i + d]); n++;
        }
        return (n == 0 ? 1 : (double)bits / (32L * n), n, hi - lo);
    }

    private static SimilarPair? Verify(Entry ea, Entry eb, int d0, SimilaritySettings s)
    {
        var fa = ea.Item.File; var fb = eb.Item.File;
        if (fa.Sha256 != null && fa.Sha256 == fb.Sha256) return null;

        var a = ea.F; var b = eb.F;
        int need = Math.Max(AudioAnalyzer.MinValidFrames, Math.Min((int)(0.4 * Math.Min(a.Words.Length, b.Words.Length)), 330));
        double bestBer = 1; int bestD = d0, bestN = 0;
        for (int d = d0 - 2; d <= d0 + 2; d++)
        {
            var (ber, n, _) = Ber(a, b, d);
            if (n >= need && ber < bestBer) { bestBer = ber; bestD = d; bestN = n; }
        }
        if (bestN == 0) return null;
        double score = 1 - bestBer;
        if (score < s.AudioMinSimilarity) return null;

        double da = Math.Max(1, a.DurationMs), db = Math.Max(1, b.DurationMs);
        bool trimmed = Math.Max(da, db) / Math.Min(da, db) > DurationTolerance || Math.Abs(bestD) > ShiftFramesForTrim;

        string relation;
        bool sameCodec = string.Equals(a.Codec, b.Codec, StringComparison.OrdinalIgnoreCase);
        bool brKnown = a.BitrateKbps > 0 && b.BitrateKbps > 0;
        double brDiff = brKnown ? Math.Abs(a.BitrateKbps - b.BitrateKbps) / (double)Math.Max(a.BitrateKbps, b.BitrateKbps) : 0;
        if (trimmed) relation = "Trimmed";
        else if (score >= 0.985 && sameCodec && brDiff <= 0.03 && a.TagHash != b.TagHash) relation = "Same audio, different metadata";
        else if (IsLossless(a.Codec) != IsLossless(b.Codec) || (!IsLossless(a.Codec) && brKnown && brDiff > 0.15)) relation = "Different quality";
        else relation = score < 0.9 ? "Similar" : "Re-encoded";

        long x = ea.Item.FileId, y = eb.Item.FileId;
        return x <= y ? new SimilarPair(x, y, score, relation, Method) : new SimilarPair(y, x, score, relation, Method);
    }

    internal static bool IsLossless(string codec) =>
        codec.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase) || codec is "flac" or "alac" or "wavpack" or "ape" or "tta" or "truehd" or "mlp";

    /// <summary>Open-addressing-free hashed inverted index (counting-sort CSR) over sub-words of sampled frames.</summary>
    private sealed class WordIndex
    {
        private readonly int _bits;
        private readonly int[] _start;
        private readonly uint[] _key;
        private readonly int[] _video;
        private readonly ushort[] _pos;

        public WordIndex(IReadOnlyList<AudioFeatures> files)
        {
            long total = 0;
            foreach (var f in files) total += (long)Stride(f) == 1 ? f.Words.Length * 2L : (f.Words.Length / LongStride + 1) * 2L;
            _bits = Math.Clamp(BitOperations.Log2((uint)Math.Min(total, 1 << 30)) , 8, 26);
            _start = new int[(1 << _bits) + 1];
            _key = new uint[total]; _video = new int[total]; _pos = new ushort[total];

            for (int pass = 0; pass < 2; pass++)
            {
                var cursor = pass == 0 ? null : (int[])_start.Clone();
                for (int v = 0; v < files.Count; v++)
                {
                    var f = files[v];
                    int stride = Stride(f);
                    for (int p = 0; p < f.Words.Length; p += stride)
                    {
                        if (!f.Valid[p]) continue;
                        for (int t = 0; t < 2; t++)
                        {
                            uint k = Key(f.Words[p], t);
                            int bk = Bucket(k);
                            if (pass == 0) _start[bk + 1]++;
                            else { int at = cursor![bk]++; _key[at] = k; _video[at] = v; _pos[at] = (ushort)p; }
                        }
                    }
                }
                if (pass == 0) for (int i = 0; i < _start.Length - 1; i++) _start[i + 1] += _start[i];
            }
        }

        private static int Stride(AudioFeatures f) => f.Words.Length < ShortFrames ? 1 : LongStride;
        private static uint Key(uint w, int table) => table == 0 ? (w & 0xFFFFFF) : ((w >> 8) | 0x1000000);
        private int Bucket(uint k) => (int)((k * 2654435761u) >> (32 - _bits));

        /// <summary>Adds hits of videos with ordinal &gt; q (each pair is handled from its smaller ordinal only).</summary>
        public void Lookup(uint word, int q, int p, List<long> hits)
        {
            for (int t = 0; t < 2; t++)
            {
                uint k = Key(word, t);
                int bk = Bucket(k);
                for (int i = _start[bk], e = _start[bk + 1]; i < e; i++)
                    if (_key[i] == k && _video[i] > q) hits.Add(Pack(_video[i], p - _pos[i]));
            }
        }
    }
}
