using DupScout.Core.Ai;
using OpenCvSharp;

namespace DupScout.Accuracy;

/// <summary>
/// `qualityaudit gen [--force]` builds the labelled set (C:\dev\dupscout-v5\v511\quality); `qualityaudit report [v1|v2] [--split tune|test|both]` prints per-family flag rates and the false-positive / false-negative
/// rates against the labels the pictures were built with. v1 is the 5.1.0 algorithm (frozen copy below), v2 the current PhotoQuality.
/// </summary>
public static class QualityAuditCommand
{
    public readonly record struct Flags(bool Blur, bool Dark, bool Over);

    /// <summary>The 5.1.0 measure and thresholds, kept verbatim so the audit can show before / after on the same pictures.</summary>
    public static Flags V1(string path)
    {
        using var g = PhotoQuality.Grey256(path); if (g == null) return default;
        using var lap = new Mat(); Cv2.Laplacian(g, lap, MatType.CV_32F); Cv2.MeanStdDev(lap, out _, out var lsd); Cv2.MeanStdDev(g, out var mean, out var sd);
        int n = g.Rows * g.Cols, dark = 0, bright = 0; g.GetArray(out byte[] px); foreach (var v in px) { if (v < 16) dark++; else if (v > 240) bright++; }
        double c = Math.Max(sd.Val0, 12.0); double sharp = lsd.Val0 * lsd.Val0 * (50.0 / c) * (50.0 / c);
        return new Flags(sharp < 40, mean.Val0 < 45 || (double)dark / n > 0.65, mean.Val0 > 215 || (double)bright / n > 0.55);
    }
    public static Flags V2(string path) { var q = PhotoQuality.Measure(path); return q == null ? default : new Flags(q.Blurry, q.Dark, q.Overexposed); }

    /// <summary>`qualityaudit sweep --split tune`: false-positive / missed rate of the Blurry flag for other thresholds (photographs only: no gratings, graphics, flat subjects), and the time the measure takes.</summary>
    static int Sweep(string[] a)
    {
        string split = "tune"; for (int i = 0; i < a.Length - 1; i++) if (a[i] == "--split") split = a[i + 1].ToLowerInvariant();
        var items = QualityAuditGen.LoadManifest().Where(it => it.Split.Equals(split, StringComparison.OrdinalIgnoreCase) && !it.Family.StartsWith("flat") && !it.Family.StartsWith("screen") && !it.Family.StartsWith("lens") && !it.Family.StartsWith("lfw-orig")).ToList();
        var mats = new Mat?[items.Count]; Parallel.For(0, items.Count, i => mats[i] = PhotoQuality.Grey256(items[i].Path));
        var q = new PhotoQuality?[items.Count]; var sw = System.Diagnostics.Stopwatch.StartNew(); for (int i = 0; i < items.Count; i++) q[i] = mats[i] == null ? null : PhotoQuality.Analyse(mats[i]!); sw.Stop();
        Console.WriteLine($"Analyse (256 px grey -> numbers): {sw.Elapsed.TotalMilliseconds / items.Count:0.00} ms per picture single-threaded ({items.Count} pictures, {split.ToUpperInvariant()} half)");
        var neg = Enumerable.Range(0, items.Count).Where(i => items[i].Blur == 'N' && q[i] != null).ToList(); var pos = Enumerable.Range(0, items.Count).Where(i => items[i].Blur == 'Y' && q[i] != null).ToList();
        Console.WriteLine("threshold   false positives (labelled sharp)   missed (labelled blurry)");
        foreach (var t in new[] { 20f, 30f, 40f, 60f, 80f, 100f, 150f })
        {
            bool Fl(int i) => !q[i]!.Plain && q[i]!.Sharpness < t;
            Console.WriteLine($"  {t,5}     {neg.Count(Fl),4} of {neg.Count} = {100.0 * neg.Count(Fl) / neg.Count,5:0.0}%             {pos.Count(i => !Fl(i)),4} of {pos.Count} = {100.0 * pos.Count(i => !Fl(i)) / pos.Count,5:0.0}%");
        }
        foreach (var i in neg.Where(i => !q[i]!.Plain && q[i]!.Sharpness < 40)) Console.WriteLine($"  false positive at 40: {items[i].Family}/{items[i].Source}  sharpness {q[i]!.Sharpness:0.0}  detail {q[i]!.Detail:0}  contrast {q[i]!.Contrast:0}");
        foreach (var m in mats) m?.Dispose();
        return 0;
    }

    /// <summary>95 % interval (percent) of a rate whose observations come in clusters (all variants of one source picture): bootstrap over clusters.</summary>
    static (double Lo, double Hi) ClusterCi(List<(string Source, bool Hit)> obs)
    {
        if (obs.Count == 0) return (0, 0);
        var groups = obs.GroupBy(o => o.Source).Select(g => (n: g.Count(), hit: g.Count(o => o.Hit))).ToArray(); var rnd = new Random(12345); var rates = new double[1000];
        for (int b = 0; b < rates.Length; b++) { long n = 0, h = 0; for (int k = 0; k < groups.Length; k++) { var g = groups[rnd.Next(groups.Length)]; n += g.n; h += g.hit; } rates[b] = 100.0 * h / Math.Max(1, n); }
        Array.Sort(rates); return (rates[25], rates[974]);
    }

    public static int Run(string[] a)
    {
        if (a.Length > 0 && a[0] == "extra2") return QualityAuditGen.GenerateExtra2();
        if (a.Length > 0 && a[0] == "gen") return QualityAuditGen.Generate(a.Contains("--force"));
        if (a.Length > 0 && a[0] == "extra") return QualityAuditGen.GenerateExtra();
        if (a.Length > 0 && a[0] == "explore") return QualityAuditExplore.Run(a);
        if (a.Length > 0 && a[0] == "sweep") return Sweep(a);
        string algo = a.Skip(1).FirstOrDefault(x => x is "v1" or "v2") ?? "v2"; string split = "tune"; for (int i = 0; i < a.Length - 1; i++) if (a[i] == "--split") split = a[i + 1].ToLowerInvariant();
        bool terse = a.Contains("--terse");
        var items = QualityAuditGen.LoadManifest().Where(it => split == "both" || it.Split.Equals(split, StringComparison.OrdinalIgnoreCase)).ToList();
        Func<string, Flags> f = algo == "v1" ? V1 : V2;
        var res = new Flags[items.Count]; Parallel.For(0, items.Count, i => res[i] = f(items[i].Path));
        Console.WriteLine($"algorithm {algo}, {items.Count} pictures, split {split}");
        if (!terse)
        {
            Console.WriteLine("\nfamily                    label(B/D/O)  n(TUNE/TEST)   blurry% TUNE/TEST   dark% TUNE/TEST   over% TUNE/TEST");
            foreach (var g in items.Select((it, i) => (it, i)).GroupBy(x => x.it.Family))
            {
                var first = g.First().it; string P(Func<Flags, bool> pick, string s) { var l = g.Where(x => x.it.Split == s).ToList(); return l.Count == 0 ? "   - " : $"{100.0 * l.Count(x => pick(res[x.i])) / l.Count,4:0}%"; }
                int nt = g.Count(x => x.it.Split == "TUNE"), ne = g.Count(x => x.it.Split == "TEST");
                Console.WriteLine($"{g.Key,-24}  {first.Blur}/{first.Dark}/{first.Over}        {nt,4}/{ne,-4}      {P(x => x.Blur, "TUNE")} /{P(x => x.Blur, "TEST")}      {P(x => x.Dark, "TUNE")} /{P(x => x.Dark, "TEST")}      {P(x => x.Over, "TUNE")} /{P(x => x.Over, "TEST")}");
            }
        }
        Console.WriteLine("\nflag         half   labelled N: false positives          labelled Y: missed (false negatives)");
        foreach (var (name, pick, lab) in new (string, Func<Flags, bool>, Func<QualityAuditGen.Item, char>)[] { ("Blurry", x => x.Blur, it => it.Blur), ("Too dark", x => x.Dark, it => it.Dark), ("Over-exposed", x => x.Over, it => it.Over) })
            foreach (var s in new[] { "TUNE", "TEST" })
            {
                var ix = items.Select((it, i) => (it, i)).Where(x => x.it.Split == s).ToList(); if (ix.Count == 0) continue;
                var neg = ix.Where(x => lab(x.it) == 'N').ToList(); var pos = ix.Where(x => lab(x.it) == 'Y').ToList();
                int fp = neg.Count(x => pick(res[x.i])), fn = pos.Count(x => !pick(res[x.i]));
                var (fl, fh) = ClusterCi(neg.Select(x => (x.it.Source, pick(res[x.i]))).ToList()); var (nl, nh) = ClusterCi(pos.Select(x => (x.it.Source, !pick(res[x.i]))).ToList());
                Console.WriteLine($"{name,-12} {s,-5}  {fp,4} of {neg.Count,4} = {100.0 * fp / Math.Max(1, neg.Count),5:0.0}% (95% CI {fl:0.0}-{fh:0.0}, {neg.Select(x => x.it.Source).Distinct().Count()} sources)      {fn,4} of {pos.Count,4} = {100.0 * fn / Math.Max(1, pos.Count),5:0.0}% (95% CI {nl:0.0}-{nh:0.0}, {pos.Select(x => x.it.Source).Distinct().Count()} sources)");
            }
        Console.WriteLine("CI = cluster bootstrap over source pictures (1000 resamples): the variants of one photograph are not independent, so the effective sample is the number of sources, not of pictures.");
        return 0;
    }
}
