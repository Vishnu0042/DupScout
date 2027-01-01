using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;
using OpenCvSharp;

namespace DupScout.Accuracy;

/// <summary>
/// 5.2 performance audit tools.
///   benchgen  --out DIR --set A|B|C|D|E|F [--photos SRC_DIR] [--seed N]   deterministic benchmark datasets (generated or derived from the public test photos; nothing personal)
///   stagebench --folder DIR --db DIR [--hdd] [--mode balanced|powersaver|high] [--exact-only] [--runs N] [--truth] [--label L] [--json FILE]
///              runs the production ScanEngine (run 1 = cold on a fresh database, later runs = warm) and reports per scan step: wall time, process CPU,
///              bytes read / written by this process (GetProcessIoCounters: includes reads served from the Windows cache), peak working set; checks that
///              the overall progress never goes backwards or reaches 100 % early; with --truth, compares the exact groups with an independent SHA-256 grouping.
/// </summary>
public static class StageBench
{
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [DllImport("kernel32.dll")] private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters c);
    private static IoCounters Io() { GetProcessIoCounters(Process.GetCurrentProcess().Handle, out var c); return c; }
    private static double Cpu() => Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds;

    public sealed record StageRow(string Step, double Seconds, double CpuSeconds, double CpuPercentOfMachine, double ReadMB, double WriteMB, long PeakWsMB);
    public sealed record RunResult(string Label, int Run, double Seconds, double CpuSeconds, double ReadMB, double WriteMB, long PeakWsMB, long Files, int Exact, int Similar,
        long Errors, bool ProgressBackwards, bool Early100, List<StageRow> Steps, string? Truth);

    // ------------------------------------------------------------------ stagebench
    public static int Run(string[] a)
    {
        string? folder = Cli.Opt(a, "--folder"), dbDir = Cli.Opt(a, "--db");
        if (folder == null || dbDir == null || !Directory.Exists(folder)) { Console.Error.WriteLine("need --folder <dir> --db <new dir>"); return 3; }
        if (Directory.Exists(dbDir) && Directory.EnumerateFileSystemEntries(dbDir).Any()) { Console.Error.WriteLine("--db must be a new or empty folder (cold run)"); return 3; }
        int runs = int.Parse(Cli.Opt(a, "--runs") ?? "2");
        string label = Cli.Opt(a, "--label") ?? Path.GetFileName(folder.TrimEnd('\\'));
        var o = new ScanOptions { Roots = { folder } };
        o.Performance.HddFriendly = Cli.Flag(a, "--hdd");
        o.Performance.Mode = (Cli.Opt(a, "--mode") ?? "balanced") switch { "powersaver" => PerformanceMode.PowerSaver, "high" => PerformanceMode.HighPerformance, _ => PerformanceMode.Balanced };
        if (Cli.Flag(a, "--exact-only")) { o.AnalyzeImages = o.AnalyzeVideos = o.AnalyzeAudio = o.AnalyzeDocuments = o.AnalyzeArchives = false; }
        Directory.CreateDirectory(dbDir);
        var db = new Database(Path.Combine(dbDir, "bench.db")); using var store = new Store(db);
        var engine = new ScanEngine(store, NullLog.Instance, new ToolLocator(), AnalyzerRegistry.Discover());
        var results = new List<RunResult>();
        Dictionary<string, List<string>>? truth = Cli.Flag(a, "--truth") ? Truth(folder) : null;
        for (int run = 1; run <= runs; run++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var r = One(engine, store, o, label, run, truth);
            results.Add(r); Print(r);
        }
        if (Cli.Opt(a, "--json") is { } json)
        {
            var all = File.Exists(json) ? JsonSerializer.Deserialize<List<RunResult>>(File.ReadAllText(json)) ?? new() : new List<RunResult>();
            all.AddRange(results); File.WriteAllText(json, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
        }
        return results.Any(r => r.ProgressBackwards || r.Early100 || (r.Truth != null && r.Truth != "ok")) ? 1 : 0;
    }

    private sealed class Sync(Action<ScanProgress> f) : IProgress<ScanProgress> { public void Report(ScanProgress p) => f(p); }

    private static RunResult One(ScanEngine engine, Store store, ScanOptions o, string label, int run, Dictionary<string, List<string>>? truth)
    {
        var sw = Stopwatch.StartNew(); var io0 = Io(); double cpu0 = Cpu();
        var marks = new List<(string Step, double T, double Cpu, IoCounters Io)>(); string last = "";
        long peak = 0, stagePeak = 0; var peaks = new List<long>();
        double prev = 0; bool back = false, early = false; object gate = new();
        var sink = new Sync(p =>
        {
            lock (gate)
            {
                if (p.Overall < prev - 1e-9) back = true; prev = p.Overall;
                if (p.Stage != ScanStage.Done && p.Overall >= 1.0) early = true;
                var key = p.Stage is ScanStage.Done or ScanStage.Cancelled or ScanStage.Failed ? p.Stage.ToString() : p.PhaseTitle;
                if (key.Length > 0 && key != last) { if (marks.Count > 0) { peaks.Add(stagePeak); } stagePeak = 0; marks.Add((key, sw.Elapsed.TotalSeconds, Cpu(), Io())); last = key; }
            }
        });
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () => { var pr = Process.GetCurrentProcess(); while (!stop.IsCancellationRequested) { pr.Refresh(); long ws = pr.WorkingSet64; lock (gate) { peak = Math.Max(peak, ws); stagePeak = Math.Max(stagePeak, ws); } await Task.Delay(100); } });
        var s = engine.RunAsync(o, sink).GetAwaiter().GetResult();
        double secs = sw.Elapsed.TotalSeconds; var io1 = Io(); double cpu1 = Cpu();
        stop.Cancel(); sampler.Wait();
        lock (gate) peaks.Add(stagePeak);
        var steps = new List<StageRow>();
        for (int i = 0; i < marks.Count; i++)
        {
            var (step, t, c, io) = marks[i];
            double t2 = i + 1 < marks.Count ? marks[i + 1].T : secs, c2 = i + 1 < marks.Count ? marks[i + 1].Cpu : cpu1; var io2 = i + 1 < marks.Count ? marks[i + 1].Io : io1;
            if (step is "Done") continue;
            double dt = Math.Max(1e-6, t2 - t);
            steps.Add(new StageRow(step, t2 - t, c2 - c, 100 * (c2 - c) / dt / Environment.ProcessorCount, (io2.ReadBytes - io.ReadBytes) / 1048576.0, (io2.WriteBytes - io.WriteBytes) / 1048576.0, (i < peaks.Count ? peaks[i] : 0) / 1048576));
        }
        string? verdict = null;
        if (truth != null) verdict = CheckTruth(store, s.ScanId, truth);
        return new RunResult(label + (o.Performance.HddFriendly ? " [HDD]" : ""), run, secs, cpu1 - cpu0, (io1.ReadBytes - io0.ReadBytes) / 1048576.0, (io1.WriteBytes - io0.WriteBytes) / 1048576.0, peak / 1048576,
            s.FilesIndexed, s.ExactGroups, s.SimilarGroups, s.Errors, back, early, steps, verdict);
    }

    private static void Print(RunResult r)
    {
        Console.WriteLine($"\n## {r.Label}, run {r.Run} ({(r.Run == 1 ? "cold" : "warm")}): {r.Seconds:F1} s, {r.Files:N0} files ({r.Files / Math.Max(0.001, r.Seconds):N0}/s), CPU {r.CpuSeconds:F1} s, " +
                          $"read {r.ReadMB:N0} MB, written {r.WriteMB:N0} MB, peak WS {r.PeakWsMB:N0} MB, exact {r.Exact}, similar {r.Similar}, errors {r.Errors}, " +
                          $"progress backwards {r.ProgressBackwards}, 100% early {r.Early100}{(r.Truth != null ? ", exact vs SHA-256 truth: " + r.Truth : "")}");
        Console.WriteLine("| Step | s | CPU s | CPU % of machine | read MB | written MB | peak WS MB |");
        Console.WriteLine("|---|---|---|---|---|---|---|");
        foreach (var s in r.Steps) Console.WriteLine($"| {s.Step} | {s.Seconds:F2} | {s.CpuSeconds:F1} | {s.CpuPercentOfMachine:F0} | {s.ReadMB:N1} | {s.WriteMB:N1} | {s.PeakWsMB:N0} |");
    }

    /// <summary>Independent ground truth: SHA-256 of every non-empty file (read-only), grouped. Hidden and system files are skipped like the scan's defaults.</summary>
    private static Dictionary<string, List<string>> Truth(string folder)
    {
        var sw = Stopwatch.StartNew();
        var files = new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint })
            .Where(f => f.Length > 0).ToList();
        var bag = new System.Collections.Concurrent.ConcurrentBag<(string Sha, string Path)>();
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 4 }, f =>
        {
            try { using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20); bag.Add((Convert.ToHexString(SHA256.HashData(s)), f.FullName)); } catch { }
        });
        var groups = bag.GroupBy(x => x.Sha).Where(g => g.Count() > 1).ToDictionary(g => g.Key, g => g.Select(x => x.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList());
        Console.WriteLine($"truth: {files.Count:N0} files hashed independently in {sw.Elapsed.TotalSeconds:F1} s, {groups.Count:N0} groups of identical content");
        return groups;
    }

    private static string CheckTruth(Store store, long scanId, Dictionary<string, List<string>> truth)
    {
        var got = store.QueryGroups(new GroupQuery { ScanId = scanId, Take = 1_000_000 }).Select(g => store.LoadGroup(g.Id)!).Where(g => g.Kind == GroupKind.Exact)
            .Select(g => string.Join("|", g.Members.Select(m => m.File.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var want = truth.Values.Select(v => string.Join("|", v)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int missing = want.Count(w => !got.Contains(w)), extra = got.Count(g => !want.Contains(g));
        return missing == 0 && extra == 0 ? "ok" : $"MISMATCH: {missing} true groups not reported exactly, {extra} reported groups not in truth (of {want.Count})";
    }

    // ------------------------------------------------------------------ benchgen
    public static int Gen(string[] a)
    {
        string? outDir = Cli.Opt(a, "--out"); string set = (Cli.Opt(a, "--set") ?? "").ToUpperInvariant();
        if (outDir == null || set.Length != 1) { Console.Error.WriteLine("need --out DIR --set A..F"); return 3; }
        if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any()) { Console.Error.WriteLine("--out must be new or empty"); return 3; }
        Directory.CreateDirectory(outDir);
        int seed = int.Parse(Cli.Opt(a, "--seed") ?? "52");
        var sw = Stopwatch.StartNew();
        switch (set)
        {
            case "A": SmallFiles(outDir, seed); break;
            case "B": LargeFiles(outDir, seed); break;
            case "C": Photos(outDir, Cli.Opt(a, "--photos") ?? throw new ArgumentException("--photos SRC"), seed, Cli.Flag(a, "--map-only")); break;
            case "D": Mixed(outDir, seed); break;
            case "E": Blobs(outDir, seed, 15_000, dupShare: 0.5, sharedSizes: false); break;
            case "F": Blobs(outDir, seed, 15_000, dupShare: 0, sharedSizes: true); break;
            default: Console.Error.WriteLine("unknown set"); return 3;
        }
        var all = Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f).Length).ToList();
        Console.WriteLine($"set {set}: {all.Count:N0} files, {all.Sum() / 1048576.0:N0} MB in {sw.Elapsed.TotalSeconds:F0} s -> {outDir}");
        return 0;
    }

    private static string Dir(string root, Random r, int folders) => Path.Combine(root, $"f{r.Next(folders):D3}", $"s{r.Next(8)}");
    private static void Write(string path, byte[] data) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, data); }
    private static byte[] Rand(Random r, int n) { var b = new byte[n]; r.NextBytes(b); return b; }

    /// <summary>A: 60,000 files of 0.5-8 KB in 200 folders; 1,200 exact twin pairs; 4,000 files share a size with another file but not their content.</summary>
    private static void SmallFiles(string root, int seed)
    {
        var r = new Random(seed); var sizes = new List<int>();
        for (int i = 0; i < 60_000; i++)
        {
            int n = 512 + r.Next(7680);
            byte[] d;
            if (i % 50 == 1) { d = File.ReadAllBytes(sizesPath[^1]); }               // twin of the previous file
            else if (i % 15 == 2 && sizes.Count > 0) d = Rand(r, sizes[r.Next(sizes.Count)]);   // same size, other content
            else d = Rand(r, n);
            var p = Path.Combine(Dir(root, r, 200), $"file{i:D5}.dat"); Write(p, d); sizes.Add(d.Length); sizesPath.Add(p);
        }
        sizesPath.Clear();
    }
    private static readonly List<string> sizesPath = new();

    /// <summary>B: six 400 MB files: an identical pair, two same-size files differing in one byte (middle; last), and an identical pair of another size.</summary>
    private static void LargeFiles(string root, int seed)
    {
        var r = new Random(seed); const int Mb = 400;
        void Big(string name, Func<long, byte>? patch = null, int baseSeed = 1, int mb = Mb)
        {
            var p = Path.Combine(root, name); using var f = new FileStream(p, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
            var rr = new Random(baseSeed); var buf = new byte[1 << 20];
            for (int i = 0; i < mb; i++) { rr.NextBytes(buf); if (patch != null) for (int k = 0; k < buf.Length; k++) { long off = (long)i * buf.Length + k; byte x = patch(off); if (x != 0) buf[k] ^= x; } f.Write(buf); }
        }
        long mid = (long)Mb * 1048576 / 2, end = (long)Mb * 1048576 - 1;
        Big("pair-a.bin"); Big("pair-b.bin");
        Big("one-byte-middle.bin", off => off == mid ? (byte)1 : (byte)0);
        Big("one-byte-last.bin", off => off == end ? (byte)1 : (byte)0);
        Big("other-a.bin", null, 2, 300); Big("other-b.bin", null, 2, 300);
    }

    /// <summary>C: a photo collection derived from the public test photos: each source cut into 2x2 tiles (different pictures of one scene), saved as ~2400 px JPEGs
    /// in event folders; 10 % exact copies elsewhere, 10 % half-size re-encodes, 5 % quality-60 re-encodes.</summary>
    private static void Photos(string root, string src, int seed, bool mapOnly = false)
    {
        var r = new Random(seed);
        var srcs = Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories).Where(f => new[] { ".jpg", ".jpeg", ".png", ".tif", ".tiff" }.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.Ordinal).ToList();
        var made = new List<string>(); int n = 0;
        foreach (var s in srcs)
        {
            using var img = Cv2.ImRead(s, ImreadModes.Color);
            if (img.Empty() || img.Width < 800 || img.Height < 600) continue;
            int tw = img.Width / 2, th = img.Height / 2;
            for (int ty = 0; ty < 2; ty++) for (int tx = 0; tx < 2; tx++)
            {
                using var tile = new Mat(img, new Rect(tx * tw, ty * th, tw, th));
                double k = Math.Min(1.0, 2400.0 / Math.Max(tw, th));
                using var o = new Mat(); if (k < 1) Cv2.Resize(tile, o, new Size(), k, k, InterpolationFlags.Area); else tile.CopyTo(o);
                var p = Path.Combine(root, $"{2010 + n % 12}", $"event{n % 37:D2}", $"IMG_{++n:D5}.jpg");
                if (mapOnly) { Console.WriteLine($"IMG_{n:D5} <- tile {ty * 2 + tx} of {Path.GetRelativePath(src, s)}"); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                Cv2.ImWrite(p, o, new ImageEncodingParam(ImwriteFlags.JpegQuality, 90)); made.Add(p);
            }
        }
        if (mapOnly) return;
        foreach (var p in made.ToList())
        {
            double x = r.NextDouble();
            if (x < 0.10) { var d = Path.Combine(root, "copies", $"backup{r.Next(20)}", Path.GetFileName(p)); Directory.CreateDirectory(Path.GetDirectoryName(d)!); if (!File.Exists(d)) File.Copy(p, d); }
            else if (x < 0.20) { using var m = Cv2.ImRead(p); using var h = new Mat(); Cv2.Resize(m, h, new Size(), 0.5, 0.5, InterpolationFlags.Area); Cv2.ImWrite(Path.Combine(root, "shared", $"small_{Path.GetFileName(p)}").Also(), h, new ImageEncodingParam(ImwriteFlags.JpegQuality, 85)); }
            else if (x < 0.25) { using var m = Cv2.ImRead(p); Cv2.ImWrite(Path.Combine(root, "shared", $"q60_{Path.GetFileName(p)}").Also(), m, new ImageEncodingParam(ImwriteFlags.JpegQuality, 60)); }
        }
    }
    private static string Also(this string p) { Directory.CreateDirectory(Path.GetDirectoryName(p)!); return p; }

    /// <summary>D: documents and media: 400 text documents (copies, light edits, unrelated), 30 sounds + copies + MP3 re-encodes, 12 videos + copies + downscaled re-encodes, 60 ZIPs (some identical content in another order).</summary>
    private static void Mixed(string root, int seed)
    {
        var r = new Random(seed);
        string[] words = "the of and to in report budget region quarterly approved committee meeting project review figures customer delivery update schedule risk plan".Split(' ');
        string Para(Random rr, int n) => string.Join(' ', Enumerable.Range(0, n).Select(_ => words[rr.Next(words.Length)])) + ".";
        for (int i = 0; i < 200; i++)
        {
            var rr = new Random(seed * 1000 + i); var text = string.Join("\n\n", Enumerable.Range(0, 30 + rr.Next(60)).Select(_ => Para(rr, 12 + rr.Next(30))));
            var p = Path.Combine(root, "docs", $"d{i % 10}", $"doc{i:D3}.txt").Also(); File.WriteAllText(p, text);
            if (i % 4 == 0) File.WriteAllText(Path.Combine(root, "docs", "copies", $"copy of doc{i:D3}.txt").Also(), text);
            if (i % 4 == 1) File.WriteAllText(Path.Combine(root, "docs", "edits", $"doc{i:D3} v2.txt").Also(), text.Replace(" the ", " a ").Insert(text.Length / 2, "\n\nAn added paragraph about the delivery schedule."));
        }
        var ff = new ToolLocator().Ffmpeg;
        if (ff != null)
        {
            void F(params string[] args) { var psi = new ProcessStartInfo(ff) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true }; foreach (var x in new[] { "-nostdin", "-v", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(x); using var p = Process.Start(psi)!; p.StandardError.ReadToEnd(); p.WaitForExit(); }
            for (int i = 0; i < 30; i++)
            {
                var w = Path.Combine(root, "audio", $"rec{i:D2}.wav").Also();
                F("-f", "lavfi", "-i", $"aevalsrc=sin({200 + i * 37}*2*PI*t)*0.4+sin({600 + i * 11}*2*PI*t)*0.2*sin(t*{1 + i % 5}):s=22050:d=25", w);
                if (i % 3 == 0) File.Copy(w, Path.Combine(root, "audio", "copies", $"rec{i:D2} copy.wav").Also());
                if (i % 3 == 1) F("-i", w, "-b:a", "96k", Path.Combine(root, "audio", "mp3", $"rec{i:D2}.mp3").Also());
            }
            for (int i = 0; i < 12; i++)
            {
                var v = Path.Combine(root, "video", $"clip{i:D2}.mp4").Also();
                F("-f", "lavfi", "-i", $"testsrc2=s=640x360:r=25,hue=h={i * 30}", "-t", "12", "-pix_fmt", "yuv420p", v);
                if (i % 3 == 0) File.Copy(v, Path.Combine(root, "video", "copies", $"clip{i:D2} (1).mp4").Also());
                if (i % 3 == 1) F("-i", v, "-vf", "scale=320:180", "-pix_fmt", "yuv420p", Path.Combine(root, "video", "small", $"clip{i:D2}_small.mp4").Also());
            }
        }
        for (int i = 0; i < 60; i++)
        {
            var entries = Enumerable.Range(0, 3 + i % 5).Select(k => ($"file{k}.bin", Rand(new Random(seed + i * 100 + k), 2000 + k * 900))).ToList();
            void Z(string p, IEnumerable<(string, byte[])> es) { using var fs = File.Create(p.Also()); using var z = new ZipArchive(fs, ZipArchiveMode.Create); foreach (var (n, d) in es) { using var s = z.CreateEntry(n).Open(); s.Write(d); } }
            Z(Path.Combine(root, "zips", $"z{i:D2}.zip"), entries);
            if (i % 5 == 0) Z(Path.Combine(root, "zips", "other-order", $"z{i:D2}.zip"), Enumerable.Reverse(entries));
            if (i % 5 == 1) File.Copy(Path.Combine(root, "zips", $"z{i:D2}.zip"), Path.Combine(root, "zips", "copies", $"z{i:D2}.zip").Also());
        }
    }

    /// <summary>E / F: binary files of 20-300 KB. E: half of them are copies. F: no copies at all, but half share their size with another file (the worst case for the size filter).</summary>
    private static void Blobs(string root, int seed, int count, double dupShare, bool sharedSizes)
    {
        var r = new Random(seed); var made = new List<(string Path, int Size)>();
        for (int i = 0; i < count; i++)
        {
            string p = Path.Combine(Dir(root, r, 300), $"b{i:D5}.bin");
            if (dupShare > 0 && made.Count > 0 && r.NextDouble() < dupShare) { var src = made[r.Next(made.Count)]; Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.Copy(src.Path, p); continue; }
            int size = sharedSizes && made.Count > 0 && r.NextDouble() < 0.5 ? made[r.Next(made.Count)].Size : 20_000 + r.Next(280_000);
            Write(p, Rand(r, size)); made.Add((p, size));
        }
    }
}
