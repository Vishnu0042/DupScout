using System.Text;
using System.Text.Json;

namespace DupScout.Accuracy;

/// <summary>Tiny synthetic stand-ins for the downloaded sources, so the whole pipeline can be exercised without real data.</summary>
public static class SynthSources
{
    public static int Run(string[] a)
    {
        var outDir = Cli.Opt(a, "--out"); if (outDir == null) return Cli.Fail("--out required");
        var root = new DataRoot(outDir);
        Create(root);
        Console.WriteLine("synthetic sources written under " + root.Sources);
        return 0;
    }

    public static Raster Pattern(int w, int h, int baseSeed, int shapeSeed)
    {
        var r = new Raster(w, h); var rb = new Random(baseSeed); var rs = new Random(shapeSeed);
        byte c1 = (byte)rb.Next(256), c2 = (byte)rb.Next(256), c3 = (byte)rb.Next(256);
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { int o = (y * w + x) * 4; r.Px[o] = (byte)(c1 * x / w); r.Px[o + 1] = (byte)(c2 * y / h); r.Px[o + 2] = (byte)((c3 + (x + y) / 4) & 255); }
        for (int s = 0; s < 25; s++)
        {
            int x0 = rs.Next(w), y0 = rs.Next(h), rw = 10 + rs.Next(w / 3), rh = 10 + rs.Next(h / 3); byte b = (byte)rs.Next(256), g = (byte)rs.Next(256), rr = (byte)rs.Next(256);
            for (int y = y0; y < Math.Min(h, y0 + rh); y++) for (int x = x0; x < Math.Min(w, x0 + rw); x++) { int o = (y * w + x) * 4; r.Px[o] = b; r.Px[o + 1] = g; r.Px[o + 2] = rr; }
        }
        return r;
    }

    public static void Create(DataRoot root)
    {
        var img = Path.Combine(root.Sources, "images", "synth"); Directory.CreateDirectory(img);
        var sets = new List<string[]>();
        for (int i = 0; i < 14; i++)
        {
            int set = i / 3;   // 14 images: 4 sets of 3 + 2 singles
            var p = Path.Combine(img, $"synth{i:00}.png");
            if (!File.Exists(p)) Pattern(320, 240, set < 4 ? 1000 + set : 5000 + i, 77 + i * 13).Save(p, Raster.Format.Png);
        }
        var setJson = Enumerable.Range(0, 4).Select(s => new { id = "synthset" + s, files = Enumerable.Range(s * 3, 3).Select(i => $"sources/images/synth/synth{i:00}.png").ToArray() }).ToArray();
        File.WriteAllText(Path.Combine(root.Sources, "SIMILAR-SETS.json"), JsonSerializer.Serialize(new { sets = setJson }));

        var tools = Tools.Discover();
        var aud = Path.Combine(root.Sources, "audio", "synth"); Directory.CreateDirectory(aud);
        var vid = Path.Combine(root.Sources, "videos", "synth"); Directory.CreateDirectory(vid);
        if (tools.Ffmpeg != null)
        {
            for (int i = 0; i < 4; i++)
            {
                var p = Path.Combine(aud, $"tone{i}.mp3");
                if (!File.Exists(p)) tools.RunFfmpeg("-f", "lavfi", "-i", $"sine=frequency={300 + i * 170}:duration=25,tremolo=f={3 + i}:d=0.6", "-f", "lavfi", "-i", $"anoisesrc=d=25:c=pink:r=44100:a=0.05:seed={i + 1}", "-filter_complex", "amix=inputs=2:duration=first", "-c:a", "libmp3lame", "-b:a", "128k", p);
            }
            for (int i = 0; i < 2; i++)
            {
                var p = Path.Combine(vid, $"clip{i}.mp4");
                if (!File.Exists(p)) tools.RunFfmpeg("-f", "lavfi", "-i", i == 0 ? "testsrc2=size=320x240:rate=15:duration=40" : "mandelbrot=size=320x240:rate=15", "-f", "lavfi", "-i", $"sine=frequency={400 + i * 90}:duration=40", "-t", "40", "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", p);
            }
        }
        var doc = Path.Combine(root.Sources, "documents", "synth"); Directory.CreateDirectory(doc);
        string[] vocab = ("time person year way day thing man world life hand part child eye woman place work week case point government company number group problem fact river stone garden window letter morning evening winter summer village captain engine bridge market lantern harbor meadow").Split(' ');
        for (int b = 0; b < 5; b++)
        {
            var p = Path.Combine(doc, $"book{b}.txt");
            if (File.Exists(p)) continue;
            var rnd = new Random(b + 11); var sb = new StringBuilder();
            sb.Append($"Title: Synthetic Book {b}\nAuthor: Author {b / 3}\n\n*** START OF THE PROJECT GUTENBERG EBOOK SYNTH {b} ***\n\n");
            for (int para = 0; para < 150; para++) { sb.Append(string.Join(' ', Enumerable.Range(0, 40 + rnd.Next(40)).Select(_ => vocab[rnd.Next(vocab.Length)]))).Append(".\n\n"); }
            sb.Append("*** END OF THE PROJECT GUTENBERG EBOOK ***\n");
            File.WriteAllText(p, sb.ToString());
        }
        var oth = Path.Combine(root.Sources, "other", "synth"); Directory.CreateDirectory(oth);
        var zp = Path.Combine(oth, "sample.zip");
        if (!File.Exists(zp)) { using var z = System.IO.Compression.ZipFile.Open(zp, System.IO.Compression.ZipArchiveMode.Create); var e = z.CreateEntry("a.txt"); using var s = new StreamWriter(e.Open()); s.Write(string.Join("\n", Enumerable.Range(0, 500).Select(i => "line " + i))); }
        Directory.CreateDirectory(root.Reports);
    }
}
