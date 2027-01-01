using System.Diagnostics;
using System.IO.Compression;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

/// <summary>Extract/Match timings per content family on generated inputs (uses whatever analyzers AnalyzerRegistry finds).</summary>
static class AnalyzerBench
{
    public static void Run(string root, bool small, Action<string, string, TimeSpan, string, double> row, Func<Action, (TimeSpan, double)> run)
    {
        var tools = new ToolLocator();
        var limits = new PerformanceSettings().Resolve();
        var gate = new SemaphoreSlim(limits.MaxExternalProcesses);
        var dir = Path.Combine(root, "analyzers"); Directory.CreateDirectory(dir);
        var analyzers = AnalyzerRegistry.Discover().ToDictionary(a => a.Kind);

        void Bench(string kind, List<string> files, string label)
        {
            if (!analyzers.TryGetValue(kind, out var a) || files.Count == 0) { Console.WriteLine($"(skip {kind}: analyzer or inputs missing)"); return; }
            var recs = files.Select((p, i) => new FileRecord { Id = i + 1, Path = p, Size = new FileInfo(p).Length, Extension = Path.GetExtension(p).ToLowerInvariant(), ModifiedUtc = DateTime.UtcNow, Category = a.Category }).ToList();
            FeatureResult? Ex(FileRecord f) => a.Extract(new AnalysisInput { File = f, Tools = tools, Log = NullLog.Instance, Limits = limits, ExternalProcessGate = gate }, default);
            Ex(recs[0]);                                                     // warm-up (JIT, codec init)
            var feats = new FeatureItem?[recs.Count];
            var (t, cpu) = run(() => { for (int i = 0; i < recs.Count; i++) { var r = Ex(recs[i]); if (r != null) feats[i] = new FeatureItem(recs[i].Id, recs[i], r.Data); } });
            row("analyzer:" + kind, $"extract sequential, {label}", t, $"{t.TotalMilliseconds / recs.Count:F1} ms/file", cpu);
            var (t2, cpu2) = run(() => Parallel.ForEach(recs, new ParallelOptions { MaxDegreeOfParallelism = limits.MaxConcurrentFiles }, f => Ex(f)));
            row("analyzer:" + kind, $"extract parallel x{limits.MaxConcurrentFiles}, {label}", t2, $"{recs.Count / t2.TotalSeconds:F1} files/s", cpu2);
            var items = feats.Where(f => f != null).Select(f => f!).ToList();
            if (items.Count > 1)
            {
                IReadOnlyList<SimilarPair> pairs = Array.Empty<SimilarPair>();
                var (t3, cpu3) = run(() => pairs = a.Match(items, new MatchContext { Settings = new SimilaritySettings(), Log = NullLog.Instance }, default));
                row("analyzer:" + kind, $"match {items.Count} items ({pairs.Count} pairs)", t3, $"{items.Count / Math.Max(0.001, t3.TotalSeconds):N0} items/s", cpu3);
            }
        }

        // images: a few 12 MP JPEGs + many 1 MP PNGs (+ scaled copies so matching has real work)
        var images = new List<string>();
        Sta(() =>
        {
            int big = small ? 3 : 8, mid = small ? 30 : 150;
            for (int i = 0; i < big; i++) images.Add(SaveImage(Path.Combine(dir, $"big{i}.jpg"), 4000, 3000, i, new JpegBitmapEncoder { QualityLevel = 90 }));
            for (int i = 0; i < mid; i++) images.Add(SaveImage(Path.Combine(dir, $"mid{i}.png"), 1200, 900, 100 + i, new PngBitmapEncoder()));
        });
        Bench("image", images.Where(p => p.Contains("big")).ToList(), "12 MP JPEG");
        Bench("image", images.Where(p => p.Contains("mid")).ToList(), "1 MP PNG");

        // documents
        var docs = new List<string>();
        for (int i = 0; i < (small ? 10 : 40); i++) docs.Add(Docx(Path.Combine(dir, $"d{i}.docx"), 20_000, i));
        for (int i = 0; i < (small ? 10 : 40); i++) { var p = Path.Combine(dir, $"t{i}.txt"); File.WriteAllText(p, Words(20_000, 500 + i)); docs.Add(p); }
        Bench("document", docs, "20k-word DOCX/TXT");

        // archives
        var zips = new List<string>();
        for (int i = 0; i < (small ? 10 : 40); i++)
        {
            var p = Path.Combine(dir, $"a{i}.zip");
            using (var z = ZipFile.Open(p, ZipArchiveMode.Create)) for (int e = 0; e < 1000; e++) { using var s = z.CreateEntry($"f{(e + i * 7) % 1200}.txt").Open(); s.Write(BitConverter.GetBytes(e * 31 + i % 3)); }
            zips.Add(p);
        }
        Bench("archive", zips, "ZIP with 1000 entries");

        // audio / video via ffmpeg lavfi, only if ffmpeg exists
        if (tools.HasFfmpeg)
        {
            var aud = new List<string>(); var vid = new List<string>();
            int na = small ? 2 : 6, nv = small ? 2 : 4; int secsA = small ? 60 : 240, secsV = small ? 20 : 60;
            for (int i = 0; i < na; i++) { var p = Path.Combine(dir, $"a{i}.mp3"); Ff($"-f lavfi -i \"aevalsrc='sin(2*PI*(220+{30 * i}+20*sin(t/3))*t)*0.4+sin(2*PI*(330+{i})*t)*0.3':s=44100:d={secsA}\" -b:a 128k \"{p}\"", tools); if (File.Exists(p)) aud.Add(p); }
            for (int i = 0; i < nv; i++) { var p = Path.Combine(dir, $"v{i}.mp4"); Ff($"-f lavfi -i \"testsrc2=size=1280x720:rate=30\" -f lavfi -i \"sine=frequency={300 + i * 40}:duration={secsV}\" -t {secsV} -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac \"{p}\"", tools); if (File.Exists(p)) vid.Add(p); }
            Bench("audio", aud, $"{secsA / 60.0:F0}-min MP3");
            Bench("video", vid, $"{secsV}s 720p H.264");
        }
        else Console.WriteLine("(skip audio/video: ffmpeg not found)");
    }

    static void Sta(Action a) { var t = new Thread(() => a()); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); }

    static string SaveImage(string path, int w, int h, int seed, BitmapEncoder enc)
    {
        var r = new Random(seed);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb((byte)r.Next(256), (byte)r.Next(256), (byte)r.Next(256)), Color.FromRgb((byte)r.Next(256), (byte)r.Next(256), (byte)r.Next(256)), r.Next(180)), null, new Rect(0, 0, w, h));
            for (int i = 0; i < 40; i++)
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(200, (byte)r.Next(256), (byte)r.Next(256), (byte)r.Next(256))), null, new Point(r.Next(w), r.Next(h)), r.Next(20, w / 6), r.Next(20, h / 6));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32); rtb.Render(dv);
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path); enc.Save(fs);
        return path;
    }

    static string Words(int n, int seed)
    {
        var r = new Random(seed); var vocab = Enumerable.Range(0, 4000).Select(i => "w" + (i * 2654435761L % 1000003).ToString("x")).ToArray();
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < n; i++) { sb.Append(vocab[r.Next(vocab.Length)]).Append(i % 15 == 14 ? ".\n" : " "); }
        return sb.ToString();
    }

    static string Docx(string path, int words, int seed)
    {
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        void Put(string n, string c) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write(c); }
        Put("[Content_Types].xml", "<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
        Put("word/document.xml", "<?xml version=\"1.0\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>"
            + string.Concat(Words(words, seed).Split('\n').Select(l => $"<w:p><w:r><w:t>{l}</w:t></w:r></w:p>")) + "</w:body></w:document>");
        return path;
    }

    static void Ff(string args, ToolLocator tools)
    {
        var psi = new ProcessStartInfo(tools.Ffmpeg!, "-y -v error " + args) { CreateNoWindow = true, UseShellExecute = false };
        using var p = Process.Start(psi)!; p.WaitForExit(120_000);
    }
}
