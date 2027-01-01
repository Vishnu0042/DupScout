using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;

namespace DupScout.Accuracy;

/// <summary>
/// scalegen --out DIR --count N [--seed S] [--threads T] [--lfw DIR] [--bg DIR] [--max-gb G]
/// Deterministic, resumable, SYNTHETIC library of N image files in a year/month/event folder tree (some folders deep) for scale tests. Nothing here is a personal photo.
/// Base pictures: public LFW face photos (research use, read-only source, never redistributed) and public Commons backgrounds (read-only source).
/// Composition (rounded; the "large photo" share is capped at 3,000 files, the rest becomes LFW-derived): 55% LFW-derived uniques (original, then mirror/brightness/crop/noise variants so
/// uniqueness continues past the 13,233 sources), 10% byte-identical copies in other folders, 10% re-encoded / resized copies of existing pictures, 10% generated non-face scenes (640x480 shapes,
/// gradients, noise), 8% larger photos (up to 3000x2000: a Commons background with several LFW faces, some stored sideways with an EXIF orientation like phone portraits), 7% other (tiny,
/// truncated, corrupt, zero-byte, unsupported extension, the same file names in different folders).
/// Resumable: every file is written under a temporary name and renamed; a file that already exists is skipped, so a stopped run continues. Output is <c>DIR\library</c> + <c>DIR\manifest.json</c>.
/// </summary>
public static class ScaleGen
{
    public enum Kind { Lfw, Copy, Reenc, Scene, Large, Tiny, Trunc, Corrupt, Zero, BadExt, DupName }

    public sealed record Plan(int Count, int Seed, Kind[] Kinds, int[] Bases, int[] SrcOf, int[] Rank)
    {
        public int Events => (Count + 39) / 40;
    }

    const string Root = @"C:\dev\dupscout-v5\scale";
    static string Arg(string[] a, string n, string d) { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; }
    static ulong Mix(ulong x) { x += 0x9E3779B97F4A7C15UL; x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL; x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL; return x ^ (x >> 31); }
    static Random Rng(int seed, long salt, long i) => new((int)(Mix((ulong)seed * 1_000_003UL + (ulong)salt * 7919UL + (ulong)i) & 0x7FFFFFFF));

    /// <summary>Deterministic plan: which kind every index has, and which base picture every copy / re-encode comes from (injective, so no two copies of one picture share a name).</summary>
    public static Plan MakePlan(int n, int seed)
    {
        int large = Math.Min((int)Math.Round(n * 0.08), 3000);
        int copy = (int)Math.Round(n * 0.10), reenc = (int)Math.Round(n * 0.10), scene = (int)Math.Round(n * 0.10);
        int tiny = (int)Math.Round(n * 0.02), trunc = (int)Math.Round(n * 0.015), corrupt = (int)Math.Round(n * 0.01), zero = (int)Math.Round(n * 0.005), badExt = (int)Math.Round(n * 0.01), dupName = (int)Math.Round(n * 0.01);
        int lfw = n - large - copy - reenc - scene - tiny - trunc - corrupt - zero - badExt - dupName;
        var kinds = new List<Kind>(n);
        void Add(Kind k, int c) { for (int i = 0; i < c; i++) kinds.Add(k); }
        Add(Kind.Lfw, lfw); Add(Kind.Copy, copy); Add(Kind.Reenc, reenc); Add(Kind.Scene, scene); Add(Kind.Large, large); Add(Kind.Tiny, tiny); Add(Kind.Trunc, trunc); Add(Kind.Corrupt, corrupt); Add(Kind.Zero, zero); Add(Kind.BadExt, badExt); Add(Kind.DupName, dupName);
        var r = new Random(seed);
        var arr = kinds.ToArray();
        for (int i = arr.Length - 1; i > 0; i--) { int j = r.Next(i + 1); (arr[i], arr[j]) = (arr[j], arr[i]); }
        var bases = Enumerable.Range(0, n).Where(i => arr[i] is Kind.Lfw or Kind.Scene or Kind.Large).ToArray();
        var rank = new int[n]; var counter = new Dictionary<Kind, int>();
        for (int i = 0; i < n; i++) { counter.TryGetValue(arr[i], out int c); rank[i] = c; counter[arr[i]] = c + 1; }
        var srcOf = new int[n]; Array.Fill(srcOf, -1);
        int Coprime(int nb, int start) { int k = start; while (Gcd(k, nb) != 1) k++; return k; }
        int kc = Coprime(Math.Max(1, bases.Length), 7919), kr = Coprime(Math.Max(1, bases.Length), 104729);
        for (int i = 0; i < n; i++)
        {
            if (arr[i] == Kind.Copy) srcOf[i] = bases[(int)(((long)rank[i] * kc) % bases.Length)];
            else if (arr[i] == Kind.Reenc) srcOf[i] = bases[(int)(((long)rank[i] * kr + 12345) % bases.Length)];
        }
        return new Plan(n, seed, arr, bases, srcOf, rank);
    }
    static int Gcd(int a, int b) { while (b != 0) (a, b) = (b, a % b); return a; }

    static string EventDir(Plan p, int ev)
    {
        var h = Mix((ulong)ev * 31 + (ulong)p.Seed);
        int year = 2008 + (int)(h % 17), month = 1 + (int)((h >> 8) % 12);
        var dir = Path.Combine(year.ToString(), month.ToString("00"), $"Event {ev:00000}");
        if ((h >> 16) % 100 < 6) { int depth = 3 + (int)((h >> 24) % 4); for (int d = 0; d < depth; d++) dir = Path.Combine(dir, new[] { "Phone", "Backup", "Camera", "Old", "Selected", "Trip", "Raw" }[(int)((h >> (30 + d * 3)) % 7)] + (d == depth - 1 ? "" : "")); }
        return dir;
    }

    /// <summary>Relative path of item i inside the library (unique for every i).</summary>
    public static string RelPath(Plan p, int i, string? srcExt = null)
    {
        int ev = i / 40; var k = p.Kinds[i];
        switch (k)
        {
            case Kind.Lfw: return Path.Combine(EventDir(p, ev), $"IMG_{i:000000}.{(Mix((ulong)i) % 10 == 0 ? "png" : "jpg")}");
            case Kind.Scene: return Path.Combine(EventDir(p, ev), $"IMG_{i:000000}.{(Mix((ulong)i + 5) % 5 == 0 ? "png" : "jpg")}");
            case Kind.Large: return Path.Combine(EventDir(p, ev), $"IMG_{i:000000}.jpg");
            case Kind.Tiny: return Path.Combine(EventDir(p, ev), $"tiny_{i:000000}.{(i % 2 == 0 ? "png" : "jpg")}");
            case Kind.Trunc: case Kind.Corrupt: return Path.Combine(EventDir(p, ev), $"IMG_{i:000000}.jpg");
            case Kind.Zero: return Path.Combine(EventDir(p, ev), $"IMG_{i:000000}.jpg");
            case Kind.BadExt: return Path.Combine(EventDir(p, ev), $"IMG_{i:000000}.{(i % 2 == 0 ? "xyz" : "img2")}");
            case Kind.DupName: return Path.Combine("dupnames", (i / 1000).ToString("000"), $"IMG_{i % 1000:0000}.jpg");
            case Kind.Copy:
            {
                int src = p.SrcOf[i]; int dev = (src / 40 + 1 + p.Rank[i] % 53) % p.Events; if (dev == src / 40) dev = (dev + 1) % p.Events;
                return Path.Combine(EventDir(p, dev), $"IMG_{src:000000}.{srcExt ?? "jpg"}");
            }
            default:   // Reenc: an "edited" / web copy next to the original (half of them) or in another event
            {
                int src = p.SrcOf[i]; int dev = p.Rank[i] % 2 == 0 ? src / 40 : (src / 40 + 7 + p.Rank[i] % 31) % p.Events;
                return Path.Combine(EventDir(p, dev), $"IMG_{src:000000}_edit.jpg");
            }
        }
    }

    // ---------- pixels ----------
    static byte[] Jpeg(Mat m, int q) { Cv2.ImEncode(".jpg", m, out var b, new[] { new ImageEncodingParam(ImwriteFlags.JpegQuality, q) }); return b; }
    static byte[] Png(Mat m) { Cv2.ImEncode(".png", m, out var b, new[] { new ImageEncodingParam(ImwriteFlags.PngCompression, 3) }); return b; }

    static void AddNoise(Mat m, Random r, double sigma)
    {
        var buf = new byte[m.Width * m.Height * 3]; r.NextBytes(buf);
        using var noise = new Mat(m.Height, m.Width, MatType.CV_8UC3);
        System.Runtime.InteropServices.Marshal.Copy(buf, 0, noise.Data, buf.Length);
        // uniform bytes have std ~74; scale to the wanted sigma around zero
        using var f = new Mat(); m.ConvertTo(f, MatType.CV_32FC3);
        using var nf = new Mat(); noise.ConvertTo(nf, MatType.CV_32FC3, sigma / 74.0, -127.5 * sigma / 74.0);
        Cv2.Add(f, nf, f); f.ConvertTo(m, MatType.CV_8UC3);
    }

    static byte[] LfwVariant(string file, Random r)
    {
        using var m = Cv2.ImRead(file); if (m.Empty()) return File.ReadAllBytes(file);
        Mat cur = m.Clone();
        if (r.Next(2) == 0) { Cv2.Flip(cur, cur, FlipMode.Y); }
        double side = 0.62 + r.NextDouble() * 0.16; int w = (int)(cur.Width * side), h = (int)(cur.Height * side);
        int x = r.Next(0, cur.Width - w + 1), y = r.Next(0, cur.Height - h + 1);
        using var crop = new Mat(cur, new Rect(x, y, w, h));
        var res = new Mat(); Cv2.Resize(crop, res, new Size(cur.Width, cur.Height), 0, 0, InterpolationFlags.Cubic); cur.Dispose();
        double delta = (r.Next(2) == 0 ? -1 : 1) * (14 + r.Next(30)), gain = 0.85 + r.NextDouble() * 0.3;
        res.ConvertTo(res, MatType.CV_8UC3, gain, delta);
        if (r.Next(2) == 0) AddNoise(res, r, 6 + r.Next(9));
        var b = Jpeg(res, 88); res.Dispose(); return b;
    }

    static Mat Scene(Random r)
    {
        const int W = 640, H = 480;
        using var corners = new Mat(2, 2, MatType.CV_8UC3);
        for (int yy = 0; yy < 2; yy++) for (int xx = 0; xx < 2; xx++) corners.Set(yy, xx, new Vec3b((byte)r.Next(256), (byte)r.Next(256), (byte)r.Next(256)));
        var m = new Mat(); Cv2.Resize(corners, m, new Size(W, H), 0, 0, InterpolationFlags.Linear);
        int shapes = 8 + r.Next(18);
        for (int s = 0; s < shapes; s++)
        {
            var col = new Scalar(r.Next(256), r.Next(256), r.Next(256));
            switch (r.Next(4))
            {
                case 0: Cv2.Rectangle(m, new Rect(r.Next(W - 40), r.Next(H - 40), 20 + r.Next(220), 20 + r.Next(160)), col, r.Next(2) == 0 ? -1 : 2 + r.Next(5)); break;
                case 1: Cv2.Circle(m, new Point(r.Next(W), r.Next(H)), 10 + r.Next(110), col, r.Next(2) == 0 ? -1 : 2 + r.Next(5)); break;
                case 2: Cv2.Line(m, new Point(r.Next(W), r.Next(H)), new Point(r.Next(W), r.Next(H)), col, 1 + r.Next(8)); break;
                default: Cv2.Ellipse(m, new Point(r.Next(W), r.Next(H)), new Size(15 + r.Next(130), 10 + r.Next(90)), r.Next(180), 0, 360, col, r.Next(2) == 0 ? -1 : 3); break;
            }
        }
        if (r.Next(3) == 0) AddNoise(m, r, 8 + r.Next(14));
        return m;
    }

    sealed record Src(string[] Lfw, string[] Bg);

    static Mat FacePatch(string file, Random r, int size)
    {
        using var m = Cv2.ImRead(file);
        if (m.Empty()) return new Mat(size, size, MatType.CV_8UC3, new Scalar(128, 128, 128));
        int c = 150; int x = Math.Max(0, (m.Width - c) / 2), y = Math.Max(0, (m.Height - c) / 2);
        using var crop = new Mat(m, new Rect(x, y, Math.Min(c, m.Width - x), Math.Min(c, m.Height - y)));
        var p = new Mat(); Cv2.Resize(crop, p, new Size(size, size), 0, 0, InterpolationFlags.Cubic); return p;
    }

    static void Paste(Mat canvas, Mat patch, int px, int py)
    {
        px = Math.Clamp(px, 0, canvas.Width - patch.Width); py = Math.Clamp(py, 0, canvas.Height - patch.Height);
        using var mask = new Mat(patch.Size(), MatType.CV_32FC1, Scalar.All(0));
        Cv2.Ellipse(mask, new Point(patch.Width / 2, patch.Height / 2), new Size(patch.Width / 2 - 2, patch.Height / 2 - 2), 0, 0, 360, Scalar.All(1), -1);
        Cv2.GaussianBlur(mask, mask, new Size(0, 0), Math.Max(1.0, patch.Width / 25.0));
        using var roi = new Mat(canvas, new Rect(px, py, patch.Width, patch.Height));
        using var pf = new Mat(); patch.ConvertTo(pf, MatType.CV_32FC3);
        using var rf = new Mat(); roi.ConvertTo(rf, MatType.CV_32FC3);
        using var m3 = new Mat(); Cv2.Merge(new[] { mask, mask, mask }, m3);
        using var d = new Mat(); Cv2.Subtract(pf, rf, d); Cv2.Multiply(d, m3, d); Cv2.Add(rf, d, rf);
        rf.ConvertTo(roi, MatType.CV_8UC3);
    }

    static byte[] Large(Src s, Random r, out int orientation)
    {
        bool portrait = r.Next(100) < 20; orientation = portrait ? 6 : 1;
        int W = portrait ? 2000 : 3000, H = portrait ? 3000 : 2000;
        if (r.Next(3) == 0) { W = (int)(W * 0.6); H = (int)(H * 0.6); }      // not every "large" photo is 6 MP
        using var bg0 = Cv2.ImRead(s.Bg[r.Next(s.Bg.Length)], ImreadModes.Color);
        var canvas = new Mat();
        if (bg0.Empty()) canvas = new Mat(H, W, MatType.CV_8UC3, new Scalar(90, 120, 90));
        else { double k = Math.Max((double)W / bg0.Width, (double)H / bg0.Height); using var rs = new Mat(); Cv2.Resize(bg0, rs, new Size((int)Math.Ceiling(bg0.Width * k), (int)Math.Ceiling(bg0.Height * k)), 0, 0, InterpolationFlags.Area); rs[new Rect(0, 0, W, H)].CopyTo(canvas); }
        int faces = 3 + r.Next(4);
        for (int f = 0; f < faces; f++)
        {
            int size = (int)(Math.Min(W, H) * (0.07 + r.NextDouble() * 0.13));
            using var patch = FacePatch(s.Lfw[r.Next(s.Lfw.Length)], r, size);
            Paste(canvas, patch, r.Next(W - size), r.Next(H - size));
        }
        Mat outM = canvas;
        if (portrait) { outM = new Mat(); Cv2.Rotate(canvas, outM, RotateFlags.Rotate90Counterclockwise); canvas.Dispose(); }     // stored sideways; EXIF orientation 6 turns it upright again
        var jpg = Jpeg(outM, 80); outM.Dispose();
        return portrait ? WithOrientation(jpg, 6) : jpg;
    }

    /// <summary>Inserts a minimal EXIF APP1 segment holding only the orientation tag right after the JPEG start marker.</summary>
    public static byte[] WithOrientation(byte[] jpg, int orientation)
    {
        var tiff = new byte[] { (byte)'I', (byte)'I', 0x2A, 0, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0 };
        var head = new byte[] { (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0 };
        int len = 2 + head.Length + tiff.Length;
        using var ms = new MemoryStream(jpg.Length + len + 4);
        ms.Write(jpg, 0, 2); ms.WriteByte(0xFF); ms.WriteByte(0xE1); ms.WriteByte((byte)(len >> 8)); ms.WriteByte((byte)len); ms.Write(head); ms.Write(tiff); ms.Write(jpg, 2, jpg.Length - 2);
        return ms.ToArray();
    }

    static byte[] TinyImage(Random r, bool png)
    {
        int w = 1 + r.Next(24), h = 1 + r.Next(24);
        using var m = new Mat(h, w, MatType.CV_8UC3, new Scalar(r.Next(256), r.Next(256), r.Next(256)));
        for (int i = 0; i < 4; i++) Cv2.Circle(m, new Point(r.Next(w), r.Next(h)), 1 + r.Next(6), new Scalar(r.Next(256), r.Next(256), r.Next(256)), -1);
        return png ? Png(m) : Jpeg(m, 80);
    }

    static void WriteAtomic(string dest, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var tmp = dest + ".gen-tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, dest, true);
    }

    public static int Run(string[] a)
    {
        int n = int.Parse(Arg(a, "--count", "1000")); int seed = int.Parse(Arg(a, "--seed", "51"));
        var outDir = Arg(a, "--out", Path.Combine(Root, n.ToString()));
        var lfwDir = Arg(a, "--lfw", @"C:\dev\dupscout-v5\faces\lfw"); var bgDir = Arg(a, "--bg", @"C:\dev\dupscout-testdata\sources\images\commons-mixed");
        int threads = int.Parse(Arg(a, "--threads", "8")); double maxGb = double.Parse(Arg(a, "--max-gb", "12"));
        if (n < 200) { Console.Error.WriteLine("--count must be at least 200"); return 3; }
        if (!Path.GetFullPath(outDir).StartsWith(Root, StringComparison.OrdinalIgnoreCase) && !a.Contains("--anywhere")) { Console.Error.WriteLine($"--out must be under {Root} (or pass --anywhere)"); return 3; }
        var lib = Path.Combine(outDir, "library"); Directory.CreateDirectory(lib);
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(outDir))!).AvailableFreeSpace / 1073741824.0;
        double estGb = n * 0.085 / 1024.0 * 1.0;       // measured average later; start from 85 KB per file as the planning figure
        if (free < estGb + 8) { Console.Error.WriteLine($"not enough free disk: {free:0.0} GB free, about {estGb:0.0} GB needed plus 8 GB reserve"); return 4; }
        Console.WriteLine($"scalegen: {n} files, seed {seed}, out {lib}, free disk {free:0.0} GB, planning estimate {estGb:0.0} GB");

        var lfw = Directory.GetDirectories(lfwDir).OrderBy(d => d, StringComparer.Ordinal).SelectMany(d => Directory.GetFiles(d, "*.jpg").OrderBy(f => f, StringComparer.Ordinal)).ToArray();
        var rr = new Random(seed ^ 0x5151); for (int i = lfw.Length - 1; i > 0; i--) { int j = rr.Next(i + 1); (lfw[i], lfw[j]) = (lfw[j], lfw[i]); }
        var bg = Directory.GetFiles(bgDir, "*.jpg", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToArray();
        if (lfw.Length == 0 || bg.Length == 0) { Console.Error.WriteLine("LFW or background source folder is empty"); return 3; }
        var src = new Src(lfw, bg);
        var plan = MakePlan(n, seed);
        foreach (var f in Directory.EnumerateFiles(lib, "*.gen-tmp", SearchOption.AllDirectories)) File.Delete(f);   // unfinished writes of an interrupted run (only our own temporary files, inside the library folder)
        var sw = Stopwatch.StartNew(); int done = 0, skipped = 0; long bytes = 0;
        var paths = new string[n];
        void Item(int i)
        {
            var k = plan.Kinds[i]; var r = Rng(seed, (int)k + 1, i);
            string srcExt = "jpg";
            if (k is Kind.Copy) srcExt = Path.GetExtension(RelPath(plan, plan.SrcOf[i])).TrimStart('.');
            var dest = Path.Combine(lib, RelPath(plan, i, srcExt)); paths[i] = dest;
            if (File.Exists(dest)) { Interlocked.Increment(ref skipped); return; }
            byte[] bytes_;
            switch (k)
            {
                case Kind.Lfw:
                {
                    int rank = plan.Rank[i]; var f = lfw[rank % lfw.Length]; int variant = rank / lfw.Length;
                    byte[] b = variant == 0 ? File.ReadAllBytes(f) : LfwVariant(f, r);
                    if (dest.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) { using var m = Cv2.ImDecode(b, ImreadModes.Color); b = Png(m); }
                    bytes_ = b; break;
                }
                case Kind.Scene: { using var m = Scene(r); bytes_ = dest.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? Png(m) : Jpeg(m, 85); break; }
                case Kind.Large: bytes_ = Large(src, r, out _); break;
                case Kind.Tiny: bytes_ = TinyImage(r, dest.EndsWith(".png")); break;
                case Kind.Zero: bytes_ = Array.Empty<byte>(); break;
                case Kind.Corrupt: { var b = new byte[2000 + r.Next(30000)]; r.NextBytes(b); b[0] = 0xFF; b[1] = 0xD8; bytes_ = b; break; }     // starts like a JPEG, then garbage
                case Kind.Trunc: { var b = File.ReadAllBytes(lfw[r.Next(lfw.Length)]); bytes_ = b.AsSpan(0, (int)(b.Length * (0.35 + r.NextDouble() * 0.3))).ToArray(); break; }
                case Kind.BadExt: bytes_ = File.ReadAllBytes(lfw[r.Next(lfw.Length)]); break;
                case Kind.DupName: bytes_ = File.ReadAllBytes(lfw[r.Next(lfw.Length)]); break;
                case Kind.Copy: bytes_ = File.ReadAllBytes(paths[plan.SrcOf[i]] ?? Path.Combine(lib, RelPath(plan, plan.SrcOf[i]))); break;
                default:    // Reenc: re-encode / resize an existing picture (never the same bytes)
                {
                    using var m = Cv2.ImRead(Path.Combine(lib, RelPath(plan, plan.SrcOf[i])), ImreadModes.Color);
                    if (m.Empty()) { bytes_ = Array.Empty<byte>(); break; }
                    double scale = r.Next(3) == 0 ? 1.0 : 0.45 + r.NextDouble() * 0.45; using var rs = new Mat();
                    if (scale < 1) Cv2.Resize(m, rs, new Size(Math.Max(8, (int)(m.Width * scale)), Math.Max(8, (int)(m.Height * scale))), 0, 0, InterpolationFlags.Area); else m.CopyTo(rs);
                    bytes_ = Jpeg(rs, 45 + r.Next(35)); break;
                }
            }
            WriteAtomic(dest, bytes_); Interlocked.Add(ref bytes, bytes_.Length);
            int d = Interlocked.Increment(ref done); if (d % 5000 == 0) Console.WriteLine($"  {d} written, {sw.Elapsed.TotalSeconds:0}s");
        }
        // pass 1: everything that needs no other generated file (large photos use fewer threads: 3000x2000 pixels each)
        var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(threads, 1, 12) };
        var bigPo = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(threads / 2, 1, 6) };
        var first = Enumerable.Range(0, n).Where(i => plan.Kinds[i] is not (Kind.Copy or Kind.Reenc)).ToArray();
        Parallel.ForEach(first.Where(i => plan.Kinds[i] != Kind.Large), po, Item);
        Parallel.ForEach(first.Where(i => plan.Kinds[i] == Kind.Large), bigPo, Item);
        // pass 2: copies and re-encodes of pictures that now exist
        Parallel.ForEach(Enumerable.Range(0, n).Where(i => plan.Kinds[i] is Kind.Copy or Kind.Reenc), po, Item);
        var files = Directory.EnumerateFiles(lib, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f)).ToList();
        long total = files.Sum(f => f.Length);
        var counts = plan.Kinds.GroupBy(k => k.ToString()).ToDictionary(g => g.Key, g => g.Count());
        File.WriteAllText(Path.Combine(outDir, "manifest.json"), JsonSerializer.Serialize(new { count = n, seed, files = files.Count, bytes = total, folders = Directory.EnumerateDirectories(lib, "*", SearchOption.AllDirectories).Count(), kinds = counts, sources = "LFW (public, research use, not redistributed) + Commons backgrounds", generated = DateTime.UtcNow }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"scalegen done: {files.Count} files ({done} new, {skipped} already there), {total / 1048576.0:0} MB, {sw.Elapsed.TotalSeconds:0}s; kinds: {string.Join(", ", counts.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}"))}");
        if (total / 1073741824.0 > maxGb) { Console.Error.WriteLine($"library is {total / 1073741824.0:0.0} GB, over the {maxGb} GB limit"); return 5; }
        return files.Count == n ? 0 : 6;
    }
}
