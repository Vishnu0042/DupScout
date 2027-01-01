using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DupScout.Core.Analysis.Images;
using OpenCvSharp;

namespace DupScout.Core.Compare;

public enum IntegrityStatus { Ok, Truncated, Corrupt, Unreadable, NotChecked }

/// <summary>Raw per-image measurements (one decode). Scoring happens in <see cref="QualityAssessor"/> because sharpness needs a size common to the group.</summary>
internal sealed class ImageProbeResult : IDisposable
{
    public int Width, Height; public string Format = "";
    public IntegrityStatus Integrity = IntegrityStatus.NotChecked; public string? IntegrityDetail;
    public JpegStructure Jpeg = JpegStructure.NotJpeg;
    public ExifData Exif = ExifData.Empty;
    public bool PixelsRead;
    /// <summary>Grey image, longest side &lt;= 1024 (native when smaller). Owned; disposed with the result.</summary>
    public Mat? Small;
    public double? Blockiness;          // null when the native pixel grid was not available (very large image decoded at half size)
    public double EffectiveScale = 1;   // 1 = detail up to the pixel grid; 0.5 = nothing finer than half of it (upscaled or soft)
    public bool EffectiveScaleKnown;
    public string Timing = "";
    public void Dispose() { Small?.Dispose(); Small = null; }
}

internal static class ImageProbe
{
    /// <summary>Longest side kept in <see cref="ImageProbeResult.Small"/>.</summary>
    public const int SmallSide = 1024;
    /// <summary>Above this many pixels the luma decode is taken at half size (bounded memory) and the native-grid metrics are skipped.</summary>
    public const long NativeDecodeMaxPixels = 36_000_000;

    public static ImageProbeResult Probe(string path, bool readPixels, CancellationToken ct)
    {
        var r = new ImageProbeResult();
        var hdr = WicDecoder.ReadHeader(path);
        if (hdr is not { } h || h.Width < 1 || h.Height < 1)
        {
            r.Integrity = IntegrityStatus.Unreadable; r.IntegrityDetail = "The file could not be opened as an image.";
            return r;
        }
        r.Width = h.Width; r.Height = h.Height; r.Format = h.Format;
        r.Jpeg = JpegReader.Read(path);
        r.Exif = r.Jpeg.Exif;
        if (r.Jpeg.IsJpeg && !r.Jpeg.HasEndMarker)
        {
            r.Integrity = IntegrityStatus.Truncated; r.IntegrityDetail = "JPEG end marker is missing: the file is cut short.";
        }
        else if (IsPng(path, out bool pngOk) && !pngOk)
        {
            r.Integrity = IntegrityStatus.Truncated; r.IntegrityDetail = "PNG end chunk is missing: the file is cut short.";
        }
        if (r.Exif.IsEmpty && !r.Jpeg.IsJpeg) r.Exif = ReadWicMetadata(path);
        ct.ThrowIfCancellationRequested();
        if (!readPixels) { if (r.Integrity == IntegrityStatus.NotChecked) r.IntegrityDetail = "Pixels were not decoded."; return r; }

        var swp = System.Diagnostics.Stopwatch.StartNew();
        bool native = (long)h.Width * h.Height <= NativeDecodeMaxPixels;
        BitmapSource? bmp = null;
        for (int attempt = 0; attempt < 2 && bmp == null; attempt++)       // one retry: a transient WIC/file-share failure must not brand a good file "damaged"
        {
            if (attempt > 0) { Thread.Sleep(60); ct.ThrowIfCancellationRequested(); }
            bmp = native ? WicDecoder.Load(path, _ => (0, 0), out _) : WicDecoder.Load(path, hh => (Math.Max(1, hh.Width / 2), Math.Max(1, hh.Height / 2)), out _);
        }
        if (bmp == null)
        {
            r.Integrity = IntegrityStatus.Corrupt; r.IntegrityDetail = "The image decoder failed: the file is damaged.";
            return r;
        }
        if (r.Integrity == IntegrityStatus.NotChecked) r.Integrity = IntegrityStatus.Ok;
        r.PixelsRead = true;
        double tDecode = swp.Elapsed.TotalMilliseconds;
        ct.ThrowIfCancellationRequested();

        int w = bmp.PixelWidth, hh2 = bmp.PixelHeight;
        using var gm = ToGray(bmp);
        double tGray = swp.Elapsed.TotalMilliseconds;

        if (native) r.Blockiness = Blockiness(gm);
        double tBlock = swp.Elapsed.TotalMilliseconds;
        double k = Math.Min(1.0, (double)SmallSide / Math.Max(w, hh2));
        var small = new Mat();
        if (k < 1) Cv2.Resize(gm, small, new Size(Math.Max(16, (int)Math.Round(w * k)), Math.Max(16, (int)Math.Round(hh2 * k))), 0, 0, InterpolationFlags.Area);
        else gm.CopyTo(small);
        r.Small = small;
        ct.ThrowIfCancellationRequested();

        var (eff, known) = EffectiveScale(gm);
        r.EffectiveScale = eff; r.EffectiveScaleKnown = known;
        r.Timing = $"decode {tDecode:0}, grey {tGray - tDecode:0}, blockiness {tBlock - tGray:0}, detail {swp.Elapsed.TotalMilliseconds - tBlock:0} ms";
        return r;
    }

    /// <summary>Grey Mat of a decoded bitmap, converted strip by strip (a few MB of scratch instead of a full second copy).</summary>
    static Mat ToGray(BitmapSource bmp)
    {
        int w = bmp.PixelWidth, h = bmp.PixelHeight;
        BitmapSource src = bmp.Format == PixelFormats.Gray8 ? bmp : bmp.Format == PixelFormats.Bgr32 || bmp.Format == PixelFormats.Bgra32 || bmp.Format == PixelFormats.Pbgra32
            ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgr32, null, 0);
        var gray = new Mat(h, w, MatType.CV_8UC1);
        if (src.Format == PixelFormats.Gray8)
        {
            var row = new byte[w * 64];
            for (int y = 0; y < h; y += 64)
            {
                int n = Math.Min(64, h - y);
                src.CopyPixels(new System.Windows.Int32Rect(0, y, w, n), row, w, 0);
                Marshal.Copy(row, 0, gray.Data + y * w, w * n);
            }
            return gray;
        }
        int strip = 128;
        var buf = new byte[w * 4 * strip];
        for (int y = 0; y < h; y += strip)
        {
            int n = Math.Min(strip, h - y);
            src.CopyPixels(new System.Windows.Int32Rect(0, y, w, n), buf, w * 4, 0);
            using var m4 = Mat.FromPixelData(n, w, MatType.CV_8UC4, buf);
            using var dst = new Mat(gray, new Rect(0, y, w, n));
            Cv2.CvtColor(m4, dst, ColorConversionCodes.BGRA2GRAY);
        }
        return gray;
    }

    static bool IsPng(string path, out bool endOk)
    {
        endOk = true;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 20) return false;
            var magic = new byte[8]; fs.ReadExactly(magic);
            if (!(magic[0] == 0x89 && magic[1] == 0x50 && magic[2] == 0x4E && magic[3] == 0x47)) return false;
            fs.Position = fs.Length - 12;
            var tail = new byte[12]; fs.ReadExactly(tail);
            endOk = tail[4] == 'I' && tail[5] == 'E' && tail[6] == 'N' && tail[7] == 'D';
            return true;
        }
        catch { return false; }
    }

    static ExifData ReadWicMetadata(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            if (dec.Frames[0].Metadata is not BitmapMetadata m) return ExifData.Empty;
            string? make = Clean(m.CameraManufacturer), model = Clean(m.CameraModel), date = Clean(m.DateTaken), sw = Clean(m.ApplicationName);
            return new ExifData(date, make, model, sw, null, false, null, false);
        }
        catch { return ExifData.Empty; }
    }

    static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ---- native-grid metrics ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// 8x8 block-boundary artefact score: for each axis the mean absolute step across pixel-phase p (x%8==7 -> 8) divided by the mean step at the
    /// other seven phases, best phase taken (so a crop that shifted the grid is still seen). 0 = no grid, 0.2+ = visible blocking, 0.5+ = severe.
    /// Meaningful only on the native pixel grid (resizing destroys it, which is also information: the copy was resampled).
    /// </summary>
    public static unsafe double Blockiness(Mat gm)
    {
        int w = gm.Cols, h = gm.Rows;
        if (w < 32 || h < 32) return 0;
        var col = new long[8]; var row = new long[8]; var colN = new long[8]; var rowN = new long[8];
        byte* g = (byte*)gm.Data;
        long step = gm.Step();
        for (int y = 0; y < h; y++)
        {
            byte* r0 = g + y * step;
            if (y % 3 == 0)
            {
                long c0 = 0, c1 = 0, c2 = 0, c3 = 0, c4 = 0, c5 = 0, c6 = 0, c7 = 0;
                int x = 0;
                for (; x + 8 < w; x += 8)
                {
                    c0 += Math.Abs(r0[x + 1] - r0[x]); c1 += Math.Abs(r0[x + 2] - r0[x + 1]); c2 += Math.Abs(r0[x + 3] - r0[x + 2]); c3 += Math.Abs(r0[x + 4] - r0[x + 3]);
                    c4 += Math.Abs(r0[x + 5] - r0[x + 4]); c5 += Math.Abs(r0[x + 6] - r0[x + 5]); c6 += Math.Abs(r0[x + 7] - r0[x + 6]); c7 += Math.Abs(r0[x + 8] - r0[x + 7]);
                }
                long n8 = x / 8;
                col[0] += c0; col[1] += c1; col[2] += c2; col[3] += c3; col[4] += c4; col[5] += c5; col[6] += c6; col[7] += c7;
                for (int p = 0; p < 8; p++) colN[p] += n8;
            }
            if (y < h - 1)
            {
                byte* r1 = r0 + step; long s = 0; int n = 0;
                for (int x = 0; x < w; x += 3) { s += Math.Abs(r1[x] - r0[x]); n++; }
                row[y & 7] += s; rowN[y & 7] += n;
            }
        }
        double Axis(long[] sums, long[] cnt)
        {
            var mean = new double[8];
            for (int i = 0; i < 8; i++) mean[i] = cnt[i] == 0 ? 0 : (double)sums[i] / cnt[i];
            double best = 0;
            for (int p = 0; p < 8; p++)
            {
                double others = 0; for (int q = 0; q < 8; q++) if (q != p) others += mean[q];
                others /= 7;
                if (others < 0.3) continue;      // flat image: no evidence either way
                best = Math.Max(best, mean[p] / others - 1);
            }
            return Math.Max(0, best);
        }
        return (Axis(col, colN) + Axis(row, rowN)) / 2;
    }

    static readonly double[] Fractions = { 0.3, 0.4, 0.5, 0.6, 0.7 };
    const double RatioLimit = 0.10;

    /// <summary>
    /// Effective detail scale from nine native-resolution tiles: for each candidate fraction f, shrink the tile to f of its size and enlarge it back;
    /// when the round trip hardly changes the tile (error &lt;= 10% of the error at 0.25) there was no detail finer than f of the pixel grid.
    /// 1.0 = real detail up to the grid, 0.5 = looks like a 2x upscale (or is very soft). Flat or tiny images report "unknown".
    /// </summary>
    public static (double Scale, bool Known) EffectiveScale(Mat gray) { var (s, k, _) = EffectiveScaleDetail(gray); return (s, k); }

    public static (double Scale, bool Known, double[] Ratios) EffectiveScaleDetail(Mat gray)
    {
        int w = gray.Cols, h = gray.Rows;
        int T = Math.Min(256, Math.Min(w, h) / 2 / 8 * 8);
        if (T < 96) return (1, false, Array.Empty<double>());
        var err = new double[Fractions.Length]; double errRef = 0; int used = 0;
        foreach (var (gx, gy) in new[] { (1, 1), (3, 1), (2, 2), (1, 3), (3, 3) })
            {
                int x0 = Math.Clamp(w * gx / 4 - T / 2, 0, w - T), y0 = Math.Clamp(h * gy / 4 - T / 2, 0, h - T);
                using var roi = new Mat(gray, new Rect(x0, y0, T, T));
                using var tile = new Mat(); roi.ConvertTo(tile, MatType.CV_32F);
                using var low = new Mat(); Cv2.GaussianBlur(tile, low, new Size(0, 0), 3.0);
                using var det = new Mat(); Cv2.Subtract(tile, low, det);
                Cv2.Multiply(det, det, det);
                if (Math.Sqrt(Cv2.Mean(det).Val0) < 1.5) continue;       // flat tile: nothing to measure
                double RoundTrip(double f)
                {
                    using var s = new Mat(); using var u = new Mat(); using var d = new Mat();
                    int sz = Math.Max(8, (int)Math.Round(T * f));
                    Cv2.Resize(tile, s, new Size(sz, sz), 0, 0, InterpolationFlags.Area);
                    Cv2.Resize(s, u, new Size(T, T), 0, 0, InterpolationFlags.Cubic);
                    Cv2.Subtract(tile, u, d); Cv2.Multiply(d, d, d);
                    return Cv2.Mean(d).Val0;
                }
                errRef += RoundTrip(0.25);
                for (int i = 0; i < Fractions.Length; i++) err[i] += RoundTrip(Fractions[i]);
                used++;
            }
        if (used < 2 || errRef < 1e-6) return (1, false, Array.Empty<double>());
        var ratios = err.Select(e => e / errRef).ToArray();
        for (int i = 0; i < Fractions.Length; i++)
            if (ratios[i] <= RatioLimit) return (Fractions[i], true, ratios);
        return (1, true, ratios);
    }

    /// <summary>Gradient RMS (Sobel) of a grey image scaled to <paramref name="side"/> on the longest side: sharpness comparable across resolutions.</summary>
    public static (double Sharpness, double Noise) SharpnessAt(Mat small, int side)
    {
        using var m = new Mat();
        int longest = Math.Max(small.Cols, small.Rows);
        if (longest > side)
        {
            double k = (double)side / longest;
            Cv2.Resize(small, m, new Size(Math.Max(16, (int)Math.Round(small.Cols * k)), Math.Max(16, (int)Math.Round(small.Rows * k))), 0, 0, InterpolationFlags.Area);
        }
        else small.CopyTo(m);
        using var f = new Mat(); m.ConvertTo(f, MatType.CV_32F);
        using var gx = new Mat(); using var gy = new Mat();
        Cv2.Sobel(f, gx, MatType.CV_32F, 1, 0, 3); Cv2.Sobel(f, gy, MatType.CV_32F, 0, 1, 3);
        Cv2.Multiply(gx, gx, gx); Cv2.Multiply(gy, gy, gy); Cv2.Add(gx, gy, gx);
        double sharp = Math.Sqrt(Cv2.Mean(gx).Val0) / 8.0;               // Sobel gain 8 for a unit step -> grey levels per pixel
        // Immerkaer fast noise estimate
        using var kern = Mat.FromPixelData(3, 3, MatType.CV_32FC1, new float[] { 1, -2, 1, -2, 4, -2, 1, -2, 1 });
        using var c = new Mat(); Cv2.Filter2D(f, c, MatType.CV_32F, kern);
        Cv2.Absdiff(c, Scalar.All(0), c);
        double noise = Cv2.Mean(c).Val0 * Math.Sqrt(Math.PI / 2) / 6.0;
        return (sharp, noise);
    }
}
