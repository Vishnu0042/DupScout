using System.Diagnostics;
using DupScout.Core;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Search;
using DupScout.Core.Storage;

namespace DupScout.Accuracy;

/// <summary>The injectable search entry point: the real service in production, a fake in unit tests.</summary>
public delegate Task<ReferenceSearchResult> SearchFunc(ReferenceSearchOptions options, IProgress<RefSearchProgress>? progress, CancellationToken ct);

public sealed class EvaluateOptions
{
    public string? Category;            // images|videos|audio|documents|other|mixed|all (null = all except mixed)
    public string? ReferenceId;
    public bool CpuOnly;
    public string? ReportDir;
    public int Limit;                   // 0 = every reference (smoke tests use small limits)
    public string? CheckpointDir;       // each finished reference's raw observation is written here (atomic) ...
    public bool Resume;                 // ... and re-used instead of searching again when set
    public PerformanceMode PerfMode = PerformanceMode.Balanced;   // production default; PowerSaver = fewer parallel workers when RAM is short
    public long MinFreeMemoryMb = 1200; // below this the run waits, then stops gracefully (checkpoints stay valid)
}

public sealed class EvaluationResult
{
    public AccuracyAggregate Aggregate { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    public Dictionary<string, string> CodecNotes { get; set; } = new();
    public DateTime StartedUtc { get; set; }
    public bool CpuOnly { get; set; }
    public string ServiceName { get; set; } = "ReferenceSearchService";
    public List<string> Skipped { get; set; } = new();
    public bool Incomplete { get; set; }
}

public sealed class Evaluator
{
    private readonly DataRoot _root;
    private readonly SearchFunc _search;
    public Action<string> Log { get; set; } = Console.WriteLine;

    public Evaluator(DataRoot root, SearchFunc search) { _root = root; _search = search; }

    public static List<ReferenceManifest> LoadManifests(DataRoot root, string? category, string? referenceId)
    {
        var list = new List<ReferenceManifest>();
        if (!Directory.Exists(root.Manifests)) return list;
        foreach (var f in Directory.EnumerateFiles(root.Manifests, "*.json").OrderBy(x => x, StringComparer.Ordinal))
        {
            if (Path.GetFileName(f).StartsWith("_")) continue;
            ReferenceManifest m;
            try { m = ReferenceManifest.Load(f); } catch (Exception) { continue; }
            bool mixed = string.Equals(m.Haystack, "mixed", StringComparison.OrdinalIgnoreCase);
            if (referenceId != null) { if (!string.Equals(m.ReferenceId, referenceId, StringComparison.OrdinalIgnoreCase)) continue; }
            else if (string.Equals(category, "mixed", StringComparison.OrdinalIgnoreCase)) { if (!mixed) continue; }
            else if (string.IsNullOrEmpty(category) || category == "all") { if (mixed) continue; }
            else if (mixed || !string.Equals(m.Category, category, StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(m);
        }
        return list;
    }

    public async Task<EvaluationResult> RunAsync(EvaluateOptions opt, CancellationToken ct = default)
    {
        var res = new EvaluationResult { StartedUtc = DateTime.UtcNow, CpuOnly = opt.CpuOnly };
        var manifests = LoadManifests(_root, opt.Category, opt.ReferenceId);
        if (opt.Limit > 0) manifests = manifests.GroupBy(m => m.Category).SelectMany(g => g.Take(opt.Limit)).ToList();
        if (manifests.Count == 0) res.Notes.Add("No manifests matched the selection - run `generate` first.");
        int i = 0;
        foreach (var m in manifests)
        {
            ct.ThrowIfCancellationRequested();
            i++;
            var errs = m.Validate();
            if (errs.Count > 0) { res.Skipped.Add($"{m.ReferenceId}: invalid manifest ({errs[0]})"); continue; }
            var hay = _root.Haystack(m.Haystack);
            if (!File.Exists(m.ReferencePath) || !Directory.Exists(hay)) { res.Skipped.Add($"{m.ReferenceId}: reference or haystack missing"); continue; }
            Log($"[{i}/{manifests.Count}] {m.ReferenceId} ({m.Category}, {m.Expected.Count} expected, {m.Negatives.Count} negatives)");
            var obs = opt.Resume ? LoadCheckpoint(opt, m) : null;
            if (obs != null) Log("   resumed from checkpoint");
            else
            {
                if (!WaitForMemory(opt, res)) { res.Notes.Add($"Stopped before {m.ReferenceId}: available memory stayed below {opt.MinFreeMemoryMb} MB. Completed references are checkpointed; run again with --resume."); res.Incomplete = true; break; }
                obs = await RunOne(m, hay, opt.PerfMode, ct).ConfigureAwait(false);
                if (obs.Error == null) SaveCheckpoint(opt, m, obs);       // never checkpoint a failed run: it must be retried
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            }
            if (obs.Error != null) Log("   ERROR: " + obs.Error);
            var score = Scorer.Score(m, obs);
            foreach (var w in obs.Warnings) if (!res.Notes.Contains(w) && res.Notes.Count < 50) res.Notes.Add($"[{m.Category}] {w}");
            res.Aggregate.Add(score, m.ReferencePath, rel => Path.Combine(hay, rel.Replace('/', Path.DirectorySeparatorChar)));
            Log($"   returned={score.Row.Returned} strictTP={score.Row.StrictTp}/{m.Expected.Count} strictFP={score.Row.StrictFp} looseFP={score.Row.LooseFp} {score.Row.Seconds:F1}s");
        }
        return res;
    }

    // ---- checkpoints: one JSON file per reference, written to a temp name then moved so a crash never leaves a half file ----
    private static string CkPath(EvaluateOptions o, ReferenceManifest m) => Path.Combine(o.CheckpointDir!, m.ReferenceId + ".json");

    private static SearchObservation? LoadCheckpoint(EvaluateOptions o, ReferenceManifest m)
    {
        if (o.CheckpointDir == null) return null;
        try { var p = CkPath(o, m); return File.Exists(p) ? System.Text.Json.JsonSerializer.Deserialize<SearchObservation>(File.ReadAllText(p)) : null; }
        catch { return null; }          // unreadable checkpoint => search again
    }

    private static void SaveCheckpoint(EvaluateOptions o, ReferenceManifest m, SearchObservation obs)
    {
        if (o.CheckpointDir == null) return;
        Directory.CreateDirectory(o.CheckpointDir);
        var p = CkPath(o, m); var tmp = p + ".tmp";
        File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(obs));
        File.Move(tmp, p, true);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemoryStatusEx { public uint Length, MemoryLoad; public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual; }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx s);

    /// <summary>Free physical RAM of the machine (independent of any GC heap limit this process runs under).</summary>
    public static long AvailablePhysicalMb()
    {
        var s = new MemoryStatusEx { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref s) ? (long)(s.AvailPhys / (1024 * 1024)) : long.MaxValue;     // unknown => do not block
    }

    /// <summary>Waits (never kills anything) for free RAM; false = still short after ~90 s, so the caller stops gracefully.</summary>
    private bool WaitForMemory(EvaluateOptions o, EvaluationResult res)
    {
        for (int attempt = 0; attempt < 18; attempt++)
        {
            long freeMb = AvailablePhysicalMb();
            if (freeMb >= o.MinFreeMemoryMb) return true;
            if (attempt == 0) Log($"   low memory ({freeMb} MB free); waiting");
            GC.Collect(); GC.WaitForPendingFinalizers(); Thread.Sleep(5000);
        }
        return false;
    }

    private async Task<SearchObservation> RunOne(ReferenceManifest m, string haystack, PerformanceMode perf, CancellationToken ct)
    {
        // production defaults (Similarity = ReferenceSearchOptions default = SimilaritySettings.ForReferenceSearch()); nothing is overridden here
        var o = new ReferenceSearchOptions { ReferencePath = m.ReferencePath, Roots = { haystack }, Mode = SearchMode.ExactAndSimilar };
        o.Performance.Mode = perf;
        var obs = new SearchObservation();
        var sw = Stopwatch.StartNew();
        try
        {
            var r = await _search(o, null, ct).ConfigureAwait(false);
            sw.Stop();
            obs.Duration = sw.Elapsed;
            obs.FilesExamined = r.Stats.FilesEnumerated;
            obs.DeeplyAnalyzed = r.Stats.DeeplyAnalyzed;
            obs.PeakWorkingSetBytes = r.Stats.PeakWorkingSetBytes;
            obs.Warnings.AddRange(r.Warnings);
            foreach (var x in r.Matches)
                obs.Matches.Add(new ObservedMatch(DataRoot.Norm(Path.GetRelativePath(haystack, x.File.Path)), (int)x.Class, x.Relation, x.Method, x.Score, x.File.Path));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { sw.Stop(); obs.Duration = sw.Elapsed; obs.Error = e.GetType().Name + ": " + e.Message; }
        return obs;
    }
}

/// <summary>Builds search delegates: the real service on a fresh database, or a SHA-256-only brute-force stand-in.</summary>
public static class SearchFactories
{
    public sealed class RealHandle : IDisposable
    {
        public SearchFunc Search { get; init; } = null!;
        public AppServices Services { get; init; } = null!;
        public void Dispose() => Services.Dispose();
    }

    /// <summary>Real service with its own database under <paramref name="dbDir"/> (kept for later cache-warm runs).</summary>
    public static RealHandle CreateReal(string dbDir, bool cpuOnly, string? tag = null)
    {
        Directory.CreateDirectory(dbDir);
        var logPath = Path.Combine(dbDir, "service-" + (tag ?? DateTime.Now.ToString("yyyyMMdd-HHmmss")) + ".log");
        var settings = new AppSettings();
        var svc = new AppServices(dbDir, settings, new FileLog(logPath));
        var gpu = cpuOnly ? GpuMode.Off : GpuMode.Auto;
        SearchFunc f = (o, p, ct) =>
        {
            o.Performance.Gpu = gpu;
            return svc.ReferenceSearch.RunAsync(o, p, null, ct);
        };
        return new RealHandle { Search = f, Services = svc };
    }

    /// <summary>
    /// Brute-force oracle used to prove the harness maths: byte-identical files (size + SHA-256) are ExactBinary, nothing else matches.
    /// </summary>
    public static SearchFunc Sha256Only() => (o, p, ct) => Task.Run(() =>
    {
        var sw = Stopwatch.StartNew();
        var refRec = Rec(o.ReferencePath);
        var refHash = DataRoot.Sha256File(o.ReferencePath);
        var matches = new List<RefMatch>(); long n = 0;
        foreach (var root in o.Roots)
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                n++;
                var fi = new FileInfo(f);
                if (fi.Length != refRec.Size) continue;
                if (DataRoot.Sha256File(f) != refHash) continue;
                matches.Add(new RefMatch(Rec(f), MatchClass.ExactBinary, "Identical bytes", "SHA-256", null, "", "Verified by SHA-256"));
            }
        var stats = new RefSearchStats(n, matches.Count, 0, 0, 0, 0, sw.Elapsed, Environment.WorkingSet);
        return new ReferenceSearchResult(0, refRec, refRec.Category, matches, stats, false, new List<string>());
    }, ct);

    private static FileRecord Rec(string path)
    {
        var fi = new FileInfo(path);
        return new FileRecord { Path = fi.FullName, Size = fi.Length, Extension = fi.Extension.ToLowerInvariant(), ModifiedUtc = fi.LastWriteTimeUtc, CreatedUtc = fi.CreationTimeUtc };
    }
}
