using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DupScout.Core;
using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;
using OpenCvSharp;

namespace DupScout.Accuracy;

/// <summary>
/// scalebench --folder DIR [--faces] [--phases scan,thumbs,faces,people,query,warm | restartfaces | restartscan] [--data DIR] [--fresh] [--mode power|balanced|high] [--models DIR] [--small DIR] [--label X] [--results FILE]
/// Measures the production code on a SYNTHETIC library (scalegen) against an ISOLATED scratch data directory (never %LOCALAPPDATA%\DupScout): per phase wall time, peak working set and private bytes
/// (sampled every 500 ms), average CPU (share of all logical cores), database + WAL size, bytes read / written by the process. Aborts when free RAM drops below 2 GB.
/// Without --phases: scan,thumbs,warm; with --faces: scan,thumbs,faces,people,query,warm. Phases: scan (ScanEngine, images only), thumbs (Core's ImageTools.LoadScaled: the only thumbnail path in Core), faces (PhotoIntelligence.IndexAsync, faces on), people (PeopleService.Rebuild),
/// query (the People page data path + Photos Catalog/Stats/ListImages), warm (second scan, second face index, nothing changed). restartfaces / restartscan: interrupted-and-resumed run against an
/// uninterrupted run of the same (small) library, results must be identical.
/// </summary>
public static partial class ScaleBench
{
    const string ScaleRoot = @"C:\dev\dupscout-v5\scale";
    static string Arg(string[] a, string n, string d) { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; }

    // ---------------- measuring ----------------
    [StructLayout(LayoutKind.Sequential)] struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(IntPtr h, out IoCounters c);
    [StructLayout(LayoutKind.Sequential)] struct MemStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirt, AvailVirt, AvailExt; }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemStatus s);
    public static double FreeRamMb() { var s = new MemStatus { Length = (uint)Marshal.SizeOf<MemStatus>() }; GlobalMemoryStatusEx(ref s); return s.AvailPhys / 1048576.0; }
    const double MinFreeRamMb = 2000;

    public sealed record Phase(string Name, double Secs, long PeakWsMb, long PeakPrivMb, double CpuPct, long DbMb, long WalMb, long ReadMb, long WriteMb, double MinFreeMb, string Detail);

    sealed class Meter : IDisposable
    {
        readonly Process _p = Process.GetCurrentProcess(); readonly Thread _t; volatile bool _stop; readonly string? _db;
        long _ws, _priv, _managed, _committed; double _minFree = double.MaxValue; readonly Stopwatch _sw = Stopwatch.StartNew(); readonly TimeSpan _cpu0; readonly IoCounters _io0;
        public Meter(string? dbPath)
        {
            _db = dbPath; _p.Refresh(); _cpu0 = _p.TotalProcessorTime; GetProcessIoCounters(_p.Handle, out _io0); Sample();
            _t = new Thread(() => { while (!_stop) { Thread.Sleep(500); Sample(); } }) { IsBackground = true }; _t.Start();
        }
        void Sample()
        {
            try { lock (_p) { _p.Refresh(); _ws = Math.Max(_ws, _p.WorkingSet64); _priv = Math.Max(_priv, _p.PrivateMemorySize64); _managed = Math.Max(_managed, GC.GetTotalMemory(false)); _committed = Math.Max(_committed, GC.GetGCMemoryInfo().TotalCommittedBytes); } } catch { }
            double free = FreeRamMb(); _minFree = Math.Min(_minFree, free);
            if (free < MinFreeRamMb) { Console.Error.WriteLine($"ABORT: free RAM {free:0} MB is below {MinFreeRamMb:0} MB; stopping the benchmark process (the database is crash-safe)."); Environment.Exit(9); }
        }
        public Phase Stop(string name, string detail = "")
        {
            Sample(); _stop = true; _t.Join(); _p.Refresh(); var secs = _sw.Elapsed.TotalSeconds; var cpu = _p.TotalProcessorTime - _cpu0; GetProcessIoCounters(_p.Handle, out var io1);
            long db = 0, wal = 0; if (_db != null && File.Exists(_db)) { db = new FileInfo(_db).Length; var w = _db + "-wal"; if (File.Exists(w)) wal = new FileInfo(w).Length; }
            return new Phase(name, secs, _ws >> 20, _priv >> 20, 100.0 * cpu.TotalSeconds / (secs * Environment.ProcessorCount), db >> 20, wal >> 20, (long)(io1.ReadBytes - _io0.ReadBytes) >> 20, (long)(io1.WriteBytes - _io0.WriteBytes) >> 20, _minFree, detail + (detail.Length > 0 ? "; " : "") + $"peak managed heap {_managed >> 20} MB, GC committed {_committed >> 20} MB");
        }
        public void Dispose() { _stop = true; }
    }

    sealed class SyncP<T>(Action<T> a) : IProgress<T> { public void Report(T v) => a(v); }

    static readonly List<Phase> Results = new();
    static string _label = "", _resultsFile = "";
    static void Record(Phase p)
    {
        Results.Add(p);
        Console.WriteLine($"PHASE {p.Name,-28} {p.Secs,8:0.0}s  peakWS {p.PeakWsMb,5} MB  peakPriv {p.PeakPrivMb,5} MB  cpu {p.CpuPct,4:0}%  db {p.DbMb} MB (+wal {p.WalMb})  read {p.ReadMb} MB  written {p.WriteMb} MB  minFreeRAM {p.MinFreeMb:0} MB  {p.Detail}");
        try { File.AppendAllText(_resultsFile, JsonSerializer.Serialize(new { label = _label, p.Name, p.Secs, p.PeakWsMb, p.PeakPrivMb, p.CpuPct, p.DbMb, p.WalMb, p.ReadMb, p.WriteMb, p.MinFreeMb, p.Detail, at = DateTime.Now }) + "\n"); } catch { }
    }

    static PerformanceSettings Perf(string mode) => new() { Mode = mode switch { "power" => PerformanceMode.PowerSaver, "high" => PerformanceMode.HighPerformance, _ => PerformanceMode.Balanced } };
    static ScanOptions ScanOpts(string folder, PerformanceSettings perf) => new() { Roots = { folder }, AnalyzeVideos = false, AnalyzeAudio = false, AnalyzeDocuments = false, AnalyzeArchives = false, Performance = perf };

    static void SafeDeleteScratch(string dir)
    {
        var full = Path.GetFullPath(dir);
        if (!full.StartsWith(ScaleRoot, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(@"C:\dev\dupscout-v5\v511\scale", StringComparison.OrdinalIgnoreCase) && !full.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("refusing to delete outside the scale folder: " + full);
        if (!Directory.Exists(full)) return;
        foreach (var d in Directory.EnumerateDirectories(full, "*", SearchOption.AllDirectories)) if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException("junction inside scratch folder: " + d);
        SqliteConnectionPoolClear();
        Directory.Delete(full, true);
    }
    static void SqliteConnectionPoolClear() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }

    static AppServices NewServices(string data, string models, bool importModels)
    {
        Directory.CreateDirectory(data);
        var svc = new AppServices(data);
        if (importModels)
            foreach (var id in new[] { "yunet", "sface" })
                if (!svc.Models.IsInstalled(id)) svc.Models.Import(id, Path.Combine(models, id));
        svc.Photos.Device = AiDevice.Cpu;
        return svc;
    }

    static string GcLine()
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var p = Process.GetCurrentProcess();
        return $"after GC: managed {GC.GetTotalMemory(true) >> 20} MB, GC committed {GC.GetGCMemoryInfo().TotalCommittedBytes >> 20} MB, WS {p.WorkingSet64 >> 20} MB, private {p.PrivateMemorySize64 >> 20} MB, handles {p.HandleCount}, threads {p.Threads.Count}";
    }

    /// <summary>Compacting collection including the large object heap: what the process holds once the GC gives its free regions back.</summary>
    static string ReleaseLine()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers(); GC.Collect(2, GCCollectionMode.Forced, true, true);
        return "after compacting GC: " + GcLine().Substring("after GC: ".Length);
    }

    // ---------------- entry ----------------
    public static int Run(string[] a)
    {
        var folder = Arg(a, "--folder", ""); if (folder.Length == 0 || !Directory.Exists(folder)) { Console.Error.WriteLine("need --folder <existing library>"); return 3; }
        folder = Path.GetFullPath(folder).TrimEnd('\\');
        var phases = Arg(a, "--phases", a.Contains("--faces") ? "scan,thumbs,faces,people,query,warm" : "scan,thumbs,warm").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim().ToLowerInvariant()).ToList();
        var parent = Path.GetDirectoryName(folder)!; var data = Path.GetFullPath(Arg(a, "--data", Path.Combine(parent, "bench-data")));
        var models = Arg(a, "--models", @"C:\dev\dupscout-v5\models"); var mode = Arg(a, "--mode", "balanced"); _label = Arg(a, "--label", Path.GetFileName(parent));
        _resultsFile = Arg(a, "--results", Path.Combine(parent, "scalebench-results.jsonl"));
        if (a.Contains("--fresh")) SafeDeleteScratch(data);
        FaceBlob.Encrypt = true;      // production behaviour: face templates are DPAPI-encrypted
        Console.WriteLine($"scalebench {_label}: folder {folder}, data {data}, phases {string.Join(",", phases)}, mode {mode}, free RAM {FreeRamMb():0} MB, {Environment.ProcessorCount} logical cores");
        if (FreeRamMb() < MinFreeRamMb + 500) { Console.Error.WriteLine("free RAM too low to start"); return 9; }
        var roots = new[] { folder };
        int rc = 0;
        if (phases.Contains("soak")) Soak(folder, models, Arg(a, "--data", Path.Combine(parent, "soak-data")), mode, int.Parse(Arg(a, "--cycles", "4")));
        if (phases.Contains("groupbench")) GroupBench();
        if (phases.Contains("facemem")) FaceMem(folder, models);
        if (phases.Contains("geodiag")) GeoDiag(folder);
        if (phases.Contains("detmem")) DetMem(models);
        if (phases.Contains("dpapi")) DpapiDiag();
        if (phases.Contains("restartfaces")) rc |= RestartFaces(folder, models, Arg(a, "--data", Path.Combine(parent, "restart-data")), mode);
        if (phases.Contains("restartscan")) rc |= RestartScan(folder, Arg(a, "--data", Path.Combine(parent, "restart-data")), mode, Arg(a, "--cancel-in", "read"));
        var normal = phases.Where(p => p is "repage" or "memprofile" or "memstruct" or "dbstat" or "sql" or "snapdiag" or "dropindex" or "scan" or "thumbs" or "faces" or "people" or "query" or "warm").ToList();
        if (normal.Count == 0) return rc;

        using var svc = NewServices(data, models, phases.Contains("faces") || phases.Contains("people") || phases.Contains("query") || phases.Contains("warm"));
        var dbPath = svc.Database.Path; var perf = Perf(mode);
        if (phases.Contains("dropindex")) { using var c = svc.Store.OpenRead(); Database.Exec(c, "DROP INDEX IF EXISTS features_kind"); Console.WriteLine("dropped index features_kind (to measure the pre-5.1 behaviour with an older build on this copy)"); }
        if (phases.Contains("sql")) SqlDiag(svc, folder);
        if (phases.Contains("snapdiag")) SnapDiag(svc, roots);
        if (phases.Contains("memprofile")) MemProfile(svc, folder, perf, dbPath);
        if (phases.Contains("scan")) Scan(svc, folder, perf, dbPath, "scan (cold)");
        if (phases.Contains("thumbs")) Thumbs(svc, roots, dbPath);
        if (phases.Contains("memstruct")) MemStruct(svc, folder);
        if (phases.Contains("dbstat")) DbStat(dbPath);
        if (phases.Contains("repage")) RePage(dbPath, Path.Combine(Path.GetDirectoryName(dbPath)!, "repage"));
        if (phases.Contains("faces")) Faces(svc, roots, perf, dbPath, "faces (cold)");
        if (phases.Contains("people")) PeopleRebuild(svc, roots, dbPath);
        if (phases.Contains("query")) Queries(svc, roots, dbPath);
        if (phases.Contains("warm"))
        {
            if (phases.Contains("scan")) Scan(svc, folder, perf, dbPath, "scan (warm, unchanged)");
            if (phases.Contains("faces")) Faces(svc, roots, perf, dbPath, "faces (warm, nothing to do)");
        }
        Console.WriteLine(GcLine()); Console.WriteLine(ReleaseLine());
        Console.WriteLine($"data dir kept at {data}");
        return rc;
    }

    // ---------------- (a) scan ----------------
    static (ScanSummary Sum, string Stats) Scan(AppServices svc, string folder, PerformanceSettings perf, string dbPath, string name, Func<ScanProgress, bool>? cancelWhen = null, CancellationTokenSource? cts = null)
    {
        using var m = new Meter(dbPath);
        var steps = new List<(string Title, double Start)>(); var sw = Stopwatch.StartNew(); string last = "";
        var prog = new SyncP<ScanProgress>(p => { SnapHook?.Invoke(p); if (p.PhaseTitle != last) { last = p.PhaseTitle; steps.Add((p.PhaseTitle, sw.Elapsed.TotalSeconds)); } if (cancelWhen != null && cts != null && !cts.IsCancellationRequested && cancelWhen(p)) cts.Cancel(); });
        var sum = svc.Engine.RunAsync(ScanOpts(folder, perf), prog, null, cts?.Token ?? default).GetAwaiter().GetResult();
        var stats = ImageAnalyzer.LastMatchStats;
        var sb = new StringBuilder($"files {sum.FilesIndexed}, exact {sum.ExactGroups}, similar {sum.SimilarGroups}, errors {sum.Errors}{(sum.Cancelled ? ", CANCELLED" : "")}; ");
        for (int i = 0; i < steps.Count; i++) { double end = i + 1 < steps.Count ? steps[i + 1].Start : sw.Elapsed.TotalSeconds; if (steps[i].Title.Length > 0) sb.Append($"[{steps[i].Title}: {end - steps[i].Start:0.0}s] "); }
        Record(m.Stop(name, sb.ToString()));
        Console.WriteLine("    " + stats);
        if (!sum.Cancelled) { try { Console.WriteLine($"    GROUPHASH {name}: groups {Hash(CanonGroups(svc, sum.ScanId, folder, false))} / with numbers {Hash(CanonGroups(svc, sum.ScanId, folder, true))}"); } catch (Exception ex) { Console.WriteLine("    GROUPHASH failed: " + ex.Message); } }
        return (sum, stats);
    }

    // ---------------- (b) thumbnails ----------------
    static void Thumbs(AppServices svc, string[] roots, string dbPath)
    {
        var files = svc.Store.ListImages(roots); if (files.Count == 0) { Console.WriteLine("thumbs: no indexed images (run scan first)"); return; }
        int want = Math.Min(2000, files.Count); int step = Math.Max(1, files.Count / want); var sample = Enumerable.Range(0, want).Select(i => files[i * step].Path).ToList();
        using var m = new Meter(dbPath); int ok = 0, bad = 0;
        Parallel.ForEach(sample, new ParallelOptions { MaxDegreeOfParallelism = 8 }, p => { if (ImageTools.LoadScaled(p, 256) != null) Interlocked.Increment(ref ok); else Interlocked.Increment(ref bad); });
        var ph = m.Stop("thumbnails (256 px, 8 threads)", $"{want} sampled, {ok} ok, {bad} undecodable");
        Record(ph with { Detail = ph.Detail + $", {ok / ph.Secs:0} thumbnails/s" });
    }

    // ---------------- (c) faces ----------------
    static IndexSummary Faces(AppServices svc, string[] roots, PerformanceSettings perf, string dbPath, string name, double cancelAt = 0, CancellationTokenSource? cts = null)
    {
        using var m = new Meter(dbPath); int plan = 0, done = 0;
        var prog = new SyncP<IndexProgress>(p => { if (p.Stage.StartsWith("Faces")) { plan = p.Total; done = p.Done; if (cancelAt > 0 && cts != null && plan > 0 && done >= cancelAt * plan && !cts.IsCancellationRequested) cts.Cancel(); } });
        IndexSummary? sum = null; bool cancelled = false;
        try { sum = svc.Photos.IndexAsync(roots, new IndexOptions(false, false, false, true), perf, prog, cts?.Token ?? default).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { cancelled = true; }
        var ph = m.Stop(name, cancelled ? $"CANCELLED at {done}/{plan}" : $"photos {sum!.Photos}, analysed {sum.NewlyAnalysed}, from cache {sum.FromCache}, failed {sum.Failed}");
        Record(ph with { Detail = ph.Detail + (sum != null && sum.NewlyAnalysed > 0 ? $", {sum.NewlyAnalysed / ph.Secs:0.0} photos/s" : "") });
        return sum!;
    }

    // ---------------- (d) people ----------------
    static PeopleSummary PeopleRebuild(AppServices svc, string[] roots, string dbPath)
    {
        using var m = new Meter(dbPath);
        var s = svc.Photos.Groups.Rebuild(roots);
        Record(m.Stop("people rebuild", $"photos {s.Photos}, faces {s.Faces} (template {s.WithTemplate}), people {s.People}, unsorted {s.Unsorted}, to check {s.NeedsReview}, unreadable {s.Unreadable}"));
        return s;
    }

    // ---------------- (e) query latency ----------------
    static void Queries(AppServices svc, string[] roots, string dbPath)
    {
        var g = svc.Photos.Groups; var sb = new StringBuilder();
        GC.Collect(); long heap0 = GC.GetTotalMemory(true);
        double Time(string label, Func<object?> f, int warmReps = 3)
        {
            var sw = Stopwatch.StartNew(); var r = f(); double cold = sw.Elapsed.TotalMilliseconds; var w = new List<double>();
            for (int i = 0; i < warmReps; i++) { sw.Restart(); f(); w.Add(sw.Elapsed.TotalMilliseconds); }
            if (w.Count == 0) w.Add(cold); w.Sort(); string n = r is System.Collections.ICollection c ? $" ({c.Count} items)" : r is int k ? $" ({k})" : "";
            Console.WriteLine($"QUERY {label,-34} first {cold,9:0.0} ms   warm median {w[w.Count / 2],9:0.0} ms{n}");
            sb.Append($"{label} {cold:0}/{w[w.Count / 2]:0} ms; "); return cold;
        }
        using var m = new Meter(dbPath);
        g.Invalidate();      // first call builds the snapshot of all faces (decrypts every stored blob)
        var people = (IReadOnlyList<PersonItem>)g.People(roots);   // cold: builds snapshot
        Console.WriteLine($"snapshot built; managed heap grew by {(GC.GetTotalMemory(true) - heap0) >> 20} MB");
        g.Invalidate();
        Time("People() [cold snapshot]", () => g.People(roots), 0);
        Time("People()", () => g.People(roots));
        long pid = people.Count > 0 ? people[0].Id : 0;
        Time("FacesOf(largest person)", () => g.FacesOf(roots, pid));
        Time("Unsorted()", () => g.Unsorted(roots));
        Time("Suggestions()", () => g.Suggestions(roots));
        Time("ReviewQueue()", () => g.ReviewQueue(roots));
        Time("Excluded()", () => g.Excluded(roots));
        var someFace = g.FacesOf(roots, pid).FirstOrDefault();
        if (someFace != null) Time("FacesInPhoto(one photo)", () => g.FacesInPhoto(roots, someFace.Path));
        Time("UnreadablePhotos()", () => g.UnreadablePhotos(roots));
        Time("Photos.Catalog(roots, no classify)", () => svc.Photos.Catalog(roots, false));
        Time("Photos.Stats(roots)", () => svc.Photos.Stats(roots));
        Time("Store.ListImages(roots)", () => svc.Store.ListImages(roots));
        Time("Photos.FaceData()", () => { var f = svc.Photos.FaceData(); return f.FaceBoxes; });
        Time("Photos.PhotosWithFaces(roots)", () => svc.Photos.PhotosWithFaces(roots));
        Time("Store.ListPeopleRows()", () => svc.Store.ListPeopleRows());
        Time("Store.LoadFaceLinks()", () => svc.Store.LoadFaceLinks());
        Record(m.Stop("queries", sb.ToString()));
        Console.WriteLine(GcLine());
    }

    /// <summary>Diagnostic: private bytes after single-threaded analysis of pictures of different sizes (where does face-analysis memory go?).</summary>
    static void FaceMem(string folder, string models)
    {
        var det = Directory.GetFiles(models, "face_detection_yunet*.onnx", SearchOption.AllDirectories).First(); var rec = Directory.GetFiles(models, "face_recognition_sface*.onnx", SearchOption.AllDirectories).First();
        var all = Directory.GetFiles(folder, "*.jpg", SearchOption.AllDirectories);
        var big = all.Where(f => new FileInfo(f).Length > 900_000).Take(12).ToList(); var mid = all.Where(f => new FileInfo(f).Length is > 40_000 and < 200_000).Take(3).ToList(); var small = all.Where(f => new FileInfo(f).Length is > 5000 and < 30_000).Take(3).ToList();
        long Priv() { var p = Process.GetCurrentProcess(); return p.PrivateMemorySize64 >> 20; }
        Console.WriteLine($"start private {Priv()} MB");
        using var eng = new FaceEngine(det, rec);
        foreach (var f in small.Concat(mid).Concat(big))
        {
            var sw = Stopwatch.StartNew(); var r = eng.Analyse(f); long ms = sw.ElapsedMilliseconds; var dims = ExifOrient.Read(f);
            long before = Priv(); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Console.WriteLine($"  {new FileInfo(f).Length / 1024,6} KB  {ms,4} ms  faces {r?.Count}  private {before} MB, after GC {Priv()} MB");
        }
    }

    /// <summary>Diagnostic: where the time of one geometric verification goes (single thread): decode + ORB extraction, mirrored extraction, matching + RANSAC.</summary>
    static void GeoDiag(string folder)
    {
        var all = Directory.GetFiles(folder, "*.*", SearchOption.AllDirectories).Where(f => f.EndsWith(".jpg") || f.EndsWith(".png")).OrderBy(f => f, StringComparer.Ordinal).ToList();
        var rnd = new Random(3);
        foreach (var (label, pool) in new[] { ("small (LFW / scene)", all.Where(f => new FileInfo(f).Length < 300_000).ToList()), ("large (>=3 MP)", all.Where(f => new FileInfo(f).Length > 700_000).ToList()) })
        {
            var pick = pool.OrderBy(_ => rnd.Next()).Take(60).ToList(); if (pick.Count < 10) continue;
            var sw = Stopwatch.StartNew(); var feats = pick.Select(f => GeometricVerifier.Extract(f)).ToList(); double ext = sw.Elapsed.TotalMilliseconds / pick.Count;
            int usable = feats.Count(f => f != null); var fs = feats.Where(f => f != null).ToList();
            var pairs = Enumerable.Range(0, 200).Select(_ => (fs[rnd.Next(fs.Count)], fs[rnd.Next(fs.Count)])).Where(p => p.Item1 != p.Item2).ToList();
            sw.Restart(); foreach (var (a, b) in pairs) GeometricVerifier.Compare(a, b); double first = sw.Elapsed.TotalMilliseconds / pairs.Count;      // includes the mirrored extraction of b the first time
            sw.Restart(); foreach (var (a, b) in pairs) GeometricVerifier.Compare(a, b); double second = sw.Elapsed.TotalMilliseconds / pairs.Count;    // mirrored features cached
            Console.WriteLine($"GEODIAG {label}: {pick.Count} files, {usable} usable; decode+ORB extract {ext:0.0} ms per image; Compare(a,b) with fresh mirrored features {first:0.0} ms, with cached features {second:0.0} ms (matching + RANSAC); mirrored extraction ~{first - second:0.0} ms");
        }
    }

    /// <summary>Diagnostic: query plans and timings of the statements the Photos / People pages and the scan depend on, on an existing scratch database.</summary>
    static void SqlDiag(AppServices svc, string folder)
    {
        var prefix = folder.TrimEnd('\\') + "\\"; var like = prefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var stmts = new (string Name, string Sql, bool WithParam)[]
        {
            ("ListImages", "SELECT id,path,size,ext,ctime,mtime,attrs,category,quick,sha256,width,height FROM files WHERE category=1 AND (path LIKE @p ESCAPE '\\')", true),
            ("FeatureCount(people)", "SELECT COUNT(*) FROM features WHERE kind='photo-people'", false),
            ("FeatureIds(people)", "SELECT file_id FROM features WHERE kind='photo-people'", false),
            ("LoadFeatureData(people)", "SELECT file_id,data FROM features WHERE kind='photo-people'", false),
            ("LoadFeatureData(people) NOT INDEXED", "SELECT file_id,data FROM features WHERE +kind='photo-people'", false),
            ("LoadFeatureStamps(image) NOT IDX", "SELECT file_id,version,size,mtime,quick FROM features WHERE +kind='image'", false),
            ("LoadFeatureData(image) NOT INDEXED", "SELECT file_id,data FROM features WHERE +kind='image'", false),
            ("LoadFeatureStamps(image)", "SELECT file_id,version,size,mtime,quick FROM features WHERE kind='image'", false),
            ("LoadFeatureData(image)", "SELECT file_id,data FROM features WHERE kind='image'", false),
            ("face_links all", "SELECT path,face_idx,cx,cy,person_id,source,conf,csig FROM face_links", false),
            ("people rows", "SELECT id,name,created,hidden FROM people ORDER BY id", false),
            ("files by last_scan", "SELECT id,path,size,mtime FROM files WHERE last_scan=1", false),
            ("replace-auto delete (LIKE)", "SELECT COUNT(*) FROM face_links WHERE source=0 AND (path LIKE @p ESCAPE '\\')", true),
        };
        using var c = svc.Store.OpenRead();
        foreach (var (name, sql, withParam) in stmts)
        {
            var plan = new List<string>();
            using (var cmd = c.CreateCommand()) { cmd.CommandText = "EXPLAIN QUERY PLAN " + sql; if (withParam) cmd.Parameters.AddWithValue("@p", like); using var r = cmd.ExecuteReader(); while (r.Read()) plan.Add(r.GetString(3)); }
            var sw = Stopwatch.StartNew(); long rows = 0;
            using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; if (withParam) cmd.Parameters.AddWithValue("@p", like); using var r = cmd.ExecuteReader(); while (r.Read()) { rows++; for (int i = 0; i < r.FieldCount; i++) if (r.GetFieldType(i) == typeof(byte[])) _ = (byte[])r[i]; } }
            Console.WriteLine($"SQL {name,-28} {sw.Elapsed.TotalMilliseconds,8:0.0} ms  rows {rows,7}  plan: {string.Join(" | ", plan)}");
        }
    }

    /// <summary>Diagnostic: native memory of one YuNet detector per picture size versus one detector whose input size is switched.</summary>
    static void DetMem(string models)
    {
        var det = Directory.GetFiles(models, "face_detection_yunet*.onnx", SearchOption.AllDirectories).First();
        long Priv() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return Process.GetCurrentProcess().PrivateMemorySize64 >> 20; }
        var sizes = new[] { (250, 250), (640, 480), (2700, 1800), (1800, 2700), (1800, 1200), (1200, 1800), (2700, 1800) };
        long b0 = Priv(); Console.WriteLine($"DETMEM start {b0} MB");
        var rnd = new Random(1);
        Mat Img(int w, int h) { var m = new Mat(h, w, MatType.CV_8UC3); Cv2.Randu(m, Scalar.All(0), Scalar.All(255)); return m; }
        var dets = new List<FaceDetectorYN>();
        foreach (var (w, h) in sizes.Take(6))
        {
            var d = FaceDetectorYN.Create(det, "", new Size(w, h), 0.7f, 0.3f, 5000); dets.Add(d);
            using var img = Img(w, h); using var rows = new Mat(); d.Detect(img, rows);
            Console.WriteLine($"DETMEM one detector per size: after {w}x{h}: {Priv() - b0} MB above start");
        }
        foreach (var d in dets) d.Dispose(); dets.Clear(); long b1 = Priv(); Console.WriteLine($"DETMEM after disposing them: {b1 - b0} MB above start");
        var one = FaceDetectorYN.Create(det, "", new Size(250, 250), 0.7f, 0.3f, 5000);
        foreach (var (w, h) in sizes)
        {
            if (w == 250) foreach (var mi in typeof(FaceDetectorYN).GetMembers()) Console.WriteLine("DETMEM member " + mi);
            ; using var img = Img(w, h); using var rows = new Mat(); var sw = Stopwatch.StartNew(); one.Detect(img, rows);
            Console.WriteLine($"DETMEM one detector, SetInputSize {w}x{h}: {Priv() - b0} MB above start, detect {sw.ElapsedMilliseconds} ms, rows {rows.Rows}");
        }
    }

    /// <summary>Diagnostic: cost of one DPAPI decryption of a face blob, serial and with N threads (does it scale?), versus AES-GCM with an in-memory key.</summary>
    static void DpapiDiag()
    {
        var rnd = new Random(1); var faces = new List<FaceRecord>();
        float[] Emb() { var v = new float[128]; for (int i = 0; i < 128; i++) v[i] = (float)rnd.NextDouble(); return v; }
        faces.Add(new FaceRecord(.9f, .1f, .1f, .2f, .2f, new float[10], 60, 80, Emb())); faces.Add(new FaceRecord(.9f, .5f, .1f, .2f, .2f, new float[10], 60, 80, Emb()));
        FaceBlob.Encrypt = true; var blob = FaceBlob.Write(faces); const int N = 4000;
        var blobs = Enumerable.Repeat(blob, N).ToArray();
        foreach (int th in new[] { 1, 2, 4, 8, 16 })
        {
            var sw = Stopwatch.StartNew(); Parallel.For(0, N, new ParallelOptions { MaxDegreeOfParallelism = th }, i => FaceBlob.Read(blobs[i]));
            Console.WriteLine($"DPAPI decrypt+parse, {th,2} threads: {sw.Elapsed.TotalMilliseconds * 1000 / N,7:0.0} us per blob wall ({N / sw.Elapsed.TotalSeconds,8:0} blobs/s), blob {blob.Length} bytes");
        }
        var key = new byte[32]; rnd.NextBytes(key); using var aes = new System.Security.Cryptography.AesGcm(key, 16); var body = new byte[blob.Length]; var nonce = new byte[12]; var tag = new byte[16]; var cipher = new byte[body.Length];
        aes.Encrypt(nonce, body, cipher, tag);
        var sw2 = Stopwatch.StartNew(); for (int i = 0; i < N; i++) aes.Decrypt(nonce, cipher, tag, body);
        Console.WriteLine($"AES-GCM decrypt (reference), 1 thread: {sw2.Elapsed.TotalMilliseconds * 1000 / N:0.00} us per blob");
        var sw3 = Stopwatch.StartNew(); Parallel.For(0, N, i => { var bl = blobs[i]; FaceBlob.Encrypt = false; }); FaceBlob.Encrypt = true;
        var plain = FaceBlobPlain(faces); var sw4 = Stopwatch.StartNew(); for (int i = 0; i < N; i++) FaceBlob.Read(plain);
        Console.WriteLine($"plain blob parse only, 1 thread: {sw4.Elapsed.TotalMilliseconds * 1000 / N:0.0} us per blob");
    }
    static byte[] FaceBlobPlain(List<FaceRecord> f) { bool e = FaceBlob.Encrypt; FaceBlob.Encrypt = false; var b = FaceBlob.Write(f); FaceBlob.Encrypt = e; return b; }

    /// <summary>Diagnostic: where the time of building the People snapshot goes (list, read blobs, decrypt + parse serial / parallel).</summary>
    static void SnapDiag(AppServices svc, string[] roots)
    {
        for (int round = 0; round < 2; round++)
        {
            var sw = Stopwatch.StartNew(); var files = svc.Store.ListImages(roots); double t1 = sw.Elapsed.TotalMilliseconds;
            sw.Restart(); var ids = files.Select(f => f.Id).ToHashSet(); var data = svc.Store.LoadFeatureData(AiKinds.People, ids); double t2 = sw.Elapsed.TotalMilliseconds;
            var blobs = files.Where(f => data.ContainsKey(f.Id)).Select(f => data[f.Id]).ToList();
            sw.Restart(); int n = 0; foreach (var b in blobs) n += FaceBlob.Read(b)?.Count ?? 0; double t3 = sw.Elapsed.TotalMilliseconds;
            sw.Restart(); var res = new List<FaceRecord>?[blobs.Count]; Parallel.For(0, blobs.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 8) }, i => res[i] = FaceBlob.Read(blobs[i])); double t4 = sw.Elapsed.TotalMilliseconds;
            sw.Restart(); int cnt = svc.Store.FeatureCount(AiKinds.People); double t5 = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine($"SNAPDIAG round {round}: ListImages {t1:0} ms, LoadFeatureData {t2:0} ms ({blobs.Count} blobs, {blobs.Sum(b => (long)b.Length) >> 10} KB), decrypt+parse serial {t3:0} ms ({n} faces), parallel {t4:0} ms, FeatureCount {t5:0} ms");
        }
    }

    /// <summary>Retention check: whole cycles (fresh scratch database, scan, face index, people, queries, services disposed) in ONE process; after each cycle everything is collected and memory, handles and threads are printed. A plateau means no leak.</summary>
    static void Soak(string folder, string models, string dataBase, string mode, int cycles)
    {
        var roots = new[] { folder }; var perf = Perf(mode); FaceBlob.Encrypt = true;
        for (int c = 1; c <= cycles; c++)
        {
            var dir = dataBase + "-" + c; SafeDeleteScratch(dir);
            using (var svc = NewServices(dir, models, true))
            {
                svc.Engine.RunAsync(ScanOpts(folder, perf)).GetAwaiter().GetResult();
                svc.Photos.IndexAsync(roots, new IndexOptions(false, false, false, true), perf, null, default).GetAwaiter().GetResult();
                svc.Photos.Groups.Rebuild(roots); svc.Photos.Groups.People(roots); svc.Photos.Groups.Suggestions(roots); svc.Photos.Catalog(roots, false);
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Console.WriteLine($"SOAK cycle {c}: {GcLine()}"); Console.WriteLine($"SOAK cycle {c}: {ReleaseLine()}");
            SafeDeleteScratch(dir);
        }
    }

    /// <summary>Micro-benchmark: grouping of similar-image pairs (star clusters) at library scale, old full-rescan algorithm versus the sorted-set one; both must give identical groups.</summary>
    static void GroupBench()
    {
        foreach (int groups in new[] { 5_000, 15_000, 30_000 })
        {
            var r = new Random(groups); var pairs = new List<SimilarPair>(); long id = 1;
            for (int g = 0; g < groups; g++)      // groups of 2-6 pictures: a hub with direct matches, a few extra links
            {
                int size = 2 + r.Next(5); var ids = Enumerable.Range(0, size).Select(_ => id++).ToArray();
                for (int k = 1; k < size; k++) pairs.Add(new SimilarPair(ids[0], ids[k], 0.9 + r.NextDouble() * 0.1, "Resized", "m"));
                if (size > 3) pairs.Add(new SimilarPair(ids[1], ids[2], 0.88 + r.NextDouble() * 0.1, "Resized", "m"));
            }
            var sw = Stopwatch.StartNew(); var neu = GroupBuilder.StarClusters(pairs); double tNew = sw.Elapsed.TotalMilliseconds;
            sw.Restart(); var old = ReferenceStar(pairs); double tOld = sw.Elapsed.TotalMilliseconds;
            bool same = neu.Count == old.Count && neu.Zip(old).All(z => z.First.SequenceEqual(z.Second));
            Console.WriteLine($"GROUPBENCH {groups} groups, {id - 1} pictures, {pairs.Count} pairs: old {tOld,9:0} ms, new {tNew,6:0} ms, identical groups {same}");
        }
    }
    static List<List<long>> ReferenceStar(IEnumerable<SimilarPair> pairs)
    {
        var adj = new Dictionary<long, Dictionary<long, double>>();
        void Link(long x, long y, double sc) { if (!adj.TryGetValue(x, out var d)) adj[x] = d = new(); if (!d.TryGetValue(y, out var cur) || sc > cur) d[y] = sc; }
        foreach (var p in pairs) { if (p.A == p.B) continue; var sc = p.Score ?? 0; Link(p.A, p.B, sc); Link(p.B, p.A, sc); }
        var placed = new HashSet<long>(); var result = new List<List<long>>();
        while (true)
        {
            long best = 0; int bestDeg = 0; double bestSum = -1; bool any = false;
            foreach (var (id, nb) in adj)
            {
                if (placed.Contains(id)) continue;
                int deg = 0; double sum = 0; foreach (var (o, sc) in nb) if (!placed.Contains(o)) { deg++; sum += sc; }
                if (deg == 0) continue;
                if (!any || deg > bestDeg || (deg == bestDeg && (sum > bestSum || (sum == bestSum && id < best)))) { any = true; best = id; bestDeg = deg; bestSum = sum; }
            }
            if (!any) break;
            var cl = new List<long> { best }; placed.Add(best);
            foreach (var o in adj[best].Keys.OrderBy(x => x)) if (placed.Add(o)) cl.Add(o);
            result.Add(cl);
        }
        return result;
    }

    // ---------------- (g) restart recovery: faces ----------------
    static string Canon(AppServices svc, string folder)
    {
        var roots = new[] { folder }; var g = svc.Photos.Groups; var lines = new List<string>();
        foreach (var p in g.People(roots, true))
            lines.Add(string.Join(";", g.FacesOf(roots, p.Id).Select(f => Path.GetRelativePath(folder, f.Path).ToLowerInvariant() + "#" + f.Index).OrderBy(x => x, StringComparer.Ordinal)));
        lines.Sort(StringComparer.Ordinal);
        return string.Join("\n", lines);
    }
    static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..12];

    static int RestartFaces(string folder, string models, string dataBase, string mode)
    {
        Console.WriteLine($"\n=== restart recovery (faces) on {folder}");
        var roots = new[] { folder }; var perf = Perf(mode); string dirA = dataBase + "-faces-full", dirB = dataBase + "-faces-interrupted";
        SafeDeleteScratch(dirA); SafeDeleteScratch(dirB);
        FaceBlob.Encrypt = true;
        PeopleSummary a; string canonA; int facesA;
        using (var svc = NewServices(dirA, models, true)) { Faces(svc, roots, perf, svc.Database.Path, "restart: uninterrupted faces"); a = PeopleRebuild(svc, roots, svc.Database.Path); canonA = Canon(svc, folder); facesA = svc.Photos.FaceData().FaceBoxes; }
        PeopleSummary b; string canonB; int facesB; int onDiskAtCancel; int analysedAfter, cacheAfter;
        var cts = new CancellationTokenSource();
        using (var svc = NewServices(dirB, models, true)) { Faces(svc, roots, perf, svc.Database.Path, "restart: run cancelled at 30%", 0.30, cts); onDiskAtCancel = svc.Store.FeatureCount(AiKinds.People); }
        Console.WriteLine($"after the cancelled run the database holds {onDiskAtCancel} analysed photos; starting a NEW service instance on the same data folder");
        using (var svc = NewServices(dirB, models, false))
        {
            var s = Faces(svc, roots, perf, svc.Database.Path, "restart: resumed run (new instance)"); analysedAfter = s.NewlyAnalysed; cacheAfter = s.FromCache;
            b = PeopleRebuild(svc, roots, svc.Database.Path); canonB = Canon(svc, folder); facesB = svc.Photos.FaceData().FaceBoxes;
        }
        bool counts = a.Faces == b.Faces && a.People == b.People && a.WithTemplate == b.WithTemplate && facesA == facesB && a.Unsorted == b.Unsorted;
        bool same = canonA == canonB;
        Console.WriteLine($"RESTART-FACES uninterrupted: faces {a.Faces}, people {a.People}, unsorted {a.Unsorted}, partition {Hash(canonA)}");
        Console.WriteLine($"RESTART-FACES interrupted+resumed: faces {b.Faces}, people {b.People}, unsorted {b.Unsorted}, partition {Hash(canonB)}; resumed run analysed {analysedAfter} new, reused {cacheAfter} (before cancel: {onDiskAtCancel})");
        Console.WriteLine($"RESTART-FACES counts identical: {counts}; identical partition into people: {same}");
        return counts && onDiskAtCancel > 0 && cacheAfter >= onDiskAtCancel ? 0 : 1;
    }

    // ---------------- (h) restart recovery: scan ----------------
    static string CanonGroups(AppServices svc, long scanId, string root, bool numbers)
    {
        var lines = new List<string>();
        foreach (var gs in svc.Store.QueryGroups(new GroupQuery { ScanId = scanId, Take = 1_000_000 }))
        {
            var g = svc.Store.LoadGroup(gs.Id)!;
            lines.Add($"{g.Kind}|{g.Category}|{g.NeedsReview}|" + string.Join(";", g.Members.OrderBy(m => m.File.Path, StringComparer.OrdinalIgnoreCase).Select(m => Path.GetRelativePath(root, m.File.Path).ToLowerInvariant() + (numbers ? $"|{m.Score?.ToString("R")}|{m.Relation}|{m.Method}|{m.IsSuggestedKeeper}" : ""))));
        }
        lines.Sort(StringComparer.Ordinal); return string.Join("\n", lines);
    }

    static int RestartScan(string folder, string dataBase, string mode, string cancelIn)
    {
        Console.WriteLine($"\n=== restart recovery (scan, cancel in '{cancelIn}') on {folder}");
        var perf = Perf(mode); string dirA = dataBase + "-scan-full", dirB = dataBase + "-scan-interrupted";
        SafeDeleteScratch(dirA); SafeDeleteScratch(dirB);
        string members1, numbers1, members2, numbers2; ScanSummary s1, s2;
        using (var svc = NewServices(dirA, "", false)) { (s1, _) = Scan(svc, folder, perf, svc.Database.Path, "restart: uninterrupted scan"); members1 = CanonGroups(svc, s1.ScanId, folder, false); numbers1 = CanonGroups(svc, s1.ScanId, folder, true); }
        bool verify = cancelIn.StartsWith("verif");
        var cts = new CancellationTokenSource(); ScanSummary cancelled;
        using (var svc = NewServices(dirB, "", false))
        {
            Func<ScanProgress, bool> when = p => verify ? p.PhaseTitle.StartsWith("Verifying") && p.FilesTotal > 0 && p.FilesDone >= 0.3 * p.FilesTotal
                                                       : p.PhaseTitle.StartsWith("Reading") && p.FilesTotal > 0 && p.FilesDone >= 0.3 * p.FilesTotal;
            (cancelled, _) = Scan(svc, folder, perf, svc.Database.Path, "restart: scan cancelled at 30%", when, cts);
            int feats = svc.Store.FeatureCount("image"), verdicts = Convert.ToInt32(Database.Scalar(svc.Store.OpenRead(), "SELECT COUNT(*) FROM pair_verdicts"));
            Console.WriteLine($"after the cancelled scan ({(cancelled.Cancelled ? "status Cancelled" : "it had already finished")}): {feats} image feature rows and {verdicts} pair verdicts are saved");
        }
        Console.WriteLine("starting a NEW service instance on the same data folder");
        using (var svc = NewServices(dirB, "", false)) { (s2, _) = Scan(svc, folder, perf, svc.Database.Path, "restart: resumed scan (new instance)"); members2 = CanonGroups(svc, s2.ScanId, folder, false); numbers2 = CanonGroups(svc, s2.ScanId, folder, true); }
        bool sameMembers = members1 == members2, sameNumbers = numbers1 == numbers2;
        Console.WriteLine($"RESTART-SCAN uninterrupted: files {s1.FilesIndexed}, exact {s1.ExactGroups}, similar {s1.SimilarGroups}, groups {Hash(members1)} / with numbers {Hash(numbers1)}");
        Console.WriteLine($"RESTART-SCAN interrupted+resumed: files {s2.FilesIndexed}, exact {s2.ExactGroups}, similar {s2.SimilarGroups}, groups {Hash(members2)} / with numbers {Hash(numbers2)}");
        Console.WriteLine($"RESTART-SCAN identical group membership: {sameMembers}; identical incl. scores and keeper choices: {sameNumbers}; first run was cancelled: {cancelled.Cancelled}");
        return sameMembers && cancelled.Cancelled ? 0 : 1;
    }
}
