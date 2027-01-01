using System.Runtime.InteropServices;
using OpenCvSharp;

namespace DupScout.Core.Compare;

/// <summary>
/// Everything the compare window needs about one pair of images, as plain arrays (no WPF types).
/// "Frame" = the aligned working bitmap: the reference image at <see cref="FrameWidth"/> x <see cref="FrameHeight"/>
/// (longest side &lt;= <see cref="CompareOptions.MaxWorkSide"/>, never larger than the reference) with the other image warped into it.
/// All bitmaps are BGRA32, row-major, stride = FrameWidth*4. Rectangles are in REFERENCE NATIVE pixels; multiply by
/// <see cref="FrameScale"/> for frame pixels, or divide by <see cref="RefWidth"/>/<see cref="RefHeight"/> for 0..1 fractions.
/// Plain data: no unmanaged resources, so no Dispose; drop the reference when done (about 30 MB at the default size).
/// </summary>
public sealed class ImageComparison
{
    public string PathA { get; init; } = "";
    public string PathB { get; init; } = "";
    /// <summary>Non-null when an image could not be decoded; everything else is then empty.</summary>
    public string? Error { get; init; }

    public int WidthA { get; init; }
    public int HeightA { get; init; }
    public int WidthB { get; init; }
    public int HeightB { get; init; }
    public long SizeA { get; init; }
    public long SizeB { get; init; }
    public string FormatA { get; init; } = "";
    public string FormatB { get; init; } = "";

    /// <summary>'A' or 'B': the image whose frame everything is drawn in (the one that contains the other's content; resolution decides otherwise).</summary>
    public char Reference { get; init; } = 'A';
    public int RefWidth { get; init; }
    public int RefHeight { get; init; }
    public int FrameWidth { get; init; }
    public int FrameHeight { get; init; }
    /// <summary>Frame pixels per reference native pixel (&lt;= 1).</summary>
    public double FrameScale { get; init; } = 1;

    public DetectedTransform Transform { get; init; } = DetectedTransform.None("not compared");

    /// <summary>Reference at frame size, opaque BGRA32.</summary>
    public byte[] ReferenceBgra { get; init; } = Array.Empty<byte>();
    /// <summary>The other image warped into the frame, BGRA32; alpha = 0 where it does not cover the reference. Blend at any opacity over <see cref="ReferenceBgra"/>.</summary>
    public byte[] OtherAlignedBgra { get; init; } = Array.Empty<byte>();
    /// <summary>Frame-sized 0/255 mask of the compared overlap (covered by both images, border trimmed).</summary>
    public byte[] OverlapMask { get; init; } = Array.Empty<byte>();
    /// <summary>Share of the reference frame covered by the other image.</summary>
    public double OverlapFraction { get; init; }
    /// <summary>Share of the other image that lies inside the reference frame.</summary>
    public double OtherCoverage { get; init; }

    /// <summary>Mean SSIM (11x11 Gaussian, sigma 1.5, luma, Wang et al.) over the overlap at frame size. NaN when there is no overlap.</summary>
    public double Ssim { get; init; } = double.NaN;
    public int SsimWidth { get; init; }
    public int SsimHeight { get; init; }
    /// <summary>Per-pixel SSIM at <see cref="SsimWidth"/> x <see cref="SsimHeight"/> (frame size, or reduced to <see cref="CompareOptions.MaxSsimSide"/>); 1 = identical structure, NaN outside the overlap.</summary>
    public float[] SsimMap { get; init; } = Array.Empty<float>();
    /// <summary>Mean absolute error over the overlap, 0..255, averaged over R,G,B (no photometric correction).</summary>
    public double Mae { get; init; } = double.NaN;
    /// <summary>PSNR in dB over the overlap (99 when identical).</summary>
    public double Psnr { get; init; } = double.NaN;
    public double PhotometricGain { get; init; } = 1;
    public double PhotometricOffset { get; init; }
    public bool PhotometricCorrected { get; init; }

    /// <summary>Frame-sized per-pixel difference, 0..255 (largest channel difference after light blur and optional gain/offset correction; 0 outside the overlap).</summary>
    public byte[] DiffMap { get; init; } = Array.Empty<byte>();
    /// <summary>Analysis at <see cref="CompareOptions.DiffThreshold"/>.</summary>
    public DiffAnalysis? Diff { get; internal set; }

    public IReadOnlyList<MatchPair> Matches { get; init; } = Array.Empty<MatchPair>();
    public int TotalMatches { get; init; }
    public int InlierMatches { get; init; }

    public IReadOnlyList<EvidenceLine> Evidence { get; internal set; } = Array.Empty<EvidenceLine>();
    public MatchStrength Strength { get; internal set; } = MatchStrength.Weak;
    /// <summary>One sentence stating how strong the proof is and why (never a bare percentage).</summary>
    public string StrengthSummary { get; internal set; } = "";
    public bool ByteIdentical { get; init; }

    public double ElapsedMs { get; internal set; }
    public IReadOnlyDictionary<string, double> StageMs { get; internal set; } = new Dictionary<string, double>();

    internal CompareOptions Options { get; init; } = new();

    public bool Ok => Error == null && FrameWidth > 0;

    public string WidthHeightA => $"{WidthA}x{HeightA}";
    public string WidthHeightB => $"{WidthB}x{HeightB}";

    /// <summary>Normalises a reference-native rectangle to 0..1 of the reference image.</summary>
    public RectD Normalize(RectD r) => RefWidth <= 0 ? r : r.Scaled(1.0 / RefWidth, 1.0 / RefHeight);

    internal static ImageComparison Failed(string pathA, string pathB, string error) => new() { PathA = pathA, PathB = pathB, Error = error, Strength = MatchStrength.Weak, StrengthSummary = error };

    // ---- re-thresholding (no recomputation of alignment, SSIM or the difference map) ---------------------------------------

    /// <summary>
    /// Thresholds the stored difference map: mask, changed-region rectangles (morphological open/close, connected components, sorted by area,
    /// reference native pixels) and the changed fraction of the overlap. A few milliseconds at the default frame size.
    /// </summary>
    public DiffAnalysis Analyze(int threshold, double? minRegionFraction = null)
    {
        if (!Ok || DiffMap.Length == 0) return new DiffAnalysis(threshold, Array.Empty<byte>(), Array.Empty<ChangedRegion>(), 0);
        threshold = Math.Clamp(threshold, 1, 254);
        int w = FrameWidth, h = FrameHeight;
        using var diff = Mat.FromPixelData(h, w, MatType.CV_8UC1, DiffMap);
        using var valid = Mat.FromPixelData(h, w, MatType.CV_8UC1, OverlapMask);
        using var mask = new Mat();
        Cv2.Threshold(diff, mask, threshold, 255, ThresholdTypes.Binary);
        Cv2.BitwiseAnd(mask, valid, mask);
        long overlapPx = Cv2.CountNonZero(valid);
        long changedPx = Cv2.CountNonZero(mask);
        double changed = overlapPx == 0 ? 0 : (double)changedPx / overlapPx;

        var regions = new List<ChangedRegion>();
        if (changedPx > 0)
        {
            // regions are found on a reduced copy (longest side <= 1024): 4x fewer pixels, same rectangles within a pixel or two
            double rk = Math.Min(1.0, 1024.0 / Math.Max(w, h));
            using var sm = new Mat(); using var sd = new Mat(); using var sv = new Mat();
            if (rk < 1)
            {
                var sz = new Size(Math.Max(8, (int)Math.Round(w * rk)), Math.Max(8, (int)Math.Round(h * rk)));
                Cv2.Resize(mask, sm, sz, 0, 0, InterpolationFlags.Area); Cv2.Threshold(sm, sm, 63, 255, ThresholdTypes.Binary);
                Cv2.Resize(diff, sd, sz, 0, 0, InterpolationFlags.Area); Cv2.Resize(valid, sv, sz, 0, 0, InterpolationFlags.Nearest);
            }
            else { mask.CopyTo(sm); diff.CopyTo(sd); valid.CopyTo(sv); }
            rk = (double)sm.Cols / w;
            long sOverlap = Math.Max(1, Cv2.CountNonZero(sv));
            int close = Math.Max(3, Math.Max(sm.Cols, sm.Rows) / 80) | 1;
            using var morph = new Mat();
            using (var k3 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3))) Cv2.MorphologyEx(sm, morph, MorphTypes.Open, k3);
            using (var kc = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(close, close))) Cv2.MorphologyEx(morph, morph, MorphTypes.Close, kc);
            Cv2.BitwiseAnd(morph, sv, morph);
            using var labels = new Mat(); using var stats = new Mat(); using var cent = new Mat();
            int n = Cv2.ConnectedComponentsWithStats(morph, labels, stats, cent);
            double minPx = (minRegionFraction ?? Options.MinRegionFraction) * sOverlap;
            var raw = new List<(int X, int Y, int W, int H, int Area, int Label)>();
            for (int i = 1; i < n; i++)
            {
                int area = stats.At<int>(i, 4);
                if (area < Math.Max(minPx, 4)) continue;
                raw.Add((stats.At<int>(i, 0), stats.At<int>(i, 1), stats.At<int>(i, 2), stats.At<int>(i, 3), area, i));
            }
            raw.Sort((p, q) => q.Area.CompareTo(p.Area));
            double inv = 1.0 / (rk * FrameScale);
            foreach (var r in raw.Take(40))
            {
                using var roi = new Mat(sd, new Rect(r.X, r.Y, r.W, r.H));
                using var roiLab = new Mat(labels, new Rect(r.X, r.Y, r.W, r.H));
                using var sel = new Mat();
                Cv2.InRange(roiLab, new Scalar(r.Label), new Scalar(r.Label), sel);
                double mean = Cv2.Mean(roi, sel).Val0;
                var rect = new RectD(r.X * inv, r.Y * inv, r.W * inv, r.H * inv);
                regions.Add(new ChangedRegion(rect, (double)r.Area / sOverlap, mean, false, null));
            }
            regions = MarkWatermark(regions, changed);
        }
        return new DiffAnalysis(threshold, ToBytes(mask), regions, changed);
    }

    /// <summary>Heuristic, labelled ESTIMATE everywhere it surfaces: a compact changed region near an edge/corner while the rest of the picture agrees.</summary>
    List<ChangedRegion> MarkWatermark(List<ChangedRegion> regions, double changedFraction)
    {
        if (regions.Count == 0 || changedFraction > 0.22 || RefWidth <= 0) return regions;
        var o = new List<ChangedRegion>(regions.Count);
        int flagged = 0;
        foreach (var r in regions)
        {
            var nr = Normalize(r.Rect);
            double marginX = 0.06, marginY = 0.06;
            bool left = nr.X <= marginX, right = nr.Right >= 1 - marginX, top = nr.Y <= marginY, bottom = nr.Bottom >= 1 - marginY;
            bool compact = nr.Area <= 0.12 && nr.Width <= 0.5 && nr.Height <= 0.4;
            bool touches = left || right || top || bottom;
            if (compact && touches && flagged < 2 && r.AreaFraction >= 0.003)
            {
                flagged++;
                string v = bottom ? "bottom" : top ? "top" : "";
                string hz = right ? "right" : left ? "left" : "";
                string loc = v.Length > 0 && hz.Length > 0 ? $"{v}-{hz} corner" : v.Length > 0 ? $"{v} edge" : $"{hz} edge";
                o.Add(r with { LikelyWatermark = true, Location = loc });
            }
            else o.Add(r);
        }
        return o;
    }

    // ---- rendering helpers -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Colour-mapped difference as BGRA at frame size: transparent where there is no overlap or the difference is at the noise floor,
    /// then dark red -> red -> yellow -> white with growing difference (alpha grows too, so it can be laid over either image).
    /// <paramref name="amplify"/> multiplies the difference before colouring; <paramref name="opaque"/> makes every overlap pixel opaque.
    /// </summary>
    public byte[] RenderHeatmap(int amplify = 4, bool opaque = false)
    {
        var o = new byte[FrameWidth * FrameHeight * 4];
        if (!Ok) return o;
        for (int i = 0; i < DiffMap.Length; i++)
        {
            if (OverlapMask[i] == 0) continue;
            int d = DiffMap[i];
            int v = Math.Clamp(d * amplify, 0, 255);
            int p = i * 4;
            o[p + 2] = (byte)Math.Min(255, v * 2);                 // R
            o[p + 1] = (byte)Math.Clamp((v - 128) * 2, 0, 255);    // G
            o[p] = (byte)Math.Clamp((v - 192) * 4, 0, 255);        // B
            o[p + 3] = opaque ? (byte)255 : d <= 2 ? (byte)0 : (byte)Math.Min(255, 70 + v * 3 / 2);
        }
        return o;
    }

    /// <summary>The thresholded mask as BGRA (opaque colour where different, transparent elsewhere).</summary>
    public byte[] RenderMask(DiffAnalysis a, byte b = 40, byte g = 40, byte r = 255, byte alpha = 200)
    {
        var o = new byte[FrameWidth * FrameHeight * 4];
        for (int i = 0; i < a.Mask.Length; i++)
            if (a.Mask[i] != 0) { int p = i * 4; o[p] = b; o[p + 1] = g; o[p + 2] = r; o[p + 3] = alpha; }
        return o;
    }

    /// <summary>SSIM map as frame-sized BGRA: green = same structure ... red = different; transparent outside the overlap (reduced maps are enlarged).</summary>
    public byte[] RenderSsimMap()
    {
        var small = new byte[SsimWidth * SsimHeight * 4];
        var o = small;
        for (int i = 0; i < SsimMap.Length; i++)
        {
            float s = SsimMap[i];
            if (float.IsNaN(s)) continue;
            float bad = Math.Clamp(1 - s, 0f, 1f);
            int p = i * 4;
            o[p + 2] = (byte)Math.Min(255, (int)(bad * 2 * 255));
            o[p + 1] = (byte)Math.Min(255, (int)((1 - bad) * 2 * 255));
            o[p + 3] = (byte)(60 + 160 * bad);
        }
        if (SsimWidth == FrameWidth && SsimHeight == FrameHeight) return o;
        using var sm = Mat.FromPixelData(SsimHeight, SsimWidth, MatType.CV_8UC4, small);
        using var big = new Mat();
        Cv2.Resize(sm, big, new Size(FrameWidth, FrameHeight), 0, 0, InterpolationFlags.Linear);
        return ToBytes(big);
    }

    /// <summary>Reference with the aligned other image blended over it at <paramref name="opacity"/> (0 = reference only, 1 = other only where it covers).</summary>
    public byte[] BlendOverlay(double opacity)
    {
        opacity = Math.Clamp(opacity, 0, 1);
        var o = new byte[ReferenceBgra.Length];
        for (int i = 0; i < ReferenceBgra.Length; i += 4)
        {
            double k = opacity * (OtherAlignedBgra[i + 3] / 255.0);
            for (int c = 0; c < 3; c++) o[i + c] = (byte)(ReferenceBgra[i + c] * (1 - k) + OtherAlignedBgra[i + c] * k + 0.5);
            o[i + 3] = 255;
        }
        return o;
    }

    internal static byte[] ToBytes(Mat m)
    {
        using var c = m.Clone();
        var a = new byte[(int)(c.Total() * c.ElemSize())];
        Marshal.Copy(c.Data, a, 0, a.Length);
        return a;
    }
}
