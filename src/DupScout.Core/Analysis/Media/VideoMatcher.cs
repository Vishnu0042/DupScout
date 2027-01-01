using System.Numerics;
using DupScout.Core.Models;

namespace DupScout.Core.Analysis.Media;

/// <summary>
/// Video matching over sampled-frame hashes.
///
/// Candidates. Same-length clips (duration ratio &lt;= 1.03): sliding window over the duration-sorted list with a 3-anchor
/// early reject; near-linear for realistic duration spreads (windows of more than MaxWindow=3000 clips are narrowed, the rest left to the LSH path
/// so the worst case stays bounded). Trim candidates (any duration): each usable frame contributes up to 10 bit-bands
/// (5 of pHash, 5 of dHash; a band takes part only when all its bits are "strong", i.e. stable) to a direct-addressed
/// counting-sort index (10 x 8192 buckets). Each video queries 4 anchor frames (~1/8,3/8,5/8,7/8) against the frames of all
/// videos at ANY position; a pair needs >= 2 band hits. Oversized buckets (> BucketCap) are skipped. This LSH recall is
/// weaker on low-contrast content (few stable bits), which is one more reason trim detection is best-effort.
///
/// Verification: two frames "agree" when, over the bits that are strong in both, the pHash Hamming distance is &lt;= 25% (about
/// 15 of 63) and the dHash distance &lt;= 20% (about 12 of 64); a hash with fewer than 12 shared strong bits is not informative
/// and at least one must be. Flat/black frames are ignored (they carry no signal).
///  - Same-length path (duration ratio &lt;= 1.03): frames paired by relative position; needs score &gt;= VideoMinSimilarity.
///  - Trim path (longer is &gt; 1.03x and the shorter is &gt;= 10% of it): the shorter clip's samples are slid over the longer
///    one at every plausible real-time offset, pairing each with the nearest sample of the longer clip. Samples are spaced
///    duration/12 apart, so a trimmed copy rarely lands on the same instants: trim detection is best-effort, works best on
///    slowly changing content, and uses a threshold relaxed by TrimSlack (never below 0.5).
/// Score is the fraction of comparable sampled frames that agree: a frame-sample agreement ratio, NOT a probability.
/// </summary>
public static class VideoMatcher
{
    public const double MaxPFraction = 0.25, MaxDFraction = 0.20;
    public const double SameLengthRatio = 1.03, TrimSlack = 0.15, MinTrimFraction = 0.10;
    private const int BandsPerHash = 5, BucketBits = 13, BucketCap = 5000, MinVotes = 2, MinInformativeBits = 12, MaxWindow = 3000;
    private static readonly int[] BandShift = { 0, 13, 26, 39, 51 };
    private static readonly int[] PWidth = { 13, 13, 13, 12, 12 };   // 63 bits
    private static readonly int[] DWidth = { 13, 13, 13, 12, 13 };   // 64 bits
    private const string Method = "video-frames-phash+dhash";

    private sealed class Entry
    {
        public required FeatureItem Item; public required VideoFeatures F;
        public VideoFrame[] Anchors { get; init; } = Array.Empty<VideoFrame>();   // frames at ~1/4, 1/2, 3/4
    }

    /// <summary>Writes the bucket ids of the frame's fully-strong bands; returns how many.</summary>
    private static int Buckets(in VideoFrame f, Span<int> outIds)
    {
        int n = 0;
        for (int b = 0; b < BandsPerHash; b++)
        {
            ulong mp = ((1UL << PWidth[b]) - 1) << BandShift[b];
            if ((f.PM & mp) == mp) outIds[n++] = (b << BucketBits) | (int)((f.P >> BandShift[b]) & ((1UL << PWidth[b]) - 1));
            ulong md = ((1UL << DWidth[b]) - 1) << BandShift[b];
            if ((f.DM & md) == md) outIds[n++] = ((BandsPerHash + b) << BucketBits) | (int)((f.D >> BandShift[b]) & ((1UL << DWidth[b]) - 1));
        }
        return n;
    }

    public static IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct)
    {
        var list = new List<Entry>(items.Count);
        foreach (var it in items)
        {
            var f = VideoFeatures.Decode(it.Data);
            if (f != null && f.UsableCount >= VideoAnalyzer.MinUsableFrames) list.Add(new Entry { Item = it, F = f, Anchors = new[] { f.Frames[f.Frames.Length / 4], f.Frames[f.Frames.Length / 2], f.Frames[f.Frames.Length * 3 / 4] } });
        }
        var result = new List<SimilarPair>();
        if (list.Count < 2) return result;
        list.Sort((x, y) => x.F.DurationMs.CompareTo(y.F.DurationMs));

        // Path 1 (same length): sliding window over the duration-sorted list, ratio <= SameLengthRatio, with a 3-anchor early
        // reject. Near-linear for realistic duration spreads. A window holding more than MaxWindow clips (thousands of files
        // sharing one length) is narrowed (3% -> 1% -> 0.3% -> 0.1% -> equal); pairs outside the narrowed window rely on the
        // LSH path below. cover[i] is the ratio up to which pairs (i, j>i) were brute-forced.
        var s = ctx.Settings;
        var cover = new double[list.Count];
        var dur = list.Select(e => (double)Math.Max(1u, e.F.DurationMs)).ToArray();
        for (int i = 0; i < list.Count; i++)
        {
            if ((i & 255) == 0) { ct.ThrowIfCancellationRequested(); ctx.Progress?.Report(0.5 * i / list.Count); }
            int hi = 0;
            foreach (var r in WindowRatios)
            {
                hi = UpperBound(dur, i + 1, dur[i] * r);
                if (hi - i - 1 <= MaxWindow) { cover[i] = r; break; }
            }
            if (cover[i] == 0) { cover[i] = 0.999; hi = i + 1; }   // >3000 clips with an identical duration: LSH only
            var ai = list[i].Anchors;
            for (int j = i + 1; j < hi; j++)
            {
                if (QuickReject(ai, list[j].Anchors)) continue;
                var pair = Verify(list[i], list[j], s);
                if (pair != null) result.Add(pair);
            }
        }

        // Path 2 (trim candidates): LSH over frame-hash bands, any duration; pairs already covered above are skipped.

        // counting-sort index: bucket -> video ordinals
        int nb = (2 * BandsPerHash) << BucketBits;
        var start = new int[nb + 1];
        Span<int> ids = stackalloc int[2 * BandsPerHash];
        foreach (var e in list)
            foreach (var fr in e.F.Frames)
                if (fr.Usable) { int c = Buckets(fr, ids); for (int i = 0; i < c; i++) start[ids[i] + 1]++; }
        for (int i = 0; i < nb; i++) start[i + 1] += start[i];
        var pos = (int[])start.Clone();
        var post = new int[start[nb]];
        for (int v = 0; v < list.Count; v++)
            foreach (var fr in list[v].F.Frames)
                if (fr.Usable) { int c = Buckets(fr, ids); for (int i = 0; i < c; i++) post[pos[ids[i]]++] = v; }

        var stamp = new int[list.Count];
        Array.Fill(stamp, -1);
        var votes = new int[list.Count];
        var touched = new List<int>();
        var seen = new HashSet<long>();

        for (int q = 0; q < list.Count; q++)
        {
            if ((q & 255) == 0) { ct.ThrowIfCancellationRequested(); ctx.Progress?.Report(0.5 + 0.5 * q / list.Count); }
            touched.Clear();
            var fq = list[q].F.Frames;
            for (int a = 1; a < 8; a += 2)
            {
                int idx = fq.Length * a / 8;
                if (!fq[idx].Usable) idx = idx + 1 < fq.Length && fq[idx + 1].Usable ? idx + 1 : idx - 1 >= 0 && fq[idx - 1].Usable ? idx - 1 : -1;
                if (idx < 0) continue;
                int c = Buckets(fq[idx], ids);
                for (int bi = 0; bi < c; bi++)
                {
                    int bk = ids[bi];
                    int lo = start[bk], hi = start[bk + 1];
                    if (hi - lo > BucketCap) continue;
                    for (int k = lo; k < hi; k++)
                    {
                        int v = post[k];
                        if (v == q) continue;
                        if (stamp[v] != q) { stamp[v] = q; votes[v] = 0; touched.Add(v); }
                        votes[v]++;
                    }
                }
            }
            foreach (var v in touched)
            {
                if (votes[v] < MinVotes) continue;
                if (dur[Math.Max(q, v)] <= dur[Math.Min(q, v)] * cover[Math.Min(q, v)]) continue;   // already brute-forced in path 1
                long key = ((long)Math.Min(q, v) << 32) | (uint)Math.Max(q, v);
                if (!seen.Add(key)) continue;
                var pair = Verify(list[q], list[v], s);
                if (pair != null) result.Add(pair);
            }
        }
        ctx.Progress?.Report(1);
        return result;
    }

    private static readonly double[] WindowRatios = { SameLengthRatio, 1.01, 1.003, 1.001, 1.0 };

    /// <summary>First index in [from, d.Length) whose value exceeds limit (d is sorted ascending).</summary>
    private static int UpperBound(double[] d, int from, double limit)
    {
        int lo = from, hi = d.Length;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (d[mid] <= limit) lo = mid + 1; else hi = mid; }
        return lo;
    }

    /// <summary>Cheap rejection for same-length pairs: three anchor frames, no agreement at all => not the same clip.</summary>
    private static bool QuickReject(VideoFrame[] a, VideoFrame[] b)
    {
        int cmp = 0;
        for (int k = 0; k < 3; k++)
        {
            ref readonly var fa = ref a[k]; ref readonly var fb = ref b[k];
            if (!fa.Usable || !fb.Usable) continue;
            if (FrameAgrees(fa, fb)) return false;
            cmp++;
        }
        return cmp >= 2;
    }

    /// <summary>True when the two frames show the same picture (masked Hamming on both hashes).</summary>
    public static bool FrameAgrees(in VideoFrame a, in VideoFrame b)
    {
        if (!a.Usable || !b.Usable) return false;
        ulong pm = a.PM & b.PM, dm = a.DM & b.DM;
        int pc = BitOperations.PopCount(pm), dc = BitOperations.PopCount(dm);
        bool pInfo = pc >= MinInformativeBits, dInfo = dc >= MinInformativeBits;
        if (!pInfo && !dInfo) return false;
        if (pInfo && BitOperations.PopCount((a.P ^ b.P) & pm) > (int)(MaxPFraction * pc)) return false;
        if (dInfo && BitOperations.PopCount((a.D ^ b.D) & dm) > (int)(MaxDFraction * dc)) return false;
        return true;
    }

    private static SimilarPair? Verify(Entry x, Entry y, SimilaritySettings s)
    {
        var fa = x.Item.File; var fb = y.Item.File;
        if (fa.Sha256 != null && fa.Sha256 == fb.Sha256) return null;   // exact duplicates belong to the engine

        var (sh, lg) = x.F.DurationMs <= y.F.DurationMs ? (x, y) : (y, x);   // sh = shorter clip
        double ratio = (double)lg.F.DurationMs / Math.Max(1u, sh.F.DurationMs);

        double score; bool trimmed = false; int comparable;
        if (ratio <= SameLengthRatio)
        {
            (score, comparable) = AlignRelative(sh.F, lg.F);
            if (comparable < VideoAnalyzer.MinUsableFrames || score < s.VideoMinSimilarity) return null;
        }
        else
        {
            if (sh.F.DurationMs < MinTrimFraction * lg.F.DurationMs) return null;
            (score, comparable) = AlignShifted(sh.F, lg.F);
            if (comparable < VideoAnalyzer.MinUsableFrames || score < Math.Max(0.5, s.VideoMinSimilarity - TrimSlack)) return null;
            trimmed = true;
        }

        string relation;
        long durDiff = Math.Abs((long)lg.F.DurationMs - sh.F.DurationMs);
        if (trimmed || durDiff > Math.Max(500, lg.F.DurationMs / 100)) relation = "Trimmed/edited";
        else if (x.F.Width != y.F.Width || x.F.Height != y.F.Height) relation = "Resized";
        else relation = score >= 0.9 ? "Re-encoded" : "Similar";

        long a = x.Item.FileId, b = y.Item.FileId;
        return a <= b ? new SimilarPair(a, b, score, relation, Method) : new SimilarPair(b, a, score, relation, Method);
    }

    /// <summary>Pair frames by relative position (clips of ~equal length).</summary>
    private static (double score, int comparable) AlignRelative(VideoFeatures s, VideoFeatures l)
    {
        int cmp = 0, ok = 0;
        for (int i = 0; i < s.Frames.Length; i++)
        {
            int j = Math.Clamp((int)Math.Round((i + 0.5) / s.Frames.Length * l.Frames.Length - 0.5), 0, l.Frames.Length - 1);
            if (!s.Frames[i].Usable || !l.Frames[j].Usable) continue;
            cmp++;
            if (FrameAgrees(s.Frames[i], l.Frames[j])) ok++;
        }
        return (cmp == 0 ? 0 : (double)ok / cmp, cmp);
    }

    /// <summary>Best real-time shift of the short clip inside the long one (nearest-sample pairing).</summary>
    private static (double score, int comparable) AlignShifted(VideoFeatures s, VideoFeatures l)
    {
        double ds = s.DurationMs, dl = l.DurationMs, spacingL = dl / l.Frames.Length;
        double bestScore = 0; int bestCmp = 0;
        double maxShift = dl - ds + spacingL / 2;
        for (int i0 = 0; i0 < s.Frames.Length; i0++)
        {
            if (!s.Frames[i0].Usable) continue;
            double ts0 = (i0 + 0.5) / s.Frames.Length * ds;
            for (int j0 = 0; j0 < l.Frames.Length; j0++)
            {
                double shift = (j0 + 0.5) / l.Frames.Length * dl - ts0;
                if (shift < -spacingL / 2 || shift > maxShift) continue;
                int cmp = 0, ok = 0;
                for (int i = 0; i < s.Frames.Length; i++)
                {
                    if (!s.Frames[i].Usable) continue;
                    double t = (i + 0.5) / s.Frames.Length * ds + shift;
                    if (t < 0 || t > dl) continue;
                    int j = Math.Clamp((int)Math.Round(t / dl * l.Frames.Length - 0.5), 0, l.Frames.Length - 1);
                    if (!l.Frames[j].Usable) continue;
                    cmp++;
                    if (FrameAgrees(s.Frames[i], l.Frames[j])) ok++;
                }
                if (cmp < VideoAnalyzer.MinUsableFrames) continue;
                double sc = (double)ok / cmp;
                if (sc > bestScore || (sc == bestScore && cmp > bestCmp)) { bestScore = sc; bestCmp = cmp; }
            }
        }
        return (bestScore, bestCmp);
    }
}
