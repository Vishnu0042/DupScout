using DupScout.Core.Analysis.Images;
using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace DupScout.Core.Ai.Faces;

/// <summary>
/// Finds faces in the upright picture (YuNet, CPU) and describes each usable face with a 128-number template (SFace, CPU) after aligning it on the eyes, nose and mouth.
/// Everything runs locally; nothing is sent anywhere. Detection and description share one decode, so a photo is read once.
/// </summary>
public sealed class FaceEngine(string detectorModel, string recogniserModel) : IDisposable
{
    /// <summary>Photos are decoded so the shortest side is at most this many pixels (faces that are small in the original stay as sharp as the decode allows). 1800 (5.1; was 1200): measured on ground-truth composites, 36 px faces in a 12 MP photo are found 100 % instead of 50-88 % (docs/history/V5_1_FACES_REPORT.md).</summary>
    public const int DecodeShortSide = 1800;
    /// <summary>The detector sees at most this many pixels on the long side.</summary>
    public const int DetectLongSide = 2700;
    public const float DetectScore = 0.70f;

    [ThreadStatic] private static Dictionary<(string, int, int), FaceDetectorYN>? _dets;
    private Net? _rec; private readonly object _recLock = new();
    /// <summary>SFace preprocessing is not documented in the model card; the channel order was settled by measurement (see docs/V5_PEOPLE_REPORT.md).</summary>
    public static bool SwapRb = true;
    static readonly float[] Template = { 38.2946f, 51.6963f, 73.5318f, 51.5014f, 56.0252f, 71.7366f, 41.5493f, 92.3655f, 70.7299f, 92.2041f };

    /// <summary>Decode size for <see cref="Analyse"/>: shortest side in pixels (defaults to <see cref="DecodeShortSide"/>).</summary>
    public int Decode { get; set; } = DecodeShortSide;
    /// <summary>Also search overlapping full-resolution tiles of big pictures, so small faces in group photos are not lost to downscaling. Off unless set (see docs/history/V5_1_FACES_REPORT.md for the measurement that decides the default).</summary>
    public bool Tiling { get; set; }
    /// <summary>Longest side the whole-picture detection pass sees (default <see cref="DetectLongSide"/>).</summary>
    public int DetectSide { get; set; } = DetectLongSide;
    public const int TileSize = 1280, TileStep = 960, TileFrom = 1700;

    /// <summary>Faces of the photo, best first, or null when the picture could not be read.</summary>
    public List<FaceRecord>? Analyse(string path, bool describe = true)
    {
        var l = Preprocess.LoadUpright(path, Decode);
        if (l == null) return null;
        return AnalysePixels(l.Value.Bgra, l.Value.W, l.Value.H, describe);
    }

    /// <summary>Same as <see cref="Analyse"/> for pixels already in memory (BGRA, upright).</summary>
    public List<FaceRecord> AnalysePixels(byte[] bgra, int w, int h, bool describe = true)
    {
        var bgr = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            int a = bgra[i * 4 + 3]; byte B = bgra[i * 4], G = bgra[i * 4 + 1], R = bgra[i * 4 + 2];
            if (a != 255) { float t = a / 255f, inv = 255f * (1 - t); B = (byte)(B * t + inv); G = (byte)(G * t + inv); R = (byte)(R * t + inv); }
            bgr[i * 3] = B; bgr[i * 3 + 1] = G; bgr[i * 3 + 2] = R;
        }
        using var full = Mat.FromPixelData(h, w, MatType.CV_8UC3, bgr);
        // pass 1: the whole picture, at most DetectLongSide on the long side
        var found = new List<float[]>();
        double k = Math.Min(1.0, (double)DetectSide / Math.Max(w, h));
        using (var small = k < 1 ? full.Resize(new Size(Math.Max(1, (int)(w * k)), Math.Max(1, (int)(h * k)))) : null)
            Detect(small ?? full, 0, 0, (double)w / (small ?? full).Width, (double)h / (small ?? full).Height, found);
        // pass 2 (optional): overlapping tiles at full resolution
        if (Tiling && Math.Max(w, h) > TileFrom)
            for (int ty = 0; ; ty += TileStep)
            {
                for (int tx = 0; ; tx += TileStep)
                {
                    int x0 = Math.Min(tx, Math.Max(0, w - TileSize)), y0 = Math.Min(ty, Math.Max(0, h - TileSize));
                    int tw = Math.Min(TileSize, w - x0), th = Math.Min(TileSize, h - y0);
                    using var tile = new Mat(full, new Rect(x0, y0, tw, th));
                    Detect(tile, x0, y0, 1, 1, found);
                    if (tx + TileSize >= w) break;
                }
                if (ty + TileSize >= h) break;
            }
        var keep = new List<float[]>();                                    // non-maximum suppression across passes
        foreach (var r in found.OrderByDescending(r => r[14]))
            if (keep.All(q => Iou(q, r) < 0.4f)) keep.Add(r);
        var res = new List<FaceRecord>();
        foreach (var row in keep)
        {
            float score = row[14], bw = row[2], bh = row[3];
            if (bw < 6 || bh < 6) continue;
            float bx = row[0], by = row[1];
            var lm = new float[10]; for (int c = 0; c < 5; c++) { lm[c * 2] = row[4 + c * 2] / w; lm[c * 2 + 1] = row[5 + c * 2] / h; }
            float sharp = 0; float[]? emb = null;
            if (describe && Math.Min(bw, bh) >= FaceQuality.MinEmbedPx) (emb, sharp) = Describe(full, row);
            float x0 = Math.Clamp(bx, 0, w), y0 = Math.Clamp(by, 0, h), x1 = Math.Clamp(bx + bw, 0, w), y1 = Math.Clamp(by + bh, 0, h);
            if (x1 - x0 < 4 || y1 - y0 < 4) continue;
            res.Add(new FaceRecord(score, x0 / w, y0 / h, (x1 - x0) / w, (y1 - y0) / h, lm, Math.Min(bw, bh), sharp, emb));
        }
        return res.OrderByDescending(f => f.Score).ToList();
    }

    static float Iou(float[] a, float[] b)
    {
        float x0 = Math.Max(a[0], b[0]), y0 = Math.Max(a[1], b[1]), x1 = Math.Min(a[0] + a[2], b[0] + b[2]), y1 = Math.Min(a[1] + a[3], b[1] + b[3]);
        float i = Math.Max(0, x1 - x0) * Math.Max(0, y1 - y0), u = a[2] * a[3] + b[2] * b[3] - i; return u <= 0 ? 0 : i / u;
    }

    /// <summary>Runs the detector on <paramref name="img"/> and appends its faces as 15-number rows in the pixels of the full picture (x = offX + x * sx ...).</summary>
    private void Detect(Mat img, int offX, int offY, double sx, double sy, List<float[]> into)
    {
        // the OpenCV wrapper fixes the input size at creation; the detector is tiny (0.2 MB), so each worker thread keeps at most two, one per picture size (about 265 MB of native buffers each: the memory estimate of the people pass assumes two)
        _dets ??= new();
        if (!_dets.TryGetValue((detectorModel, img.Width, img.Height), out var det))
        {
            if (_dets.Count >= 2) { foreach (var d in _dets.Values) d.Dispose(); _dets.Clear(); }
            _dets[(detectorModel, img.Width, img.Height)] = det = FaceDetectorYN.Create(detectorModel, "", new Size(img.Width, img.Height), DetectScore, 0.3f, 5000);
        }
        using var rows = new Mat();
        det.Detect(img, rows);
        int n = rows.Rows;
        for (int r = 0; r < n; r++)
        {
            var row = new float[15]; for (int c = 0; c < 15; c++) row[c] = rows.At<float>(r, c);
            if (row[14] < DetectScore) continue;
            for (int c = 0; c < 14; c++) row[c] = (float)(row[c] * (c % 2 == 0 ? sx : sy) + (c % 2 == 0 ? offX : offY));
            row[2] = (float)(rows.At<float>(r, 2) * sx); row[3] = (float)(rows.At<float>(r, 3) * sy);     // size is not shifted
            into.Add(row);
        }
    }

    /// <summary>The 112x112 face aligned on the standard five-point template (least-squares rotation + scale + shift of the eyes, nose and mouth corners).</summary>
    public static Mat Align(Mat full, float[] row)
    {
        double mx = 0, my = 0, tx = 0, ty = 0;
        for (int i = 0; i < 5; i++) { mx += row[4 + i * 2]; my += row[5 + i * 2]; tx += Template[i * 2]; ty += Template[i * 2 + 1]; }
        mx /= 5; my /= 5; tx /= 5; ty /= 5;
        double num_re = 0, num_im = 0, den = 0;
        for (int i = 0; i < 5; i++)
        {
            double sx = row[4 + i * 2] - mx, sy = row[5 + i * 2] - my, dx = Template[i * 2] - tx, dy = Template[i * 2 + 1] - ty;
            num_re += sx * dx + sy * dy; num_im += sx * dy - sy * dx; den += sx * sx + sy * sy;
        }
        if (den < 1e-9) return new Mat();
        double a = num_re / den, b = num_im / den;
        double[] m = { a, -b, tx - (a * mx - b * my), b, a, ty - (b * mx + a * my) };
        using var M = Mat.FromPixelData(2, 3, MatType.CV_64FC1, m);
        var aligned = new Mat();
        Cv2.WarpAffine(full, aligned, M, new Size(112, 112), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
        return aligned;
    }

    private (float[]? Emb, float Sharp) Describe(Mat full, float[] row)
    {
        using var aligned = Align(full, row);
        if (aligned.Empty()) return (null, 0);
        using var blob = CvDnn.BlobFromImage(aligned, 1.0, new Size(112, 112), Scalar.All(0), SwapRb, false);
        using var feat = new Mat();
        lock (_recLock)
        {
            _rec ??= CvDnn.ReadNetFromOnnx(recogniserModel);
            _rec.SetInput(blob);
            using var o = _rec.Forward();
            o.CopyTo(feat);
        }
        if (feat.Empty() || feat.Total() != FaceBlob.Dim) return (null, 0);
        var v = new float[FaceBlob.Dim]; for (int i = 0; i < FaceBlob.Dim; i++) v[i] = feat.At<float>(0, i);
        double ss = 0; foreach (var x in v) ss += (double)x * x;
        if (!(ss > 1e-12) || !double.IsFinite(ss)) return (null, 0);
        float inv = (float)(1 / Math.Sqrt(ss)); for (int i = 0; i < v.Length; i++) v[i] *= inv;
        using var gray = new Mat(); Cv2.CvtColor(aligned, gray, ColorConversionCodes.BGR2GRAY);
        using var lap = new Mat(); Cv2.Laplacian(gray, lap, MatType.CV_32F);
        Cv2.MeanStdDev(lap, out _, out var sd);
        return (v, (float)(sd.Val0 * sd.Val0));
    }

    public void Dispose() { lock (_recLock) { _rec?.Dispose(); _rec = null; } }
}
