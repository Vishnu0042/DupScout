using System.Security.Cryptography;
using System.Text;
using OpenCvSharp;

namespace DupScout.Accuracy;

/// <summary>
/// Labelled picture set for the quality-filter audit (5.1.1). Sources: Wikimedia Commons photographs (sources\images\commons-mixed) and procedurally generated scenes; nothing personal.
/// Every picture carries the label it was BUILT to have (blurry / too dark / over-exposed: Y, N, or - when the label is a matter of taste and the picture is only reported).
/// The TUNE / TEST half is decided by a hash of the source id, so every variant of one photograph lands in the same half.
/// </summary>
public static partial class QualityAuditGen
{
    public const string Root = @"C:\dev\dupscout-v5\v511\quality";
    public const string CommonsDir = @"C:\dev\dupscout-testdata\sources\images\commons-mixed";
    public const string LfwDir = @"C:\dev\dupscout-v5\faces\lfw";

    public sealed record Item(string Path, string Family, string Split, string Source, char Blur, char Dark, char Over);

    public static string SplitOf(string id) => (SHA1.HashData(Encoding.UTF8.GetBytes(id))[0] & 1) == 0 ? "TUNE" : "TEST";

    public static List<Item> LoadManifest()
    {
        var f = System.IO.Path.Combine(Root, "manifest.tsv");
        return File.ReadAllLines(f).Skip(1).Select(l => l.Split('\t')).Select(p => new Item(System.IO.Path.Combine(Root, p[0]), p[1], p[2], p[3], p[4][0], p[5][0], p[6][0])).ToList();
    }

    // ---------- small image helpers ----------
    static Mat LoadBase(string f)
    {
        var m = Cv2.ImRead(f); double k = 1000.0 / Math.Max(m.Width, m.Height);
        if (k < 1) { var s = m.Resize(new Size((int)Math.Round(m.Width * k), (int)Math.Round(m.Height * k)), 0, 0, InterpolationFlags.Area); m.Dispose(); return s; }
        return m;
    }
    static Mat Blur(Mat m, double s) { var o = new Mat(); Cv2.GaussianBlur(m, o, new Size(0, 0), s); return o; }
    static Mat Motion(Mat m, int len, double angle)
    {
        using var k = new Mat(len, len, MatType.CV_32F, Scalar.All(0)); Cv2.Line(k, new Point(0, len / 2), new Point(len - 1, len / 2), Scalar.All(1));
        using var rot = Cv2.GetRotationMatrix2D(new Point2f(len / 2f, len / 2f), angle, 1); using var kr = new Mat(); Cv2.WarpAffine(k, kr, rot, new Size(len, len));
        Cv2.Divide(kr, Scalar.All(Cv2.Sum(kr).Val0), kr); var o = new Mat(); Cv2.Filter2D(m, o, -1, kr, borderType: BorderTypes.Reflect); return o;
    }
    static Mat Noise(Mat m, double sd, int seed)
    {
        using var f = new Mat(); m.ConvertTo(f, MatType.CV_32FC(m.Channels())); int chn = m.Channels();
        var r = new Random(seed); var buf = new float[m.Rows * m.Cols * chn]; for (int i = 0; i < buf.Length; i += 2) { double u1 = 1 - r.NextDouble(), u2 = r.NextDouble(), rad = Math.Sqrt(-2 * Math.Log(u1)) * sd; buf[i] = (float)(rad * Math.Cos(2 * Math.PI * u2)); if (i + 1 < buf.Length) buf[i + 1] = (float)(rad * Math.Sin(2 * Math.PI * u2)); }
        using var n1 = Mat.FromPixelData(m.Rows, m.Cols * chn, MatType.CV_32FC1, buf); using var n = n1.Reshape(chn); Cv2.Add(f, n, f); var o = new Mat(); f.ConvertTo(o, m.Type()); return o;
    }
    static Mat Scale(Mat m, double a, double b) { var o = new Mat(); m.ConvertTo(o, m.Type(), a, b); return o; }
    static Mat Grey(Mat m) { var o = new Mat(); Cv2.CvtColor(m, o, ColorConversionCodes.BGR2GRAY); return o; }
    static Mat Resize(Mat m, int longSide) { double k = (double)longSide / Math.Max(m.Width, m.Height); var o = new Mat(); Cv2.Resize(m, o, new Size((int)Math.Round(m.Width * k), (int)Math.Round(m.Height * k)), 0, 0, k < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic); return o; }

    /// <summary>Feathered ellipse mask (1 inside) covering <paramref name="area"/> of the picture.</summary>
    static Mat EllipseMask(Size sz, double area, double cx, double cy, double feather)
    {
        var m = new Mat(sz.Height, sz.Width, MatType.CV_32FC1, Scalar.All(0));
        double rx = Math.Sqrt(area * sz.Width * sz.Height * 0.7 / Math.PI), ry = rx / 0.7;
        Cv2.Ellipse(m, new Point((int)(cx * sz.Width), (int)(cy * sz.Height)), new Size((int)rx, (int)ry), 0, 0, 360, Scalar.All(1), -1, LineTypes.AntiAlias);
        Cv2.GaussianBlur(m, m, new Size(0, 0), feather); return m;
    }
    /// <summary>a where mask is 1, b where it is 0.</summary>
    static Mat Blend(Mat a, Mat b, Mat mask)
    {
        int c = a.Channels(); using var fa = new Mat(); using var fb = new Mat(); a.ConvertTo(fa, MatType.CV_32FC(c)); b.ConvertTo(fb, MatType.CV_32FC(c));
        using var m3 = c == 1 ? mask.Clone() : new Mat(); if (c != 1) Cv2.Merge(Enumerable.Repeat(mask, c).ToArray(), m3);
        using var inv = new Mat(); Cv2.Subtract(Scalar.All(1), m3, inv);
        using var x = new Mat(); using var y = new Mat(); Cv2.Multiply(fa, m3, x); Cv2.Multiply(fb, inv, y); Cv2.Add(x, y, x);
        var o = new Mat(); x.ConvertTo(o, a.Type()); return o;
    }
    static double RegionDetail(Mat bgr, Mat mask)
    {
        using var g = Grey(bgr); using var lap = new Mat(); Cv2.Laplacian(g, lap, MatType.CV_32F); using var m = mask.Threshold(0.5, 1, ThresholdTypes.Binary); using var m8 = new Mat(); m.ConvertTo(m8, MatType.CV_8U);
        Cv2.MeanStdDev(lap, out _, out var sd, m8); return sd.Val0 * sd.Val0;
    }

    // ---------- procedural scenes ----------
    static Mat Fractal(Random r, int w, int h, int firstOctave, int lastOctave, double decay)
    {
        using var acc = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0)); double wt = 1;
        for (int o = firstOctave; o <= lastOctave; o++)
        {
            int cw = Math.Max(2, 4 << o), ch = Math.Max(2, (int)Math.Round(cw * (double)h / w)); using var small = new Mat(ch, cw, MatType.CV_32FC1);
            for (int y = 0; y < ch; y++) for (int x = 0; x < cw; x++) small.Set(y, x, (float)r.NextDouble());
            using var big = new Mat(); Cv2.Resize(small, big, new Size(w, h), 0, 0, InterpolationFlags.Cubic); Cv2.AddWeighted(acc, 1, big, wt, 0, acc); wt *= decay;
        }
        var n = new Mat(); Cv2.Normalize(acc, n, 0, 1, NormTypes.MinMax); return n;
    }
    /// <summary>A detailed picture at any size: fractal texture with coloured shapes and lines; the detail is spread over all scales.</summary>
    public static Mat Scene(int seed, int w, int h)
    {
        var r = new Random(seed); using var tex = Fractal(r, w, h, 0, 8, 0.62); using var tex2 = Fractal(r, w, h, 1, 6, 0.7);
        var ch = new Mat[3]; for (int c = 0; c < 3; c++) { ch[c] = new Mat(); Cv2.AddWeighted(tex, 0.5 + 0.4 * r.NextDouble(), tex2, 0.4 * r.NextDouble(), 0, ch[c]); ch[c].ConvertTo(ch[c], MatType.CV_8U, 220, 15 + r.Next(30)); }
        var m = new Mat(); Cv2.Merge(ch, m); foreach (var c in ch) c.Dispose();
        double u = w / 1000.0; var colour = () => new Scalar(r.Next(256), r.Next(256), r.Next(256));
        for (int i = 0; i < 45; i++)
        {
            int x = r.Next(w), y = r.Next(h), sw = (int)((20 + r.Next(160)) * u), sh = (int)((20 + r.Next(120)) * u);
            switch (r.Next(4))
            {
                case 0: Cv2.Rectangle(m, new Rect(x, y, sw, sh), colour(), -1, LineTypes.AntiAlias); break;
                case 1: Cv2.Ellipse(m, new Point(x, y), new Size(sw / 2, sh / 2), r.Next(180), 0, 360, colour(), -1, LineTypes.AntiAlias); break;
                case 2: Cv2.Line(m, new Point(x, y), new Point(r.Next(w), r.Next(h)), colour(), Math.Max(1, (int)((1 + r.Next(3)) * u)), LineTypes.AntiAlias); break;
                default: Cv2.Rectangle(m, new Rect(x, y, sw, sh), colour(), Math.Max(1, (int)(2 * u)), LineTypes.AntiAlias); break;
            }
        }
        return m;
    }
    static Mat Screenshot(int seed, int w, int h, bool dark, int kind)
    {
        var r = new Random(seed); double u = h / 800.0; var bg = dark ? new Scalar(30, 30, 30) : new Scalar(250, 250, 250); var fg = dark ? new Scalar(225, 225, 225) : new Scalar(40, 40, 40);
        var m = new Mat(h, w, MatType.CV_8UC3, bg); string[] words = { "Invoice", "Settings", "Duplicate", "Photos", "Report", "Folder", "Quality", "Review", "Summary", "Network", "Archive", "Backup" };
        if (kind == 0)       // application window: title bar, sidebar, rows of text and some buttons
        {
            Cv2.Rectangle(m, new Rect(0, 0, w, (int)(40 * u)), dark ? new Scalar(45, 45, 48) : new Scalar(235, 235, 235), -1);
            Cv2.Rectangle(m, new Rect(0, (int)(40 * u), (int)(220 * u), h), dark ? new Scalar(38, 38, 40) : new Scalar(243, 243, 243), -1);
            for (int i = 0; i < 14; i++) Cv2.PutText(m, words[r.Next(words.Length)] + " " + r.Next(1000), new Point((int)(20 * u), (int)((80 + i * 38) * u)), HersheyFonts.HersheySimplex, 0.55 * u, fg, Math.Max(1, (int)u), LineTypes.AntiAlias);
            for (int i = 0; i < 22; i++) Cv2.PutText(m, string.Join(" ", Enumerable.Range(0, 3 + r.Next(5)).Select(_ => words[r.Next(words.Length)])), new Point((int)(250 * u), (int)((80 + i * 28) * u)), HersheyFonts.HersheyComplex, 0.5 * u, fg, 1, LineTypes.AntiAlias);
            for (int i = 0; i < 4; i++) Cv2.Rectangle(m, new Rect((int)((250 + i * 150) * u), (int)(h - 70 * u), (int)(120 * u), (int)(36 * u)), new Scalar(200, 120 + r.Next(60), 30), -1);
        }
        else if (kind == 1)  // chart: flat bars, a couple of lines, a title
        {
            Cv2.PutText(m, "Quarterly " + words[r.Next(words.Length)], new Point((int)(60 * u), (int)(70 * u)), HersheyFonts.HersheyDuplex, 1.3 * u, fg, Math.Max(2, (int)(2 * u)), LineTypes.AntiAlias);
            for (int i = 0; i < 9; i++) { int bh = (int)((100 + r.Next(450)) * u); Cv2.Rectangle(m, new Rect((int)((80 + i * 110) * u), (int)(h - 60 * u - bh), (int)(80 * u), bh), new Scalar(r.Next(60, 255), r.Next(60, 255), r.Next(60, 255)), -1); }
            Cv2.Line(m, new Point((int)(60 * u), (int)(h - 60 * u)), new Point(w - (int)(40 * u), (int)(h - 60 * u)), fg, Math.Max(1, (int)(2 * u)), LineTypes.AntiAlias);
        }
        else                 // poster: big flat shapes and one big word
        {
            for (int i = 0; i < 5; i++) Cv2.Circle(m, new Point(r.Next(w), r.Next(h)), (int)((60 + r.Next(220)) * u), new Scalar(r.Next(256), r.Next(256), r.Next(256)), -1, LineTypes.AntiAlias);
            Cv2.PutText(m, words[r.Next(words.Length)], new Point((int)(80 * u), (int)(h * 0.55)), HersheyFonts.HersheyTriplex, 5 * u, dark ? new Scalar(255, 255, 255) : new Scalar(10, 10, 10), (int)(8 * u), LineTypes.AntiAlias);
        }
        return m;
    }

    // ---------- the set ----------
    public static int Generate(bool force)
    {
        Directory.CreateDirectory(System.IO.Path.Combine(Root, "img"));
        if (File.Exists(System.IO.Path.Combine(Root, "manifest.tsv")) && !force) { Console.WriteLine("manifest exists; use --force to regenerate"); return 0; }
        var rows = new List<string> { "file\tfamily\tsplit\tsource\tblur\tdark\tover" };
        void Save(Mat m, string family, string source, char blur, char dark, char over, int jpeg = 92, string? idForSplit = null)
        {
            string rel = $"img\\{family}\\{source}.jpg"; string full = System.IO.Path.Combine(Root, rel); Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            Cv2.ImWrite(full, m, new ImageEncodingParam(ImwriteFlags.JpegQuality, jpeg));
            rows.Add($"{rel}\t{family}\t{SplitOf(idForSplit ?? source)}\t{source}\t{blur}\t{dark}\t{over}");
        }
        var commons = Directory.GetFiles(CommonsDir, "*.jpg", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
        Console.WriteLine($"{commons.Count} Commons photographs");
        int idx = 0;
        foreach (var f in commons)
        {
            string cat = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(f))!; string id = cat + "-" + System.IO.Path.GetFileNameWithoutExtension(f); idx++;
            using var b = LoadBase(f); var seed = idx * 17;
            string S(string fam) => id;                                       // same name in every family folder, same split everywhere
            Save(b, "photo-sharp", id, 'N', 'N', 'N', 92);
            // --- blur (relative to the 1000 px picture) ---
            foreach (var (s, lab) in new[] { (1.0, 'N'), (1.5, '-'), (3.0, '-'), (4.0, 'Y'), (6.0, 'Y') }) { using var o = Blur(b, s); Save(o, $"blur{s:0.#}", id, lab, 'N', 'N'); }
            using (var o = Motion(b, 31, 20 + (idx * 37) % 140)) Save(o, "motion31", id, 'Y', 'N', 'N');
            // --- noise: the picture is what it is, noise is added on top ---
            foreach (var sd in new[] { 6.0, 12.0, 24.0 }) { using var o = Noise(b, sd, seed); Save(o, $"sharp+noise{sd:0}", id, 'N', 'N', 'N'); }
            using (var bl = Blur(b, 5)) foreach (var sd in new[] { 6.0, 12.0, 24.0 }) { using var o = Noise(bl, sd, seed + 1); Save(o, $"blur5+noise{sd:0}", id, 'Y', 'N', 'N'); }
            // --- JPEG ---
            Save(b, "sharp-jpg95", id, 'N', 'N', 'N', 95); Save(b, "sharp-jpg40", id, 'N', 'N', 'N', 40); Save(b, "sharp-jpg15", id, 'N', 'N', 'N', 15);
            using (var bl = Blur(b, 5)) { Save(bl, "blur5-jpg95", id, 'Y', 'N', 'N', 95); Save(bl, "blur5-jpg40", id, 'Y', 'N', 'N', 40); }
            // --- resolution (the same photograph at other sizes) ---
            using (var s4 = Resize(b, 400)) { Save(s4, "sharp-400px", id, 'N', 'N', 'N'); using var bl = Blur(s4, 2.0); Save(bl, "blur5rel-400px", id, 'Y', 'N', 'N'); }
            // --- black and white ---
            using (var g = Grey(b)) { Save(g, "bw-sharp", id, 'N', 'N', 'N'); using var bl = Blur(g, 5); Save(bl, "bw-blur5", id, 'Y', 'N', 'N'); using var dk = Scale(g, 0.25, 0); Save(dk, "bw-dark", id, '-', 'Y', 'N'); }
            // --- exposure: whole picture too dark / washed out / blown out ---
            using (var o = Scale(b, 0.30, 0)) Save(o, "dark0.30", id, 'N', 'Y', 'N');
            using (var o = Scale(b, 0.18, 0)) Save(o, "dark0.18", id, 'N', 'Y', 'N');
            using (var o = Scale(b, 0.50, 0)) Save(o, "dark0.50", id, 'N', '-', 'N');
            using (var o = Scale(b, 1.0, 120)) Save(o, "bright+120", id, 'N', 'N', 'Y');
            using (var o = Scale(b, 3.0, 40)) Save(o, "blown x3", id, '-', 'N', 'Y');
            using (var o = Scale(b, 1.0, 60)) Save(o, "bright+60", id, 'N', 'N', '-');
            using (var o = Scale(b, 0.55, 0)) using (var n = Noise(o, 5, seed + 2)) Save(n, "dark0.55+noise", id, 'N', '-', 'N');
            // --- haze / fog over a real photograph (low contrast, detail still there) ---
            using (var o = Scale(b, 0.18, 150)) Save(o, "haze", id, 'N', 'N', 'N');
            // --- low-key / high-key / night: deliberate, the picture is NOT too dark / over-exposed ---
            {
                var r = new Random(seed); var mask = EllipseMask(b.Size(), 0.22, 0.5, 0.5, 40);
                using (var dim = Scale(b, 0.04, 0)) using (var lk = Blend(b, dim, mask)) Save(lk, "lowkey", id, 'N', 'N', 'N');
                using (var white = new Mat(b.Size(), b.Type(), Scalar.All(250))) using (var hk = Blend(b, white, mask)) Save(hk, "highkey", id, 'N', 'N', 'N');
                using (var night = Night(b, r)) { Save(night, "night", id, 'N', 'N', 'N'); using var nn = Noise(night, 6, seed + 3); Save(nn, "night+noise", id, 'N', 'N', 'N'); }
                mask.Dispose();
            }
            // --- shallow depth of field: sharp subject, melted background ---
            if (cat is "people" or "animals" or "macro")
            {
                var r = new Random(seed + 5); double cx = 0.38 + 0.24 * r.NextDouble(), cy = 0.4 + 0.2 * r.NextDouble();
                foreach (var area in new[] { 0.30, 0.12 })
                {
                    using var mask = EllipseMask(b.Size(), area, cx, cy, 12);
                    if (RegionDetail(b, mask) < 150) continue;                  // label validity: the "subject" of the original must really hold detail
                    using var bg = Blur(b, 9); using var o = Blend(b, bg, mask); Save(o, $"dof{area * 100:0}", id, 'N', 'N', 'N');
                }
            }
        }
        // LFW 250 px press photographs, info only, plus a blur that must be caught
        var lfw = Directory.GetDirectories(LfwDir).OrderBy(d => d, StringComparer.Ordinal).Take(200).Select(d => Directory.GetFiles(d, "*.jpg").First()).ToList();
        foreach (var f in lfw)
        {
            string id = "lfw-" + System.IO.Path.GetFileNameWithoutExtension(f); using var b = Cv2.ImRead(f);
            Save(b, "lfw-original", id, '-', '-', '-', 92); using var bl = Blur(b, 3.0); Save(bl, "lfw-blur3", id, 'Y', 'N', 'N');
        }
        // --- generated scenes: resolution, flat subjects, graphics ---
        for (int i = 0; i < 40; i++)
        {
            string id = $"scene{i:00}"; using var big = Scene(1000 + i, 3000, 2000);
            foreach (var (name, px) in new[] { ("3000px", 3000), ("1000px", 1000), ("400px", 400) })
            {
                using var s = px == 3000 ? big.Clone() : Resize(big, px); Save(s, "scene-sharp-" + name, id, 'N', 'N', 'N');
                using var bl = Blur(big, 15); using var s2 = px == 3000 ? bl.Clone() : Resize(bl, px); Save(s2, "scene-blur-" + name, id, 'Y', 'N', 'N');
            }
        }
        for (int i = 0; i < 40; i++)
        {
            var r = new Random(7000 + i); string id = $"flat{i:00}"; int w = 1200, h = 800;
            using (var f = Fractal(r, w, h, 0, 2, 0.5)) using (var g8 = new Mat()) { f.ConvertTo(g8, MatType.CV_8U, 10 + r.Next(10), 170 + r.Next(30)); using var c3 = new Mat(); Cv2.CvtColor(g8, c3, ColorConversionCodes.GRAY2BGR); using var n = Noise(c3, 1.2, i); Save(n, "flat-fog", id, 'N', '-', '-'); }
            using (var f = Fractal(r, w, h, 0, 1, 0.4))
            {
                var ch = new[] { new Mat(), new Mat(), new Mat() }; var top = new[] { 200 + r.Next(40), 150 + r.Next(30), 70 + r.Next(40) }; var bot = new[] { 250, 230, 200 };
                using var ramp = new Mat(h, w, MatType.CV_32FC1); for (int y = 0; y < h; y++) ramp.Row(y).SetTo(Scalar.All(y / (double)h));
                for (int c = 0; c < 3; c++) { using var t = new Mat(); Cv2.AddWeighted(ramp, 1, f, 0.15, 0, t); t.ConvertTo(ch[c], MatType.CV_8U, bot[c] - top[c], top[c]); }
                using var m = new Mat(); Cv2.Merge(ch, m); foreach (var c in ch) c.Dispose(); Save(m, "flat-sky", id, 'N', 'N', '-');
            }
            using (var g8 = new Mat(h, w, MatType.CV_8UC1, Scalar.All(228 + r.Next(10)))) { using var f = Fractal(r, w, h, 1, 3, 0.5); using var f8 = new Mat(); f.ConvertTo(f8, MatType.CV_8U, 5, 0); Cv2.Subtract(g8, f8, g8); using var c3 = new Mat(); Cv2.CvtColor(g8, c3, ColorConversionCodes.GRAY2BGR); using var n = Noise(c3, 1.5, i + 100); Save(n, "flat-whitewall", id, 'N', '-', '-'); }
        }
        for (int i = 0; i < 24; i++)
        {
            foreach (var (w, h, name) in new[] { (1280, 800, "1280"), (1920, 1080, "1920"), (1080, 2340, "phone") })
                for (int kind = 0; kind < 3; kind++)
                    foreach (bool dark in new[] { false, true })
                    { if (kind == 2 && name != "1280") continue; using var m = Screenshot(i * 7 + kind, w, h, dark, kind); Save(m, $"screen-{(dark ? "dark" : "light")}-{kind}-{name}", $"screen{i:00}", 'N', 'N', 'N'); }
        }
        for (int i = 0; i < 12; i++) { using var m = new Mat(800, 1200, MatType.CV_8UC3, Scalar.All(2 + i % 4)); using var n = Noise(m, 1.5, i); Save(n, "lens-cap-black", $"black{i:00}", '-', 'Y', 'N'); }
        File.WriteAllLines(System.IO.Path.Combine(Root, "manifest.tsv"), rows); Console.WriteLine($"{rows.Count - 1} pictures in {Root}");
        return 0;
    }

    /// <summary>Hard cases added after the first measurements (appended to the manifest; every earlier picture is unchanged): a very small sharp subject, and straight-line content (gratings, window grids) that is sharp in only one or two directions.</summary>
    public static int GenerateExtra()
    {
        var mf = System.IO.Path.Combine(Root, "manifest.tsv"); var rows = File.ReadAllLines(mf).ToList();
        if (rows.Any(r => r.Contains("	dof05	") || r.Contains("	grating-"))) { Console.WriteLine("extra families already present"); return 0; }
        int added = 0;
        void Save(Mat m, string family, string source, char blur, char dark, char over)
        {
            string rel = System.IO.Path.Combine("img", family, source + ".jpg"); string full = System.IO.Path.Combine(Root, rel); Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            Cv2.ImWrite(full, m, new ImageEncodingParam(ImwriteFlags.JpegQuality, 92)); rows.Add($"{rel}	{family}	{SplitOf(source)}	{source}	{blur}	{dark}	{over}"); added++;
        }
        var commons = Directory.GetFiles(CommonsDir, "*.jpg", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList(); int idx = 0;
        foreach (var f in commons)
        {
            idx++; string cat = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(f))!; string id = cat + "-" + System.IO.Path.GetFileNameWithoutExtension(f);
            if (cat is not ("people" or "animals" or "macro")) continue;
            using var b = LoadBase(f); var r = new Random(idx * 17 + 5); double cx = 0.38 + 0.24 * r.NextDouble(), cy = 0.4 + 0.2 * r.NextDouble();
            using var mask = EllipseMask(b.Size(), 0.05, cx, cy, 8); if (RegionDetail(b, mask) < 150) continue;
            using var bg = Blur(b, 9); using var o = Blend(b, bg, mask); Save(o, "dof05", id, 'N', 'N', 'N');
        }
        for (int i = 0; i < 40; i++)
        {
            var r = new Random(9000 + i); int w = 1000, h = 700; string id = $"grating{i:00}";
            foreach (var (orient, name) in new[] { (0, "h"), (1, "v"), (2, "d"), (3, "grid") })
            {
                using var m = new Mat(h, w, MatType.CV_8UC3, new Scalar(90 + r.Next(80), 90 + r.Next(80), 90 + r.Next(80))); int period = 16 + r.Next(30); var c2 = new Scalar(r.Next(60), r.Next(60), r.Next(60)); var c3 = new Scalar(190 + r.Next(60), 190 + r.Next(60), 190 + r.Next(60));
                for (int p = 0; p < Math.Max(w, h) * 2; p += period)
                {
                    if (orient == 0 || orient == 3) Cv2.Line(m, new Point(0, p), new Point(w, p), p / period % 2 == 0 ? c2 : c3, Math.Max(1, period / 2));
                    if (orient == 1 || orient == 3) Cv2.Line(m, new Point(p, 0), new Point(p, h), p / period % 2 == 0 ? c2 : c3, Math.Max(1, period / 2));
                    if (orient == 2) Cv2.Line(m, new Point(p, 0), new Point(p - h, h), p / period % 2 == 0 ? c2 : c3, Math.Max(1, period / 2));
                }
                using var n = Noise(m, 3, i); Save(n, "grating-" + name, id, 'N', 'N', 'N'); using var bl = Blur(n, 6); Save(bl, "grating-blur-" + name, id, 'Y', 'N', 'N');
            }
        }
        File.WriteAllLines(mf, rows); Console.WriteLine($"{added} pictures added"); return 0;
    }

    /// <summary>A night scene: the photograph turned nearly black, then lights (discs with a glow) and lit windows on top.</summary>
    static Mat Night(Mat b, Random r)
    {
        using var dim = Scale(b, 0.07, 0); using var lights = new Mat(b.Size(), b.Type(), Scalar.All(0));
        int n = 8 + r.Next(20);
        for (int i = 0; i < n; i++)
        {
            var c = r.Next(3) switch { 0 => new Scalar(150, 220, 255), 1 => new Scalar(255, 255, 255), _ => new Scalar(120, 160, 255) };
            if (r.Next(3) == 0) Cv2.Rectangle(lights, new Rect(r.Next(b.Width), r.Next(b.Height), 6 + r.Next(30), 8 + r.Next(30)), c, -1, LineTypes.AntiAlias);
            else Cv2.Circle(lights, new Point(r.Next(b.Width), r.Next(b.Height)), 2 + r.Next(10), c, -1, LineTypes.AntiAlias);
        }
        using var glow = Blur(lights, 12); using var o1 = new Mat(); Cv2.Add(dim, lights, o1); var o = new Mat(); Cv2.AddWeighted(o1, 1, glow, 1.2, 0, o); return o;
    }
}
