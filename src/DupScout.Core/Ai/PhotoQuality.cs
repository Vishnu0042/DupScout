using System.Buffers.Binary;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Images;
using OpenCvSharp;

namespace DupScout.Core.Ai;

/// <summary>
/// Simple, explainable technical quality of one picture, measured once on a 256 px grey copy (so numbers are comparable across sizes). No model, nothing leaves the computer; these are measurements, not opinions,
/// and the Photos page only lists flagged pictures for the user to look at (never an action). Version 2 (5.1.1, audit in docs/history/V5_1_1_QUALITY_REPORT.md):
/// <list type="bullet">
/// <item><b>Sharpness</b>: second-derivative energy along four directions, relative to the picture's own contrast, with the sensor-noise part measured (median of the filter response) and subtracted, averaged over the two
/// weakest directions. Noise therefore cannot make a blurred picture look sharp, and straight-line (motion) blur is seen although the other direction is still crisp. Anisotropic sharp content (stripes) keeps half of its energy.</item>
/// <item><b>Detail</b>: the Laplacian energy on a 64 px copy. A fog bank, a clear sky or a white wall has none, so "little fine detail" there is the subject, not blur, and such a picture is never called Blurry.</item>
/// <item><b>Highlight</b> (99.8th percentile of brightness): a picture is "too dark" only when nothing in it is bright. Night scenes, low-key portraits and dark-mode screenshots have lights or bright text and are not.</item>
/// <item><b>Median / Shadow</b> (50th and 2nd percentile): "over-exposed" means a bright picture whose darkest part is still light grey. High-key photographs have real dark parts and are not.</item>
/// </list>
/// </summary>
public sealed record PhotoQuality(float Sharpness, float Brightness, float DarkShare, float BrightShare, float Contrast, float Shadow = 0f, float Highlight = 255f, float Median = 128f, float Detail = 1000f, float Residual = 1000f)
{
    /// <summary>Thresholds. BlurBelow is the 5.1.0 value, kept: on the TUNE half of the audit set it gives 0.1 % false flags with the new measure (docs/history/V5_1_1_QUALITY_REPORT.md).</summary>
    public const float BlurBelow = 40f, DetailMin = 10f, ResidualMin = 5f, DarkHighlightBelow = 100f, BrightMedianAtLeast = 200f, BrightShadowAtLeast = 130f;
    /// <summary>The picture has no fine detail to judge at all (fog, sky, white wall, an empty frame): not blurry, just plain.</summary>
    public bool Plain => Detail < DetailMin && Residual < ResidualMin;
    public bool Blurry => !Plain && Sharpness < BlurBelow;
    public bool Dark => Highlight < DarkHighlightBelow;
    public bool Overexposed => Median >= BrightMedianAtLeast && Shadow >= BrightShadowAtLeast;
    /// <summary>The number "blurriest first" sorts by: plain pictures have nothing to judge and go last.</summary>
    public float SharpnessForSort => Plain ? float.MaxValue : Sharpness;

    public const int Edge = 256;

    /// <summary>The picture turned upright, flattened on white and reduced (or slightly enlarged) to 256 px on the short side as 8-bit grey; null when it cannot be read. The caller disposes the Mat.</summary>
    public static Mat? Grey256(string path)
    {
        var l = Preprocess.LoadUpright(path, Edge); if (l == null) return null;
        var (bgra, w, h) = Preprocess.LimitAspect(l.Value.Item1, l.Value.Item2, l.Value.Item3);
        var grey = new byte[w * h];
        for (int i = 0; i < w * h; i++)
        {
            int a = bgra[i * 4 + 3]; float B = bgra[i * 4], G = bgra[i * 4 + 1], R = bgra[i * 4 + 2];
            if (a != 255) { float t = a / 255f, inv = 255f * (1 - t); B = B * t + inv; G = G * t + inv; R = R * t + inv; }
            grey[i] = (byte)Math.Clamp(0.114f * B + 0.587f * G + 0.299f * R + 0.5f, 0, 255);
        }
        using var src = Mat.FromPixelData(h, w, MatType.CV_8UC1, grey);
        double k = (double)Edge / Math.Min(w, h);                                       // always measured at 256 px on the short side (small pictures are enlarged a little)
        return Math.Abs(k - 1) < 0.01 ? src.Clone() : src.Resize(new Size(Math.Max(8, (int)Math.Round(w * k)), Math.Max(8, (int)Math.Round(h * k))), 0, 0, k < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
    }

    /// <summary>Measures the picture at <paramref name="path"/>; null when it cannot be read.</summary>
    public static PhotoQuality? Measure(string path)
    {
        using var g = Grey256(path); return g == null ? null : Analyse(g);
    }

    /// <summary>Standard deviation of a small picture after the best-fit brightness ramp is removed: a clear sky or a vignette is a ramp (about 2), a defocused scene keeps its blobs (tens).</summary>
    private static double PlaneResidual(Mat small)
    {
        small.GetArray(out byte[] px); int w = small.Cols, h = small.Rows; double n = w * h, sz = 0, sxz = 0, syz = 0, sxx = 0, syy = 0, cx = (w - 1) / 2.0, cy = (h - 1) / 2.0;
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { double z = px[y * w + x], xx = x - cx, yy = y - cy; sz += z; sxz += xx * z; syz += yy * z; sxx += xx * xx; syy += yy * yy; }
        double b = sxz / sxx, c = syz / syy, a = sz / n, ss = 0;
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { double z = px[y * w + x] - (a + b * (x - cx) + c * (y - cy)); ss += z * z; }
        return Math.Sqrt(ss / n);
    }

    private static readonly float[][] Kernels =
    {
        new float[] { 0, 0, 0, 1, -2, 1, 0, 0, 0 },     // horizontal
        new float[] { 0, 1, 0, 0, -2, 0, 0, 1, 0 },     // vertical
        new float[] { 0, 0, 1, 0, -2, 0, 1, 0, 0 },     // diagonal /
        new float[] { 1, 0, 0, 0, -2, 0, 0, 0, 1 },     // diagonal \
    };

    /// <summary>The measurements of an 8-bit grey picture (any size; the audit and the tests call this directly).</summary>
    public static PhotoQuality Analyse(Mat g) => Analyse(g, NoiseSigmaMax, NoiseCoarseShareMin);

    /// <summary>As <see cref="Analyse(Mat)"/> with another cap on the noise that may be subtracted (the audit sweeps it; the app always uses <see cref="NoiseSigmaMax"/>).</summary>
    public static PhotoQuality Analyse(Mat g, double noiseSigmaMax, double coarseShareMin)
    {
        // ---- tones: histogram, percentiles, shares ----
        g.GetArray(out byte[] px); var hist = new int[256]; foreach (var v in px) hist[v]++;
        int n = px.Length; double sum = 0, sum2 = 0; int dark = 0, bright = 0;
        for (int v = 0; v < 256; v++) { sum += (double)v * hist[v]; sum2 += (double)v * v * hist[v]; if (v < 16) dark += hist[v]; else if (v > 240) bright += hist[v]; }
        double mean = sum / n, sd = Math.Sqrt(Math.Max(0, sum2 / n - mean * mean));
        float Pct(double q) { int cum = 0; for (int v = 0; v < 256; v++) { cum += hist[v]; if (cum >= q * n) return v; } return 255; }
        // ---- coarse structure: a picture of a scene keeps its contrast on a 64 px copy; homogeneous texture (sand, gravel, grass, grain) does not, and there the "noise" is the detail ----
        using var s64 = new Mat(); Cv2.Resize(g, s64, new Size(Math.Max(8, g.Cols / 4), Math.Max(8, g.Rows / 4)), 0, 0, InterpolationFlags.Area);
        Cv2.MeanStdDev(s64, out _, out var sd64v); double noiseCap = sd > 1e-6 && sd64v.Val0 / sd >= coarseShareMin ? 6 * noiseSigmaMax * noiseSigmaMax : 0;
        // ---- sharpness: four directions, noise measured and removed, the two weakest averaged ----
        double c = Math.Max(sd, 12.0), k = (50.0 / c) * (50.0 / c) * (20.0 / 6.0);       // relative to contrast; x20/6 puts the numbers on the scale of the 5.1.0 Laplacian measure
        using var f = new Mat(); g.ConvertTo(f, MatType.CV_32F);
        var e = new double[4]; var resp = new Mat[4]; var nv = new double[4];
        for (int d = 0; d < 4; d++)
        {
            using var kern = Mat.FromPixelData(3, 3, MatType.CV_32FC1, Kernels[d]); resp[d] = new Mat(); Cv2.Filter2D(f, resp[d], -1, kern, borderType: BorderTypes.Reflect);
            e[d] = Math.Max(0, Response(resp[d], out nv[d], noiseCap) - nv[d]) * k;
        }
        foreach (var r in resp) r.Dispose();
        Array.Sort(e); double sharp = (e[0] + e[1]) / 2;
        // ---- detail on a 64 px copy: is there anything to judge at all ----
        using var lap = new Mat(); Cv2.Laplacian(s64, lap, MatType.CV_32F); Cv2.MeanStdDev(lap, out _, out var lsd);
        return new PhotoQuality((float)sharp, (float)mean, (float)dark / n, (float)bright / n, (float)sd, Pct(0.02), Pct(0.998), Pct(0.5), (float)(lsd.Val0 * lsd.Val0), (float)PlaneResidual(s64));
    }

    /// <summary>
    /// Variance of a second-derivative response, and the part of it that is sensor noise. The noise variance is the robust estimate (median |response| / 0.6745)^2, and it is counted ONLY when the response looks like noise,
    /// i.e. its kurtosis is Gaussian-like (2.4 to 4.5). A regular texture (grating, brick wall, text lines) has a flat, arcsine-like response (kurtosis about 1.5-2) and a real photograph's response has heavy tails (kurtosis well
    /// above 5); in both the median would be signal, and subtracting it would call a crisp picture blurry. Where the response is heavy-tailed the signal dominates anyway, so nothing is lost.
    /// </summary>
    private static double Response(Mat o, out double noiseVar, double noiseCap)
    {
        o.GetArray(out float[] a); int cnt = a.Length; double s = 0; var h = new int[1100];
        foreach (var x in a) { s += x; h[Math.Min(1099, (int)(Math.Abs(x) + 0.5f))]++; }
        double m = s / cnt, m2 = 0, m4 = 0; foreach (var x in a) { double dx = x - m, d2 = dx * dx; m2 += d2; m4 += d2 * d2; }
        m2 /= cnt; m4 /= cnt; double kurt = m2 > 1e-9 ? m4 / (m2 * m2) : 0;
        int cum = 0, med = 0; while (med < 1099 && (cum += h[med]) < cnt / 2) med++;
        noiseVar = kurt >= NoiseKurtosisMin && kurt <= NoiseKurtosisMax ? Math.Min(Math.Pow(med / 0.6745, 2), noiseCap) : 0; return m2;
    }
    public const double NoiseKurtosisMin = 2.4, NoiseKurtosisMax = 4.5;
    /// <summary>Largest sensor noise (standard deviation per pixel on the 256 px grey copy, 0-255 scale) that is ever subtracted. Real photographs reduced to 256 px carry far less; a bigger "noise" is texture (sand, gravel, grass, grain), which is the picture's detail, not noise.</summary>
    public const double NoiseSigmaMax = 6.0, NoiseCoarseShareMin = 0.90;

    public const int BlobBytes = 1 + 10 * 4;
    public static byte[] ToBlob(PhotoQuality q)
    {
        var b = new byte[BlobBytes]; b[0] = 3; int o = 1;
        foreach (var f in new[] { q.Sharpness, q.Brightness, q.DarkShare, q.BrightShare, q.Contrast, q.Shadow, q.Highlight, q.Median, q.Detail, q.Residual }) { BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o), f); o += 4; }
        return b;
    }
    /// <summary>Reads a stored measurement. Results of version 1 (5.1.0, a different measure) are not read: such a picture counts as "not measured yet" until the next analysis.</summary>
    public static PhotoQuality? FromBlob(byte[] b)
    {
        if (b.Length != BlobBytes || b[0] != 3) return null;
        float F(int i) => BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(1 + i * 4));
        return new PhotoQuality(F(0), F(1), F(2), F(3), F(4), F(5), F(6), F(7), F(8), F(9));
    }
}

/// <summary>The words the technical flags are filed under (filter values, badge texts).</summary>
public static class PhotoFlags { public const string Blurry = "Blurry", Dark = "Too dark", Over = "Over-exposed", Fine = "Marked fine", NotMeasured = "Not measured yet", Unreadable = "Cannot be measured"; }

/// <summary>Feature-cache adapter for <see cref="PhotoQuality"/> (needs no model). Version 2: new measure (4-direction noise-corrected sharpness, percentile exposure); older results are recomputed.</summary>
public sealed class QualityAnalyzer() : AiAnalyzer(AiKinds.Quality, 3)
{
    public override FeatureResult? Extract(AnalysisInput i, CancellationToken ct) { ct.ThrowIfCancellationRequested(); var q = PhotoQuality.Measure(i.File.Path); return q == null ? null : Done(PhotoQuality.ToBlob(q)); }
}
