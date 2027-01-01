using System.Text.Json;
using OpenCvSharp;

namespace DupScout.Accuracy;

/// <summary>
/// Dataset for the 3.0.x "modified copies" engine, split into disjoint TUNE and TEST halves by *source folder* so thresholds are never
/// tuned and judged on the same pictures: TUNE = landmark sets, Kodak, NASA, similar-looking sets; TEST = commons-mixed and
/// native-format images. Every source becomes a set: its original plus transformed copies (small rotations, heavy crops, partial windows,
/// watermarks, mild perspective, mirror, recompression, combinations). Other sources, synthetic same-layout screenshots and
/// different photographs of the same subject are the negatives. Seeded, deterministic, hash-named output; the manifest holds the truth.
/// </summary>
public static class Photo3Gen
{
    static readonly string[] TuneDirs = { "commons-landmark-sets", "kodak", "commons-nasa", "commons-similar-looking" };
    static readonly string[] TestDirs = { "commons-mixed", "commons-native-formats" };
    static readonly string[] Exts = { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".webp", ".bmp" };

    public sealed record Entry(string File, string Set, string Transform, bool Supported, string Subject);

    public static int Run(string[] a)
    {
        var root = Cli.Root(a);
        int seed = int.Parse(Cli.Opt(a, "--seed") ?? "20261206");
        int max = int.Parse(Cli.Opt(a, "--max-per-split") ?? "120");
        var seenHashes = new List<(ulong H, string Path)>();   // across both splits: no picture (or near-copy of it) may appear twice, so TUNE and TEST stay disjoint
        foreach (var split in new[] { "tune", "test" })
        {
            var dirs = split == "tune" ? TuneDirs : TestDirs;
            var outDir = Path.Combine(root.Root, "photo3" + (Cli.Opt(a, "--suffix") ?? ""), split);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
            Directory.CreateDirectory(outDir);
            var rnd = new Random(seed + (split == "tune" ? 0 : 1));
            var files = dirs.SelectMany(d => Directory.EnumerateFiles(Path.Combine(root.Sources, "images", d), "*", SearchOption.AllDirectories))
                .Where(f => Exts.Contains(Path.GetExtension(f).ToLowerInvariant())).OrderBy(f => f, StringComparer.Ordinal).ToList();
            // spread over sub-folders: round-robin by parent folder
            var byDir = files.GroupBy(Path.GetDirectoryName).Select(g => g.OrderBy(_ => rnd.Next()).ToList()).ToList();
            var pick = new List<string>();
            for (int i = 0; pick.Count < max && byDir.Any(l => i < l.Count); i++) foreach (var l in byDir) if (i < l.Count && pick.Count < max) pick.Add(l[i]);
            var entries = new List<Entry>(); int n = 0;
            foreach (var src in pick)
            {
                using var img = Load(src, 1400);
                if (img == null || img.Width < 200 || img.Height < 200) continue;
                ulong dh = DHash(img);
                var twin = seenHashes.FirstOrDefault(x => System.Numerics.BitOperations.PopCount(x.H ^ dh) <= 8);
                // the two moth photos (upper- and underside) are different pictures with a near-identical dHash: kept on purpose as a hard negative
                if (twin.Path != null && !src.Contains("Rauten-Rindenspanner"))
                { Console.WriteLine($"  skipped near-duplicate source {Path.GetFileName(src)} (= {Path.GetFileName(twin.Path)})"); continue; }
                seenHashes.Add((dh, src));
                string set = $"{split}-{++n:000}"; string subject = Path.GetFileName(Path.GetDirectoryName(src)) ?? "";
                Save(entries, outDir, set, subject, "original", true, img);
                var r = new Random(rnd.Next());
                foreach (var (name, supported, f) in Transforms(r)) { using var t = f(img); if (t != null) Save(entries, outDir, set, subject, name, supported, t); }
            }
            // synthetic screenshots: pairs share a layout and differ in content; plus lone ones
            for (int i = 0; i < 12; i++)
            {
                for (int k = 0; k < 2; k++)
                {
                    using var s = Screenshot(seed * 7 + i, 1000 + i * 31 + k * 7919);
                    Save(entries, outDir, $"{split}-shot-{i:00}-{k}", "screenshot", "original", true, s);
                }
            }
            File.WriteAllText(Path.Combine(outDir, "manifest.json"), JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{split}: {entries.Count} files from {n} pictures + screenshots -> {outDir}");
        }
        return 0;
    }

    static ulong DHash(Mat m)
    {
        using var g = new Mat(); Cv2.CvtColor(m, g, ColorConversionCodes.BGR2GRAY);
        using var r = new Mat(); Cv2.Resize(g, r, new Size(9, 8), 0, 0, InterpolationFlags.Area);
        ulong h = 0; for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++) if (r.At<byte>(y, x) > r.At<byte>(y, x + 1)) h |= 1UL << (y * 8 + x);
        return h;
    }

    static Mat? Load(string path, int maxSide)
    {
        try
        {
            var m = Cv2.ImRead(path, ImreadModes.Color);
            if (m.Empty()) return null;
            double k = Math.Min(1.0, (double)maxSide / Math.Max(m.Width, m.Height));
            if (k < 1) { var r = new Mat(); Cv2.Resize(m, r, new Size(), k, k, InterpolationFlags.Area); m.Dispose(); return r; }
            return m;
        }
        catch { return null; }
    }

    static void Save(List<Entry> list, string dir, string set, string subject, string transform, bool supported, Mat m)
    {
        string name = $"{set}_{transform}.jpg";
        Cv2.ImWrite(Path.Combine(dir, name), m, new ImageEncodingParam(ImwriteFlags.JpegQuality, transform.StartsWith("jpeg-q") ? int.Parse(transform[6..]) : 92));
        list.Add(new Entry(name, set, transform, supported, subject));
    }

    static IEnumerable<(string, bool, Func<Mat, Mat?>)> Transforms(Random r)
    {
        yield return ("resize-40", true, m => Resize(m, 0.4));
        yield return ("jpeg-q40", true, m => Reencode(m, 40));
        yield return ("brightness-contrast", true, m => { var o = new Mat(); m.ConvertTo(o, -1, 0.8, 28); return o; });
        yield return ("mirror", true, m => { var o = new Mat(); Cv2.Flip(m, o, FlipMode.Y); return o; });
        foreach (int deg in new[] { 5, 10, 15 }) { int d = deg; int sgn = r.Next(2) == 0 ? -1 : 1; yield return ($"rotate-{d}", true, m => Rotate(m, sgn * d, false)); }
        yield return ("rotate-8-autocrop", true, m => Rotate(m, 8, true));
        yield return ("crop-60", true, m => Crop(m, 0.6, r.NextDouble(), r.NextDouble()));
        yield return ("crop-45", true, m => Crop(m, 0.45, r.NextDouble(), r.NextDouble()));
        yield return ("crop-30-partial", false, m => Crop(m, 0.30, r.NextDouble(), r.NextDouble()));   // best effort: very little of the picture left
        yield return ("watermark-text", true, Watermark);
        yield return ("watermark-logo-box", true, m => { var o = m.Clone(); int w = (int)(m.Width * 0.28), h = (int)(m.Height * 0.14); Cv2.Rectangle(o, new Rect(m.Width - w - 12, m.Height - h - 12, w, h), new Scalar(240, 240, 240), -1); Cv2.PutText(o, "STOCK", new Point(m.Width - w, m.Height - h / 3), HersheyFonts.HersheySimplex, Math.Max(0.6, m.Width / 900.0), new Scalar(40, 40, 200), 2); return o; });
        yield return ("perspective-mild", true, m => Perspective(m, r, 0.04));
        yield return ("perspective-strong", false, m => Perspective(m, r, 0.12));      // best effort
        yield return ("combo-crop70-rot6-resize50", true, m => { using var c = Crop(m, 0.7, r.NextDouble(), r.NextDouble()); using var rt = Rotate(c, 6, true); return Resize(rt, 0.5); });
        yield return ("combo-mirror-crop75-jpeg50", true, m => { using var f = new Mat(); Cv2.Flip(m, f, FlipMode.Y); using var c = Crop(f, 0.75, r.NextDouble(), r.NextDouble()); return Reencode(c, 50); });
    }

    static Mat Resize(Mat m, double k) { var o = new Mat(); Cv2.Resize(m, o, new Size(), k, k, InterpolationFlags.Area); return o; }
    static Mat Reencode(Mat m, int q) { Cv2.ImEncode(".jpg", m, out var buf, new ImageEncodingParam(ImwriteFlags.JpegQuality, q)); return Cv2.ImDecode(buf, ImreadModes.Color); }

    static Mat Rotate(Mat m, double deg, bool autoCrop)
    {
        var c = new Point2f(m.Width / 2f, m.Height / 2f);
        using var t = Cv2.GetRotationMatrix2D(c, deg, 1.0);
        var o = new Mat();
        Cv2.WarpAffine(m, o, t, m.Size(), InterpolationFlags.Cubic, BorderTypes.Constant, new Scalar(0, 0, 0));
        if (!autoCrop) return o;
        double rad = Math.Abs(deg) * Math.PI / 180; double w = m.Width, h = m.Height;
        // largest axis-aligned rectangle of the same aspect inside the rotated frame
        double k = 1.0 / (Math.Cos(rad) + Math.Sin(rad) * Math.Max(w / h, h / w));
        int cw = (int)(w * k), ch = (int)(h * k);
        var roi = new Rect((m.Width - cw) / 2, (m.Height - ch) / 2, cw, ch);
        var r = new Mat(o, roi).Clone(); o.Dispose(); return r;
    }

    static Mat Crop(Mat m, double frac, double fx, double fy)
    {
        int w = (int)(m.Width * frac), h = (int)(m.Height * frac);
        int x = (int)((m.Width - w) * fx), y = (int)((m.Height - h) * fy);
        return new Mat(m, new Rect(x, y, w, h)).Clone();
    }

    static Mat Watermark(Mat m)
    {
        var o = m.Clone(); using var layer = m.Clone();
        double scale = Math.Max(0.8, m.Width / 700.0);
        for (int row = 0; row < 4; row++)
            Cv2.PutText(layer, "SAMPLE PHOTO", new Point(m.Width * 0.08, m.Height * (0.2 + row * 0.22)), HersheyFonts.HersheyDuplex, scale * 1.4, new Scalar(255, 255, 255), (int)Math.Ceiling(scale * 3));
        Cv2.AddWeighted(layer, 0.45, o, 0.55, 0, o);
        return o;
    }

    static Mat Perspective(Mat m, Random r, double amt)
    {
        float w = m.Width, h = m.Height;
        Point2f J() => new((float)((r.NextDouble() - 0.5) * 2 * amt * w), (float)((r.NextDouble() - 0.5) * 2 * amt * h));
        var src = new[] { new Point2f(0, 0), new Point2f(w, 0), new Point2f(w, h), new Point2f(0, h) };
        var dst = src.Select(p => { var j = J(); return new Point2f(p.X + j.X, p.Y + j.Y); }).ToArray();
        using var t = Cv2.GetPerspectiveTransform(src, dst);
        var o = new Mat(); Cv2.WarpPerspective(m, o, t, m.Size(), InterpolationFlags.Cubic, BorderTypes.Replicate); return o;
    }

    /// <summary>Synthetic screen: same title bar / sidebar / grid for a given layout seed, different "text" per content seed.</summary>
    static Mat Screenshot(int layoutSeed, int contentSeed)
    {
        var l = new Random(layoutSeed); var c = new Random(contentSeed);
        var m = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(246, 246, 246));
        Cv2.Rectangle(m, new Rect(0, 0, 1280, 44), new Scalar(70 + l.Next(60), 60, 40), -1);
        Cv2.Rectangle(m, new Rect(0, 44, 230, 676), new Scalar(232, 228, 224), -1);
        string[] words = { "report", "invoice", "total", "customer", "order", "status", "pending", "active", "settings", "profile", "network", "update", "backup", "usage", "billing" };
        for (int i = 0; i < 14; i++) Cv2.PutText(m, words[c.Next(words.Length)], new Point(20, 90 + i * 40), HersheyFonts.HersheySimplex, 0.6, new Scalar(60, 60, 60), 1);
        int cols = 3 + l.Next(2);
        for (int row = 0; row < 12; row++)
            for (int col = 0; col < cols; col++)
                Cv2.PutText(m, $"{words[c.Next(words.Length)]} {c.Next(10, 999)}", new Point(260 + col * (1000 / cols), 100 + row * 46), HersheyFonts.HersheySimplex, 0.55, new Scalar(30, 30, 30), 1);
        return m;
    }
}
