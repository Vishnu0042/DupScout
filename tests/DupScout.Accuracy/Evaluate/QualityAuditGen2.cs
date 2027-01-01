using OpenCvSharp;

namespace DupScout.Accuracy;

/// <summary>
/// Families added in the 5.1.1 review follow-up (appended to the manifest; every earlier picture is unchanged). They answer three reviewer questions, on TUNE first:
/// heavy defocus (sigma 12, 20, 30 at 1000 px, strong straight-line motion, heavy blur plus noise: must be listed as blurry, not treated as "plain"), soft clouds (ambiguous: as soft as a defocused picture),
/// and homogeneous fine texture (sand, gravel, grass, grain: sharp, must NOT be called blurry by the noise correction).
/// </summary>
public static partial class QualityAuditGen
{
    /// <summary>Luminance texture: white noise, Gaussian filtered at <paramref name="sigmaG"/> px, scaled to standard deviation <paramref name="sd"/>; with <paramref name="crisp"/> the blobs get steep edges (gravel, leaves) instead of soft ones.</summary>
    static Mat Texture(int seed, int w, int h, double sigmaG, double sd, bool crisp)
    {
        var r = new Random(seed); var buf = new float[w * h]; for (int i = 0; i < buf.Length; i++) buf[i] = (float)r.NextDouble();
        using var f = Mat.FromPixelData(h, w, MatType.CV_32FC1, buf); using var g = new Mat(); Cv2.GaussianBlur(f, g, new Size(0, 0), sigmaG);
        Cv2.MeanStdDev(g, out var m, out var s); using var z = new Mat(); g.ConvertTo(z, MatType.CV_32F, 1.0 / Math.Max(1e-6, s.Val0), -m.Val0 / Math.Max(1e-6, s.Val0));      // zero mean, unit sd
        using var lum = new Mat();
        if (crisp) { using var t = new Mat(); Cv2.Multiply(z, Scalar.All(4.0), t); using var e = new Mat(); Cv2.Exp(t, e); using var e2 = new Mat(); Cv2.Multiply(t, Scalar.All(-1), e2); using var e3 = new Mat(); Cv2.Exp(e2, e3); using var num = new Mat(); Cv2.Subtract(e, e3, num); using var den = new Mat(); Cv2.Add(e, e3, den); Cv2.Divide(num, den, lum); Cv2.Multiply(lum, Scalar.All(sd), lum); }
        else Cv2.Multiply(z, Scalar.All(sd), lum);
        var ch = new Mat[3]; double[] bias = { 118, 128, 138 };
        for (int c = 0; c < 3; c++) { ch[c] = new Mat(); lum.ConvertTo(ch[c], MatType.CV_8U, 1.0, bias[c]); }
        var o = new Mat(); Cv2.Merge(ch, o); foreach (var c in ch) c.Dispose(); return o;
    }

    public static int GenerateExtra2()
    {
        var mf = System.IO.Path.Combine(Root, "manifest.tsv"); var rows = File.ReadAllLines(mf).ToList();
        if (rows.Any(r => r.Contains("\tblur30\t"))) { Console.WriteLine("follow-up families already present"); return 0; }
        int added = 0;
        void Save(Mat m, string family, string source, char blur, char dark, char over)
        {
            string rel = System.IO.Path.Combine("img", family, source + ".jpg"); string full = System.IO.Path.Combine(Root, rel); Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            Cv2.ImWrite(full, m, new ImageEncodingParam(ImwriteFlags.JpegQuality, 92)); rows.Add($"{rel}\t{family}\t{SplitOf(source)}\t{source}\t{blur}\t{dark}\t{over}"); added++;
        }
        var commons = Directory.GetFiles(CommonsDir, "*.jpg", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList(); int idx = 0;
        foreach (var f in commons)
        {
            idx++; string cat = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(f))!; string id = cat + "-" + System.IO.Path.GetFileNameWithoutExtension(f);
            using var b = LoadBase(f);
            foreach (var s in new[] { 12.0, 20.0, 30.0 }) { using var o = Blur(b, s); Save(o, "blur" + s, id, 'Y', 'N', 'N'); }
            using (var o = Motion(b, 101, 15 + (idx * 41) % 150)) Save(o, "motion101", id, 'Y', 'N', 'N');
            using (var bl = Blur(b, 20)) using (var o = Noise(bl, 12, idx + 7)) Save(o, "blur20+noise12", id, 'Y', 'N', 'N');
            // texture-rich crop: the sharpest 400 x 300 window of the picture, no resizing, so it stays crisp
            double best = -1; Rect bestRect = default;
            for (int y = 0; y + 300 <= b.Height; y += 60) for (int x = 0; x + 400 <= b.Width; x += 60) { var rc = new Rect(x, y, 400, 300); using var sub = new Mat(b, rc); double d = RegionDetailAll(sub); if (d > best) { best = d; bestRect = rc; } }
            if (best > 0) { using var crop = new Mat(b, bestRect); Save(crop, "texture-crop", id, 'N', 'N', 'N'); }
        }
        // homogeneous fine textures, generated: grain at several scales (Gaussian-looking), crisp-edged blobs (gravel, leaves), and soft clouds-like texture (ambiguous)
        for (int i = 0; i < 40; i++)
        {
            string id = $"texture{i:00}"; var r = new Random(12000 + i); int w = 1000, h = 700; double sd = 25 + r.Next(25);
            foreach (var s in new[] { 1.5, 3.0, 5.0 }) { using var t = Texture(12000 + i * 7 + (int)s, w, h, s, sd, false); Save(t, $"texture-grain{s}", id, 'N', 'N', 'N'); }
            foreach (var s in new[] { 3.0, 5.0, 8.0 }) { using var t = Texture(13000 + i * 7 + (int)s, w, h, s, sd, true); Save(t, $"texture-crisp{s}", id, 'N', 'N', 'N'); }
            foreach (var s in new[] { 8.0, 14.0 }) { using var t = Texture(14000 + i * 7 + (int)s, w, h, s, sd, false); Save(t, $"texture-soft{s}", id, '-', 'N', 'N'); }
        }
        // sky with soft clouds: as soft as a defocused picture (ambiguous)
        for (int i = 0; i < 40; i++)
        {
            var r = new Random(15000 + i); int w = 1000, h = 700; string id = $"clouds{i:00}";
            using var m = new Mat(h, w, MatType.CV_8UC3); for (int y = 0; y < h; y++) m.Row(y).SetTo(new Scalar(250 - y / 5, 200 - y / 9, 120 - y / 7));
            int n = 5 + r.Next(10); for (int k = 0; k < n; k++) Cv2.Ellipse(m, new Point(r.Next(w), r.Next(h)), new Size(40 + r.Next(160), 15 + r.Next(60)), r.Next(40) - 20, 0, 360, Scalar.All(235 + r.Next(20)), -1, LineTypes.AntiAlias);
            using var o = Blur(m, 6 + r.Next(30)); Save(o, "flat-sky-clouds", id, '-', 'N', '-');
        }
        File.WriteAllLines(mf, rows); Console.WriteLine($"{added} pictures added"); return 0;
    }

    /// <summary>Raw laplacian variance of the grey picture (1000 px scale), to pick the crispest window.</summary>
    static double RegionDetailAll(Mat bgr) { using var g = Grey(bgr); using var lap = new Mat(); Cv2.Laplacian(g, lap, MatType.CV_32F); Cv2.MeanStdDev(lap, out _, out var sd); return sd.Val0 * sd.Val0; }
}
