using System.Diagnostics;
using DupScout.Core.Ai.Faces;
using OpenCvSharp;

namespace DupScout.Accuracy;

/// <summary>
/// Controlled "difficult photo" test with GROUND TRUTH: real LFW faces (the TEST identities) are pasted at known sizes onto big real background photos (Commons landscapes without faces),
/// then degraded (blur, low resolution, darkness, occlusion, in-plane rotation, JPEG, noise). Recall is the share of pasted faces found (IoU >= 0.4); false detections are boxes on no pasted face;
/// identity survival is how the degraded face's template compares with the clean template of the same person versus the other people on the canvas.
/// This is a SYNTHETIC composite: it measures size and degradation robustness, not natural group-photo statistics (no labelled natural group photos are available offline).
///   facedifficult [--canvases N] [--configs a,b,c]
/// </summary>
public static class FaceDifficultCommand
{
    static string Arg(string[] a, string n, string d) { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; }
    sealed record Tile(string Path, Mat Img, Rect Face, float[] Emb);
    static readonly int[] Sizes = { 24, 36, 48, 72, 110, 170 };
    static readonly string[] Conditions = { "clean", "blur", "lowres", "dark", "occluded", "roll35", "jpeg25", "noise" };

    public static int Run(string[] a)
    {
        var lfw = Arg(a, "--lfw", @"C:\dev\dupscout-v5\faces\lfw"); var models = Arg(a, "--models", @"C:\dev\dupscout-v5\models");
        var bgDir = Arg(a, "--bg", @"C:\dev\dupscout-testdata\sources\images\commons-mixed\landscape"); int canvases = int.Parse(Arg(a, "--canvases", "10"));
        var configs = Arg(a, "--configs", "current,tiled").Split(',');
        FaceBlob.Encrypt = false; Cv2.SetNumThreads(4);
        var det = Directory.GetFiles(models, "face_detection_yunet*.onnx", SearchOption.AllDirectories).First(); var rec = Directory.GetFiles(models, "face_recognition_sface*.onnx", SearchOption.AllDirectories).First();
        using var ref_ = new FaceEngine(det, rec);
        // tiles: first photo of 60 TEST identities (same split rule as faceeval), face box and template measured on the clean tile
        var tiles = new List<Tile>(); var rnd = new Random(11);
        foreach (var dir in Directory.GetDirectories(lfw).OrderBy(d => d, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir); uint h = 2166136261; foreach (var ch in name) h = (h ^ ch) * 16777619; if ((int)(h % 2) != 1) continue;
            var f = Directory.GetFiles(dir, "*.jpg").OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault(); if (f == null || Directory.GetFiles(dir, "*.jpg").Length < 3) continue;
            var fr = ref_.Analyse(f); if (fr == null || fr.Count == 0 || fr[0].Embedding == null || fr[0].Score < 0.9f) continue;
            var img = Cv2.ImRead(f); var bx = fr[0].Box;
            tiles.Add(new Tile(f, img, new Rect((int)(bx.X * img.Width), (int)(bx.Y * img.Height), (int)(bx.W * img.Width), (int)(bx.H * img.Height)), fr[0].Embedding!));
            if (tiles.Count >= 60) break;
        }
        var bgs = Directory.GetFiles(bgDir, "*.jpg").OrderBy(x => x, StringComparer.Ordinal).ToList();
        Console.WriteLine($"{tiles.Count} face tiles, {bgs.Count} background photos, {canvases} canvases per condition, {Sizes.Length} faces per canvas (face width px: {string.Join(", ", Sizes)}); canvas 3600x2400");
        var tmp = Path.Combine(Path.GetTempPath(), "dupscout-fd-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
        try
        {
            foreach (var cfg in configs)
            {
                using var eng = cfg switch { "tiled" => new FaceEngine(det, rec) { Tiling = true, Decode = 2400 }, "wide" => new FaceEngine(det, rec) { Decode = 1800, DetectSide = 2700 }, "wide2" => new FaceEngine(det, rec) { Decode = 2400, DetectSide = 3600 }, _ => new FaceEngine(det, rec) };
                Console.WriteLine($"\n=== config {cfg}: decode short side {eng.Decode}, whole-picture detection side {eng.DetectSide}, tiling {eng.Tiling}");
                Console.WriteLine("condition   " + string.Join("", Sizes.Select(s => $"{s,7}px")) + "   false/img  identity-ok(>=0.36)  ms/img");
                foreach (var cond in Conditions)
                {
                    var hit = new int[Sizes.Length]; var tot = new int[Sizes.Length]; int fp = 0, idOk = 0, idN = 0; double ms = 0;
                    for (int c = 0; c < canvases; c++)
                    {
                        var r = new Random(1000 + c);   // same canvases for every config and condition
                        using var canvas = Compose(bgs[c % bgs.Count], tiles, r, cond, out var gt, out var who);
                        var path = Path.Combine(tmp, $"c{c}_{cond}.jpg"); Cv2.ImWrite(path, canvas, new[] { new ImageEncodingParam(ImwriteFlags.JpegQuality, cond == "jpeg25" ? 25 : 95) });
                        var sw = Stopwatch.StartNew(); var faces = eng.Analyse(path) ?? new(); ms += sw.Elapsed.TotalMilliseconds;
                        // after loading, boxes are normalised: compare in canvas pixels
                        var det2 = faces.Select(f => (f, box: new Rect2d(f.X * canvas.Width, f.Y * canvas.Height, f.W * canvas.Width, f.H * canvas.Height))).ToList();
                        var used = new HashSet<int>();
                        for (int i = 0; i < gt.Count; i++)
                        {
                            tot[i]++; int best = -1; double bi = 0;
                            for (int k = 0; k < det2.Count; k++) { double io = Iou(det2[k].box, gt[i]); if (io > bi) { bi = io; best = k; } }
                            if (best >= 0 && bi >= 0.4) { hit[i]++; used.Add(best); var e = det2[best].f.Embedding; if (e != null) { idN++; float same = FaceClustering.Dot(e, tiles[who[i]].Emb); float other = Enumerable.Range(0, gt.Count).Where(j => j != i).Max(j => FaceClustering.Dot(e, tiles[who[j]].Emb)); if (same >= 0.36f && same > other) idOk++; } }
                        }
                        fp += det2.Count(d => FaceQualityOk(d.f)) - det2.Where((d, k) => used.Contains(k) && FaceQualityOk(d.f)).Count();
                    }
                    Console.WriteLine($"{cond,-10}  " + string.Join("", Sizes.Select((s, i) => $"{100.0 * hit[i] / Math.Max(1, tot[i]),7:0}% ")) + $"   {(double)fp / canvases,7:0.0}     {(idN == 0 ? "n/a" : $"{100.0 * idOk / idN:0}% of {idN}"),-14}   {ms / canvases,6:0}");
                }
            }
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        return 0;
    }

    static bool FaceQualityOk(FaceRecord f) => f.Score >= 0.80f;      // false detections are counted at the score the People page lists faces from
    static double Iou(Rect2d a, Rect2d b) { double x0 = Math.Max(a.X, b.X), y0 = Math.Max(a.Y, b.Y), x1 = Math.Min(a.X + a.Width, b.X + b.Width), y1 = Math.Min(a.Y + a.Height, b.Y + b.Height); double i = Math.Max(0, x1 - x0) * Math.Max(0, y1 - y0), u = a.Width * a.Height + b.Width * b.Height - i; return u <= 0 ? 0 : i / u; }

    static Mat Compose(string bgPath, List<Tile> tiles, Random r, string cond, out List<Rect2d> gt, out List<int> who)
    {
        const int W = 3600, H = 2400;
        using var bg0 = Cv2.ImRead(bgPath); var canvas = new Mat(); double k = Math.Max((double)W / bg0.Width, (double)H / bg0.Height);
        using var bg = bg0.Resize(new Size((int)Math.Ceiling(bg0.Width * k), (int)Math.Ceiling(bg0.Height * k)));
        bg[new Rect(0, 0, W, H)].CopyTo(canvas);
        gt = new(); who = new();
        var cells = new[] { (0, 0), (1, 0), (2, 0), (0, 1), (1, 1), (2, 1) }.OrderBy(_ => r.Next()).ToArray();
        var picks = tiles.Select((t, i) => i).OrderBy(_ => r.Next()).Take(Sizes.Length).ToArray();
        for (int i = 0; i < Sizes.Length; i++)
        {
            var t = tiles[picks[i]]; double s = Sizes[i] / (double)t.Face.Width;
            // square crop around the face (1.7 x its width), rotated for the roll condition, feathered
            int side = (int)(t.Face.Width * 1.7); int cx = t.Face.X + t.Face.Width / 2, cy = t.Face.Y + t.Face.Height / 2;
            var src = new Rect(Math.Max(0, cx - side / 2), Math.Max(0, cy - side / 2), 0, 0); src.Width = Math.Min(side, t.Img.Width - src.X); src.Height = Math.Min(side, t.Img.Height - src.Y);
            using var crop = new Mat(t.Img, src).Clone();
            double faceCx = cx - src.X, faceCy = cy - src.Y; double angle = cond == "roll35" ? (r.Next(2) == 0 ? 35 : -35) : 0;
            using var scaled = crop.Resize(new Size(Math.Max(8, (int)(crop.Width * s)), Math.Max(8, (int)(crop.Height * s))));
            Mat patch = scaled; Mat? rot = null; double pcx = faceCx * s, pcy = faceCy * s;
            if (angle != 0) { int d = (int)(Math.Max(scaled.Width, scaled.Height) * 1.5); using var m = Cv2.GetRotationMatrix2D(new Point2f((float)pcx, (float)pcy), angle, 1.0); m.Set(0, 2, m.At<double>(0, 2) + d / 2 - pcx); m.Set(1, 2, m.At<double>(1, 2) + d / 2 - pcy); rot = new Mat(); Cv2.WarpAffine(scaled, rot, m, new Size(d, d), InterpolationFlags.Linear, BorderTypes.Replicate); patch = rot; pcx = d / 2.0; pcy = d / 2.0; }
            if (cond == "occluded") { var p2 = patch == scaled ? patch.Clone() : patch; Cv2.Rectangle(p2, new Rect(0, (int)(pcy + Sizes[i] * 0.05), p2.Width, p2.Height), new Scalar(20, 20, 20), -1); if (patch == scaled) patch = p2; }
            // paste at a random place inside its grid cell
            int cellW = W / 3, cellH = H / 2; var (gx, gy) = cells[i];
            int px = gx * cellW + r.Next(Math.Max(1, cellW - patch.Width)), py = gy * cellH + r.Next(Math.Max(1, cellH - patch.Height));
            using var mask = new Mat(patch.Size(), MatType.CV_8UC1, Scalar.All(0)); Cv2.Ellipse(mask, new Point(patch.Width / 2, patch.Height / 2), new Size(patch.Width / 2 - 2, patch.Height / 2 - 2), 0, 0, 360, Scalar.All(255), -1);
            Cv2.GaussianBlur(mask, mask, new Size(0, 0), Math.Max(1.0, patch.Width / 25.0));
            var roi = new Mat(canvas, new Rect(px, py, patch.Width, patch.Height));
            for (int yy = 0; yy < patch.Height; yy++) for (int xx = 0; xx < patch.Width; xx++)
            { float al = mask.At<byte>(yy, xx) / 255f; var pv = patch.At<Vec3b>(yy, xx); var bv = roi.At<Vec3b>(yy, xx); roi.Set(yy, xx, new Vec3b((byte)(pv.Item0 * al + bv.Item0 * (1 - al)), (byte)(pv.Item1 * al + bv.Item1 * (1 - al)), (byte)(pv.Item2 * al + bv.Item2 * (1 - al)))); }
            gt.Add(new Rect2d(px + pcx - Sizes[i] / 2.0, py + pcy - (t.Face.Height * s) / 2.0, Sizes[i], t.Face.Height * s)); who.Add(picks[i]);
            rot?.Dispose();
        }
        switch (cond)
        {
            case "blur": Cv2.GaussianBlur(canvas, canvas, new Size(0, 0), 2.0); break;
            case "lowres": { using var s2 = canvas.Resize(new Size(W / 2, H / 2), 0, 0, InterpolationFlags.Area); Cv2.Resize(s2, canvas, new Size(W, H)); break; }
            case "dark": canvas.ConvertTo(canvas, MatType.CV_8UC3, 0.35, -10); break;
            case "noise": { using var n = new Mat(canvas.Size(), canvas.Type()); Cv2.Randn(n, Scalar.All(0), Scalar.All(18)); using var f = new Mat(); canvas.ConvertTo(f, MatType.CV_16SC3); using var n16 = new Mat(); n.ConvertTo(n16, MatType.CV_16SC3); Cv2.Add(f, n16, f); f.ConvertTo(canvas, MatType.CV_8UC3); break; }
        }
        return canvas;
    }
}
