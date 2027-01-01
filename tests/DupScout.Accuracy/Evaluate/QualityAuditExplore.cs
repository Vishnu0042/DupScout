using DupScout.Core.Ai;
using OpenCvSharp;

namespace DupScout.Accuracy;

/// <summary>`qualityaudit explore`: candidate sharpness / exposure statistics, evaluated on the TUNE half only (the TEST half is never read here).</summary>
public static class QualityAuditExplore
{
    static double Var(Mat m) { Cv2.MeanStdDev(m, out _, out var sd); return sd.Val0 * sd.Val0; }
    static double Quantile(double[] sorted, double q) => sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)(q * (sorted.Length - 1) + 0.5), 0, sorted.Length - 1)];
    static Mat Lap(Mat g) { var l = new Mat(); Cv2.Laplacian(g, l, MatType.CV_32F); return l; }

    static double[] DirCorrected(Mat g)
    {
        using var f = new Mat(); g.ConvertTo(f, MatType.CV_32F); Cv2.MeanStdDev(g, out _, out var sd); double c = Math.Max(sd.Val0, 12), k = (50 / c) * (50 / c);
        var kerns = new[] { new float[,] { { 0, 0, 0 }, { 1, -2, 1 }, { 0, 0, 0 } }, new float[,] { { 0, 1, 0 }, { 0, -2, 0 }, { 0, 1, 0 } }, new float[,] { { 0, 0, 1 }, { 0, -2, 0 }, { 1, 0, 0 } }, new float[,] { { 1, 0, 0 }, { 0, -2, 0 }, { 0, 0, 1 } } };
        var r = new double[4];
        for (int d = 0; d < 4; d++)
        {
            using var kk = Mat.FromPixelData(3, 3, MatType.CV_32FC1, Flat(kerns[d])); using var o = new Mat(); Cv2.Filter2D(f, o, -1, kk, borderType: BorderTypes.Reflect);
            o.GetArray(out float[] a); var ab = a.Select(x => (double)Math.Abs(x)).OrderBy(x => x).ToArray(); double nv = Math.Pow(Quantile(ab, 0.5) / 0.6745, 2);
            r[d] = Math.Max(0, Var(o) - nv) * k * (20.0 / 6.0);   // x20/6: same scale as the Laplacian (a flat-spectrum picture gives equal numbers)
        }
        return r;
    }
    static double CorrectedLap(Mat g, double quant = 0.5)
    {
        using var l = Lap(g); Cv2.MeanStdDev(g, out _, out var sd); double c = Math.Max(sd.Val0, 12); l.GetArray(out float[] a); var ab = a.Select(x => (double)Math.Abs(x)).OrderBy(x => x).ToArray();
        double z = quant == 0.5 ? 0.6745 : quant == 0.25 ? 0.3186 : 0.6745; double nv = Math.Pow(Quantile(ab, quant) / z, 2); return Math.Max(0, Var(l) - nv) * (50 / c) * (50 / c);
    }
    static double L64(Mat g) { using var g64 = new Mat(); Cv2.Resize(g, g64, new Size(g.Cols / 4, g.Rows / 4), 0, 0, InterpolationFlags.Area); using var l = Lap(g64); return Var(l); }
    public static Dictionary<string, Func<Mat, double>> Candidates() => new()
    {
        ["A v1 lapvar"] = g => { using var l = Lap(g); Cv2.MeanStdDev(g, out _, out var sd); double c = Math.Max(sd.Val0, 12); return Var(l) * (50 / c) * (50 / c); },
        ["C v1 minus noise(med)"] = g => CorrectedLap(g),
        ["C25 minus noise(q25)"] = g => CorrectedLap(g, 0.25),
        ["M min4dir corrected"] = g => DirCorrected(g).Min(),
        ["M2 min axes corrected"] = g => Math.Min(DirCorrected(g)[0], DirCorrected(g)[1]),
        ["M3 mean two smallest"] = g => { var d = DirCorrected(g).OrderBy(x => x).ToArray(); return (d[0] + d[1]) / 2; },
        ["M4 geometric mean of 4"] = g => { var d = DirCorrected(g); return Math.Pow(d.Select(x => x + 1e-3).Aggregate(1.0, (p, x) => p * x), 0.25); },
        ["C gated by L64>=10"] = g => L64(g) < 10 ? 1e6 : CorrectedLap(g),
        ["M3 gated by L64>=10"] = g => { if (L64(g) < 10) return 1e6; var d = DirCorrected(g).OrderBy(x => x).ToArray(); return (d[0] + d[1]) / 2; },
    };

    /// <summary>Second derivative energy along 0, 45, 90, 135 degrees, relative to contrast (same scale idea as v1).</summary>
    static (double, double, double, double) Dirs(Mat g)
    {
        using var f = new Mat(); g.ConvertTo(f, MatType.CV_32F); Cv2.MeanStdDev(g, out _, out var sd); double c = Math.Max(sd.Val0, 12), k = (50 / c) * (50 / c);
        double E(float[,] kern) { using var kk = Mat.FromPixelData(3, 3, MatType.CV_32FC1, Flat(kern)); using var o = new Mat(); Cv2.Filter2D(f, o, -1, kk, borderType: BorderTypes.Reflect); return Var(o) * k; }
        return (E(new float[,] { { 0, 0, 0 }, { 1, -2, 1 }, { 0, 0, 0 } }), E(new float[,] { { 0, 1, 0 }, { 0, -2, 0 }, { 0, 1, 0 } }), E(new float[,] { { 0, 0, 1 }, { 0, -2, 0 }, { 1, 0, 0 } }), E(new float[,] { { 1, 0, 0 }, { 0, -2, 0 }, { 0, 0, 1 } }));
    }
    static float[] Flat(float[,] a) { var r = new float[9]; for (int y = 0; y < 3; y++) for (int x = 0; x < 3; x++) r[y * 3 + x] = a[y, x]; return r; }

    static double TileStat(Mat g, double q, Mat? contrastFrom = null)
    {
        using var l = Lap(g); Cv2.MeanStdDev(contrastFrom ?? g, out _, out var sd); double c = Math.Max(sd.Val0, 12), k = (50 / c) * (50 / c); var v = new List<double>();
        for (int y = 0; y + 64 <= g.Rows; y += 64) for (int x = 0; x + 64 <= g.Cols; x += 64) { using var t = l.SubMat(new Rect(x, y, 64, 64)); v.Add(Var(t) * k); }
        v.Sort(); return v.Count == 0 ? 0 : Quantile(v.ToArray(), q);
    }

    static double[] Pcts(Mat g)
    {
        g.GetArray(out byte[] px); var h = new int[256]; foreach (var v in px) h[v]++;
        double[] qs = { 0.01, 0.02, 0.05, 0.5, 0.95, 0.98, 0.99, 0.995 }; var r = new double[qs.Length]; int cum = 0, k = 0;
        for (int v = 0; v < 256 && k < qs.Length; v++) { cum += h[v]; while (k < qs.Length && cum >= qs[k] * px.Length) r[k++] = v; }
        return r;
    }

    /// <summary>`qualityaudit explore exposure`: histogram percentiles per family (TUNE only).</summary>
    static int Exposure()
    {
        var items = QualityAuditGen.LoadManifest().Where(i => i.Split == "TUNE").ToList();
        var P = new double[items.Count][]; var mean = new double[items.Count]; var sdv = new double[items.Count];
        Parallel.For(0, items.Count, i => { using var g = PhotoQuality.Grey256(items[i].Path); if (g == null) { P[i] = new double[8]; return; } P[i] = Pcts(g); Cv2.MeanStdDev(g, out var m, out var sd); mean[i] = m.Val0; sdv[i] = sd.Val0; });
        Console.WriteLine("family                    n  lab   mean  sd | p1  p2  p5  p50  p95  p98  p99  p99.5 (medians)   | p99 p10..p90    p1 p10..p90");
        string Q(IEnumerable<double> v, double q) { var a = v.OrderBy(x => x).ToArray(); return a.Length == 0 ? "-" : $"{a[Math.Clamp((int)(q * (a.Length - 1) + 0.5), 0, a.Length - 1)]:0}"; }
        foreach (var g in Enumerable.Range(0, items.Count).GroupBy(i => items[i].Family))
        {
            var ix = g.ToList(); var f = items[ix[0]];
            Console.WriteLine($"{g.Key,-24} {ix.Count,3}  {f.Dark}/{f.Over}  {Q(ix.Select(i => mean[i]), .5),4} {Q(ix.Select(i => sdv[i]), .5),3} | " + string.Join(" ", Enumerable.Range(0, 8).Select(k => Q(ix.Select(i => P[i][k]), .5).PadLeft(3))) + $"   | {Q(ix.Select(i => P[i][6]), .1)}..{Q(ix.Select(i => P[i][6]), .9)}   {Q(ix.Select(i => P[i][0]), .1)}..{Q(ix.Select(i => P[i][0]), .9)}");
        }
        return 0;
    }

    /// <summary>`qualityaudit explore flat`: statistics that could tell "nothing to judge" (fog, sky, white wall) from "blurred picture of a detailed scene".</summary>
    static int Flat()
    {
        var items = QualityAuditGen.LoadManifest().Where(i => i.Split == "TUNE").ToList();
        var fam = new[] { "flat-fog", "flat-sky", "flat-whitewall", "haze", "blur6", "blur4", "blur5+noise24", "blur5-jpg40", "bw-blur5", "scene-blur-1000px", "scene-blur-400px", "lfw-blur3", "dark0.18", "bw-dark", "photo-sharp", "screen-light-0-1280", "night", "lowkey" };
        Console.WriteLine("family               n |  sd(median p10..p90) | range p99-p1 | Lap64 var (median p10..p90) | gradient64 rms | Lap128 var");
        string Q(IEnumerable<double> v, double q) { var a = v.OrderBy(x => x).ToArray(); return a.Length == 0 ? "-" : $"{a[Math.Clamp((int)(q * (a.Length - 1) + 0.5), 0, a.Length - 1)]:0.0}"; }
        foreach (var f in fam)
        {
            var sel = items.Where(i => i.Family == f).ToList(); var sd = new List<double>(); var rg = new List<double>(); var l64 = new List<double>(); var gr = new List<double>(); var l128 = new List<double>();
            foreach (var it in sel)
            {
                using var g = PhotoQuality.Grey256(it.Path); if (g == null) continue; Cv2.MeanStdDev(g, out _, out var s); sd.Add(s.Val0);
                var p = Pcts(g); rg.Add(p[6] - p[0]);
                using var g64 = new Mat(); Cv2.Resize(g, g64, new Size(g.Cols / 4, g.Rows / 4), 0, 0, InterpolationFlags.Area); using var l = Lap(g64); l64.Add(Var(l));
                using var gx = new Mat(); using var gy = new Mat(); Cv2.Sobel(g64, gx, MatType.CV_32F, 1, 0); Cv2.Sobel(g64, gy, MatType.CV_32F, 0, 1); using var gm = new Mat(); Cv2.Magnitude(gx, gy, gm); gr.Add(Cv2.Mean(gm).Val0 / 8);
                using var g128 = new Mat(); Cv2.Resize(g, g128, new Size(g.Cols / 2, g.Rows / 2), 0, 0, InterpolationFlags.Area); using var l2 = Lap(g128); l128.Add(Var(l2));
            }
            Console.WriteLine($"{f,-20} {sel.Count,2} | {Q(sd, .5),6} {Q(sd, .1),6}..{Q(sd, .9),6} | {Q(rg, .5),6} | {Q(l64, .5),8} {Q(l64, .1),8}..{Q(l64, .9),8} | {Q(gr, .5),6} {Q(gr, .1)}..{Q(gr, .9)} | {Q(l128, .5),8} {Q(l128, .1)}..{Q(l128, .9)}");
        }
        return 0;
    }

    static double Pct(int[] h, int n, double q) { int cum = 0; for (int v = 0; v < 256; v++) { cum += h[v]; if (cum >= q * n) return v; } return 255; }

    /// <summary>`qualityaudit explore rules`: sweeps of percentile rules for Too dark / Over-exposed on TUNE.</summary>
    static int Rules()
    {
        var items = QualityAuditGen.LoadManifest().Where(i => i.Split == "TUNE").ToList();
        var H = new int[items.Count][]; var N = new int[items.Count];
        Parallel.For(0, items.Count, i => { using var g = PhotoQuality.Grey256(items[i].Path); var h = new int[256]; if (g != null) { g.GetArray(out byte[] px); foreach (var v in px) h[v]++; N[i] = px.Length; } H[i] = h; });
        void Sweep(string name, Func<int, bool>? extra, Func<int, double> stat, char flagLabel, bool below, double[] ts, Func<QualityAuditGen.Item, char> lab)
        {
            Console.WriteLine($"{Environment.NewLine}{name}: flagged when stat {(below ? "<" : ">")} T");
            var neg = Enumerable.Range(0, items.Count).Where(i => lab(items[i]) == 'N').ToList(); var pos = Enumerable.Range(0, items.Count).Where(i => lab(items[i]) == 'Y').ToList();
            foreach (var t in ts)
            {
                bool Fl(int i) => (below ? stat(i) < t : stat(i) > t) && (extra == null || extra(i));
                var fpFam = neg.Where(Fl).GroupBy(i => items[i].Family).Select(g => $"{g.Key} {g.Count()}");
                Console.WriteLine($"  T={t,5}: FP {neg.Count(Fl),3} of {neg.Count} ({100.0 * neg.Count(Fl) / neg.Count:0.0}%)   TPR {100.0 * pos.Count(Fl) / pos.Count:0}%   FP in: {string.Join(", ", fpFam)}");
            }
        }
        double P(int i, double q) => Pct(H[i], N[i], q);
        var ds = new double[] { 60, 70, 80, 90, 100, 110, 120, 140 };
        Sweep("Dark by p99", null, i => P(i, .99), 'D', true, ds, it => it.Dark);
        Sweep("Dark by p99.5", null, i => P(i, .995), 'D', true, ds, it => it.Dark);
        Sweep("Dark by p99.8", null, i => P(i, .998), 'D', true, ds, it => it.Dark);
        var os = new double[] { 90, 100, 110, 120, 130, 140, 150 };
        Sweep("Over by p1 (and p50>200)", i => P(i, .5) > 200, i => P(i, .01), 'O', false, os, it => it.Over);
        Sweep("Over by p2 (and p50>200)", i => P(i, .5) > 200, i => P(i, .02), 'O', false, os, it => it.Over);
        Sweep("Over by p5 (and p50>200)", i => P(i, .5) > 200, i => P(i, .05), 'O', false, os, it => it.Over);
        Sweep("Over by p5 (and p50>180)", i => P(i, .5) > 180, i => P(i, .05), 'O', false, os, it => it.Over);
        double Mode(int i) => H[i].Max() / (double)N[i];
        foreach (var lim in new[] { 0.6, 0.7, 0.8 })
        {
            var p5 = new double[] { 100, 110, 120, 130, 140 };
            Sweep($"Over by p5 (p50>200, modeShare<{lim})", i => P(i, .5) > 200 && Mode(i) < lim, i => P(i, .05), 'O', false, p5, it => it.Over);
            Sweep($"Over by p2 (p50>200, modeShare<{lim})", i => P(i, .5) > 200 && Mode(i) < lim, i => P(i, .02), 'O', false, p5, it => it.Over);
        }
        return 0;
    }

    /// <summary>Plane-fit residual sd of a 64 px copy: what is left of the picture after a plain brightness ramp (sky gradient) is removed.</summary>
    static double Residual(Mat g)
    {
        using var s64 = new Mat(); Cv2.Resize(g, s64, new Size(Math.Max(8, g.Cols / 4), Math.Max(8, g.Rows / 4)), 0, 0, InterpolationFlags.Area);
        s64.GetArray(out byte[] px); int w = s64.Cols, h = s64.Rows; double n = w * h, sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0, sz = 0, sxz = 0, syz = 0;
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { double z = px[y * w + x], xx = x - (w - 1) / 2.0, yy = y - (h - 1) / 2.0; sz += z; sxz += xx * z; syz += yy * z; sxx += xx * xx; syy += yy * yy; }
        double b = sxz / sxx, c = syz / syy, a = sz / n, ss = 0; for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { double z = px[y * w + x] - (a + b * (x - (w - 1) / 2.0) + c * (y - (h - 1) / 2.0)); ss += z * z; }
        return Math.Sqrt(ss / n);
    }

    /// <summary>`qualityaudit explore stats`: per family (TUNE) medians of the numbers behind the plain gate and the noise correction.</summary>
    static int Stats()
    {
        var items = QualityAuditGen.LoadManifest().Where(i => i.Split == "TUNE").ToList(); var fam = items.Select(i => i.Family).Distinct().ToList();
        string Q(IEnumerable<double> v, double q) { var a = v.OrderBy(x => x).ToArray(); return a.Length == 0 ? "-" : $"{a[Math.Clamp((int)(q * (a.Length - 1) + 0.5), 0, a.Length - 1)]:0.00}"; }
        Console.WriteLine("family                    n | sd256 | sd64/sd256 R | residual64 (p10 med p90) | detail L64 (p10 med p90) | sharpness now | raw sharpness (no noise subtraction)");
        foreach (var f in fam)
        {
            if (f.StartsWith("screen") || f.StartsWith("lfw") || f.StartsWith("lens")) continue;
            var sel = items.Where(i => i.Family == f).ToList(); var sd = new double[sel.Count]; var r = new double[sel.Count]; var res = new double[sel.Count]; var det = new double[sel.Count]; var now = new double[sel.Count]; var raw = new double[sel.Count];
            Parallel.For(0, sel.Count, i =>
            {
                using var g = PhotoQuality.Grey256(sel[i].Path); if (g == null) return; Cv2.MeanStdDev(g, out _, out var s); sd[i] = s.Val0;
                using var s64 = new Mat(); Cv2.Resize(g, s64, new Size(Math.Max(8, g.Cols / 4), Math.Max(8, g.Rows / 4)), 0, 0, InterpolationFlags.Area); Cv2.MeanStdDev(s64, out _, out var s2); r[i] = s2.Val0 / Math.Max(1e-6, s.Val0);
                res[i] = Residual(g); var q = PhotoQuality.Analyse(g); det[i] = q.Detail; now[i] = q.Sharpness; raw[i] = DirCorrected(g, noise: false);
            });
            Console.WriteLine($"{f,-24} {sel.Count,3} | {Q(sd, .5),5} | {Q(r, .0)} {Q(r, .1)} {Q(r, .5)} {Q(r, .9)} | {Q(res, .1)} {Q(res, .5)} {Q(res, .9)} | {Q(det, .1)} {Q(det, .5)} {Q(det, .9)} | {Q(now, .5)} | {Q(raw, .5)}");
        }
        return 0;
    }

    /// <summary>Mean of the two weakest directional energies, with or without the noise subtraction (the 5.1.1 first version), for the audit only.</summary>
    static double DirCorrected(Mat g, bool noise)
    {
        double sdv; { Cv2.MeanStdDev(g, out _, out var s); sdv = s.Val0; } double c = Math.Max(sdv, 12.0), k = (50.0 / c) * (50.0 / c) * (20.0 / 6.0);
        using var f = new Mat(); g.ConvertTo(f, MatType.CV_32F); var e = new double[4];
        var kerns = new[] { new float[] { 0, 0, 0, 1, -2, 1, 0, 0, 0 }, new float[] { 0, 1, 0, 0, -2, 0, 0, 1, 0 }, new float[] { 0, 0, 1, 0, -2, 0, 1, 0, 0 }, new float[] { 1, 0, 0, 0, -2, 0, 0, 0, 1 } };
        for (int d = 0; d < 4; d++) { using var kk = Mat.FromPixelData(3, 3, MatType.CV_32FC1, kerns[d]); using var o = new Mat(); Cv2.Filter2D(f, o, -1, kk, borderType: BorderTypes.Reflect); Cv2.MeanStdDev(o, out _, out var rs); double nv = 0; if (noise) { o.GetArray(out float[] a); var ab = a.Select(x => (double)Math.Abs(x)).OrderBy(x => x).ToArray(); nv = Math.Pow(ab[ab.Length / 2] / 0.6745, 2); } e[d] = Math.Max(0, rs.Val0 * rs.Val0 - nv) * k; }
        Array.Sort(e); return (e[0] + e[1]) / 2;
    }

    /// <summary>`qualityaudit explore noise`: share flagged Blurry per family (TUNE) for several caps on the noise that may be subtracted (inf = the first 5.1.1 version).</summary>
    static int NoiseCap(string[] a)
    {
        var items = QualityAuditGen.LoadManifest().Where(i => i.Split == "TUNE" && !i.Family.StartsWith("screen") && !i.Family.StartsWith("lens")).ToList();
        var caps = new[] { 2.0, 2.5, 3.0, 4.0, 6.0, 1000.0 }; double coarse = a.Length > 2 ? double.Parse(a[2]) : PhotoQuality.NoiseCoarseShareMin; var mats = new Mat?[items.Count]; Parallel.For(0, items.Count, i => mats[i] = PhotoQuality.Grey256(items[i].Path));
        var flagged = new bool[caps.Length][]; for (int c = 0; c < caps.Length; c++) { flagged[c] = new bool[items.Count]; int cc = c; Parallel.For(0, items.Count, i => { if (mats[i] != null) { var q = PhotoQuality.Analyse(mats[i]!, caps[cc], coarse); flagged[cc][i] = q.Blurry; } }); }
        Console.WriteLine("sigma cap (at 256 px):      " + string.Join("  ", caps.Select(c => (c >= 1000 ? "inf" : c.ToString("0.0")).PadLeft(5))));
        foreach (var g in Enumerable.Range(0, items.Count).GroupBy(i => items[i].Family))
        {
            var l = g.ToList(); Console.WriteLine($"{g.Key,-22} {items[l[0]].Blur} {l.Count,3}  " + string.Join("  ", Enumerable.Range(0, caps.Length).Select(c => $"{100.0 * l.Count(i => flagged[c][i]) / l.Count,4:0}%")));
        }
        foreach (var m in mats) m?.Dispose();
        return 0;
    }

    public static int Run(string[] a)
    {
        if (a.Length > 1 && a[1] == "noise") return NoiseCap(a);
        if (a.Length > 1 && a[1] == "stats") return Stats();
        if (a.Length > 1 && a[1] == "rules") return Rules();
        if (a.Length > 1 && a[1] == "flat") return Flat();
        if (a.Length > 1 && a[1] == "exposure") return Exposure();
        var items = QualityAuditGen.LoadManifest().Where(i => i.Split == "TUNE").ToList();       // TUNE only
        Console.WriteLine($"{items.Count} TUNE pictures");
        var mats = new Mat?[items.Count]; Parallel.For(0, items.Count, i => mats[i] = PhotoQuality.Grey256(items[i].Path));
        var cands = Candidates(); var vals = new Dictionary<string, double[]>();
        foreach (var (name, f) in cands) { var v = new double[items.Count]; Parallel.For(0, items.Count, i => v[i] = mats[i] == null ? 0 : f(mats[i]!)); vals[name] = v; }
        bool Photo(QualityAuditGen.Item it) => !it.Family.StartsWith("flat") && !it.Family.StartsWith("screen") && !it.Family.StartsWith("lens") && !it.Family.StartsWith("lfw");
        var neg = Enumerable.Range(0, items.Count).Where(i => items[i].Blur == 'N' && Photo(items[i])).ToList(); var pos = Enumerable.Range(0, items.Count).Where(i => items[i].Blur == 'Y' && Photo(items[i])).ToList();
        Console.WriteLine($"photo negatives {neg.Count}, positives {pos.Count}");
        var fams = items.Where(i => i.Blur == 'Y' && Photo(i)).Select(i => i.Family).Distinct().ToList();
        foreach (var (name, v) in vals)
        {
            var negs = neg.Select(i => v[i]).OrderBy(x => x).ToArray();
            // AUC
            double auc = 0; var ps = pos.Select(i => v[i]).ToArray(); foreach (var p in ps) { int lo = Array.BinarySearch(negs, p); if (lo < 0) lo = ~lo; auc += lo / (double)negs.Length; } auc = 1 - auc / ps.Length;
            // threshold with at most 1% of negatives below it (flagged = value < t)
            double t = negs[Math.Max(0, (int)(0.01 * negs.Length) - 1)]; t = Math.Max(t, 1e-9);
            double tpr = pos.Count(i => v[i] < t) / (double)pos.Count;
            Console.WriteLine($"\n{name,-24} AUC(blur detect) {auc:0.000}   threshold for FP<=1%: {t,9:0.0}   TPR {100 * tpr:0}%   (v1 threshold 40: FP {100.0 * neg.Count(i => v[i] < 40) / neg.Count:0.0}% TPR {100.0 * pos.Count(i => v[i] < 40) / pos.Count:0}%)");
            Console.WriteLine("   by family at that threshold: " + string.Join("  ", fams.Select(fm => $"{fm} {100.0 * pos.Where(i => items[i].Family == fm).Count(i => v[i] < t) / Math.Max(1, pos.Count(i => items[i].Family == fm)):0}%")));
            var nf = items.Where(i => i.Blur == 'N' && Photo(i)).Select(i => i.Family).Distinct();
            Console.WriteLine("   false positives by family: " + string.Join("  ", nf.Select(fm => (fm, c: neg.Where(i => items[i].Family == fm).Count(i => v[i] < t))).Where(x => x.c > 0).Select(x => $"{x.fm} {x.c}")));
            var flat = items.Select((it, i) => (it, i)).Where(x => x.it.Family.StartsWith("flat") || x.it.Family.StartsWith("screen")).GroupBy(x => x.it.Family.Split('-')[0] + "-" + (x.it.Family.StartsWith("flat") ? x.it.Family : ""));
            Console.WriteLine("   flat/graphics flagged at that threshold: " + string.Join("  ", flat.Select(g => $"{g.Key.TrimEnd('-')} {100.0 * g.Count(x => v[x.i] < t) / g.Count():0}%")));
        }
        foreach (var m in mats) m?.Dispose();
        return 0;
    }
}
