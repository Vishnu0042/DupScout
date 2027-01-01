using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DupScout.Core.Search;

namespace DupScout.Accuracy;

public sealed class PerfRow
{
    public string Scenario { get; set; } = "";
    public string Reference { get; set; } = "";
    public string Haystack { get; set; } = "";
    public long HaystackFiles { get; set; }
    public string Run { get; set; } = "cold";
    public double Seconds { get; set; }
    public long FilesEnumerated { get; set; }
    public long SimilarityCandidates { get; set; }
    public long DeeplyAnalyzed { get; set; }
    public long CacheHits { get; set; }
    public long Matches { get; set; }
    public double PeakWorkingSetMb { get; set; }
    public double CpuPercent { get; set; }
    public string? Error { get; set; }
}

/// <summary>Reference-search benchmark over haystacks of different shapes (cold and optionally cache-warm).</summary>
public static class PerfCommand
{
    public static int Run(string[] a)
    {
        var root = Cli.Root(a);
        string reportDir = Cli.Opt(a, "--report-dir") ?? root.Reports; Directory.CreateDirectory(reportDir);
        bool warm = Cli.Flag(a, "--warm");
        string ts = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var manifests = Evaluator.LoadManifests(root, "all", null).Concat(Evaluator.LoadManifests(root, "mixed", null)).ToList();
        var scenarios = new List<(string name, ReferenceManifest m)>();
        void Pick(string name, Func<ReferenceManifest, bool> pred) { var m = manifests.FirstOrDefault(pred); if (m != null) scenarios.Add((name, m)); }
        Pick("small folder (documents)", m => m.Haystack == "documents");
        Pick("images haystack", m => m.Haystack == "images");
        Pick("audio haystack", m => m.Haystack == "audio");
        Pick("videos haystack", m => m.Haystack == "videos");
        Pick("other haystack (exact only)", m => m.Haystack == "other");
        Pick("mixed haystack", m => m.Haystack == "mixed" && m.Category == "images");
        Pick("many small files", m => m.Haystack == "fixtures-many");
        Pick("large file", m => m.Haystack == "fixtures-large");
        if (scenarios.Count == 0) { Console.Error.WriteLine("no manifests found - run generate first"); return 3; }

        var rows = new List<PerfRow>();
        using var h = SearchFactories.CreateReal(Path.Combine(root.Db, "perf-" + ts), Cli.Flag(a, "--cpu-only"), ts);
        foreach (var (name, m) in scenarios)
        {
            string hay = root.Haystack(m.Haystack);
            if (!File.Exists(m.ReferencePath) || !Directory.Exists(hay)) continue;
            long files = Directory.EnumerateFiles(hay, "*", SearchOption.AllDirectories).LongCount();
            foreach (var run in warm ? new[] { "cold", "warm" } : new[] { "cold" })
            {
                Console.WriteLine($"{name} [{run}] {m.ReferenceId} over {files} files");
                rows.Add(Measure(h.Search, name, m, hay, files, run));
                var r = rows[^1];
                Console.WriteLine($"   {r.Seconds:F1}s enumerated={r.FilesEnumerated} analyzed={r.DeeplyAnalyzed} cacheHits={r.CacheHits} matches={r.Matches} peakWS={r.PeakWorkingSetMb:F0}MB cpu={r.CpuPercent:F0}% {r.Error}");
            }
        }
        WriteReport(reportDir, ts, rows);
        Console.WriteLine("report: " + Path.Combine(reportDir, $"perf-{ts}.md"));
        return 0;
    }

    /// <summary>The three performance modes on the same folders: cold library scan, database size afterwards, warm rescan.</summary>
    public static int Modes(string[] a)
    {
        var root = Cli.Root(a);
        string reportDir = Cli.Opt(a, "--report-dir") ?? root.Reports; Directory.CreateDirectory(reportDir);
        string ts = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var lines = new List<string>();
        foreach (var hayName in new[] { "images", "fixtures-many" })
        {
            string hay = root.Haystack(hayName); if (!Directory.Exists(hay)) continue;
            long files = Directory.EnumerateFiles(hay, "*", SearchOption.AllDirectories).LongCount();
            foreach (var mode in new[] { DupScout.Core.Models.PerformanceMode.PowerSaver, DupScout.Core.Models.PerformanceMode.Balanced, DupScout.Core.Models.PerformanceMode.HighPerformance })
            {
                string dbDir = Path.Combine(root.Db, $"modes-{hayName}-{mode}-{ts}");
                using var h = SearchFactories.CreateReal(dbDir, true, ts);
                foreach (var run in new[] { "cold", "warm" })
                {
                    var o = new DupScout.Core.Models.ScanOptions { Roots = { hay } }; o.Performance.Mode = mode;
                    var proc = Process.GetCurrentProcess(); proc.Refresh(); var cpu0 = proc.TotalProcessorTime; var sw = Stopwatch.StartNew();
                    long peak = 0; using var stop = new CancellationTokenSource();
                    var sampler = Task.Run(async () => { while (!stop.IsCancellationRequested) { try { proc.Refresh(); peak = Math.Max(peak, proc.WorkingSet64); } catch { } await Task.Delay(100); } });
                    var s = h.Services.Engine.RunAsync(o).GetAwaiter().GetResult();
                    sw.Stop(); stop.Cancel(); try { sampler.Wait(1000); } catch { } proc.Refresh();
                    double cpu = (proc.TotalProcessorTime - cpu0).TotalSeconds / Math.Max(0.001, sw.Elapsed.TotalSeconds * Environment.ProcessorCount) * 100;
                    long dbBytes = Directory.EnumerateFiles(dbDir, "dupscout.db*").Sum(f => new FileInfo(f).Length);
                    var line = $"| {hayName} ({files:N0} files) | {mode} | {run} | {sw.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)} | {Math.Max(peak, 0) / 1048576.0:F0} | {cpu:F0} | {dbBytes / 1048576.0:F1} | {s.Errors} |";
                    Console.WriteLine(line); lines.Add(line);
                }
            }
        }
        File.WriteAllText(Path.Combine(reportDir, $"modes-{ts}.md"), "# Performance modes (library scan, all analyzers, GPU off)\n\n" + $"{DateTime.Now:yyyy-MM-dd HH:mm}, {Environment.ProcessorCount} logical cores.\n\n| Folder | Mode | Run | Seconds | Peak WS MB | CPU % | Database MB | Errors |\n|---|---|---|---|---|---|---|---|\n" + string.Join("\n", lines) + "\n");
        return 0;
    }

    /// <summary>How fast a running scan / search stops when cancelled, and whether the next run completes (resumes from cached work).</summary>
    public static int Cancel(string[] a)
    {
        var root = Cli.Root(a);
        string reportDir = Cli.Opt(a, "--report-dir") ?? root.Reports; Directory.CreateDirectory(reportDir);
        string ts = DateTime.Now.ToString("yyyyMMdd-HHmmss"); var lines = new List<string>();
        using var h = SearchFactories.CreateReal(Path.Combine(root.Db, "cancel-" + ts), true, ts);
        foreach (var delayMs in new[] { 300, 2000 })
        {
            // library scan of 50,000 files
            var hay = root.Haystack("fixtures-many");
            if (Directory.Exists(hay))
            {
                using var cts = new CancellationTokenSource(); var sw = Stopwatch.StartNew(); double cancelAt = 0; DupScout.Core.Models.ScanSummary? s = null; string err = "";
                var t = Task.Run(async () => { try { s = await h.Services.Engine.RunAsync(new DupScout.Core.Models.ScanOptions { Roots = { hay } }, null, null, cts.Token); } catch (OperationCanceledException) { err = "OperationCanceledException"; } });
                Thread.Sleep(delayMs); cancelAt = sw.Elapsed.TotalSeconds; cts.Cancel(); t.Wait(); double back = sw.Elapsed.TotalSeconds - cancelAt;
                var sw2 = Stopwatch.StartNew(); var s2 = h.Services.Engine.RunAsync(new DupScout.Core.Models.ScanOptions { Roots = { hay } }).GetAwaiter().GetResult(); sw2.Stop();
                lines.Add($"| library scan, 50,000 files, cancel after {delayMs} ms | stopped {back.ToString("F2", CultureInfo.InvariantCulture)} s after the cancel request (summary cancelled: {s?.Cancelled.ToString() ?? err}) | next full run {sw2.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)} s, cancelled: {s2.Cancelled}, files {s2.FilesIndexed:N0} |");
            }
            // reference search over the video folder (decodes with ffmpeg)
            var vm = Evaluator.LoadManifests(root, "videos", null).FirstOrDefault();
            if (vm != null)
            {
                using var cts = new CancellationTokenSource(); var sw = Stopwatch.StartNew(); double back = 0; RefMatchSummary? sum = null;
                var t = Task.Run(async () => { try { var r = await h.Search(new ReferenceSearchOptions { ReferencePath = vm.ReferencePath, Roots = { root.Haystack(vm.Haystack) }, Mode = SearchMode.ExactAndSimilar }, null, cts.Token); sum = new RefMatchSummary(r.Cancelled, r.Matches.Count); } catch (OperationCanceledException) { sum = new RefMatchSummary(true, -1); } });
                Thread.Sleep(delayMs); double at = sw.Elapsed.TotalSeconds; cts.Cancel(); t.Wait(); back = sw.Elapsed.TotalSeconds - at;
                lines.Add($"| reference search, video reference over 296 videos, cancel after {delayMs} ms | returned {back.ToString("F2", CultureInfo.InvariantCulture)} s after the cancel request (result flagged cancelled: {sum?.Cancelled}, partial matches kept: {sum?.Matches}) | |");
            }
        }
        var md = "# Cancellation responsiveness\n\n" + $"{DateTime.Now:yyyy-MM-dd HH:mm}\n\n| Operation | Time to stop after cancel | Follow-up |\n|---|---|---|\n" + string.Join("\n", lines) + "\n";
        File.WriteAllText(Path.Combine(reportDir, $"cancel-{ts}.md"), md); Console.WriteLine(md);
        return 0;
    }
    private sealed record RefMatchSummary(bool Cancelled, int Matches);

    /// <summary>Leak check: the same references are searched several rounds in one process; after each round everything is collected
    /// and managed heap, working set, handles and threads are logged. Steady numbers from round 2 on mean nothing is retained per search.</summary>
    public static int Soak(string[] a)
    {
        var root = Cli.Root(a);
        string cat = Cli.Opt(a, "--category") ?? "images"; int rounds = int.TryParse(Cli.Opt(a, "--rounds"), out var r) ? r : 4; int limit = int.TryParse(Cli.Opt(a, "--limit"), out var l) ? l : 0;
        string reportDir = Cli.Opt(a, "--report-dir") ?? root.Reports; Directory.CreateDirectory(reportDir);
        var ms = Evaluator.LoadManifests(root, cat, null); if (limit > 0) ms = ms.Take(limit).ToList();
        if (ms.Count == 0) { Console.Error.WriteLine("no manifests"); return 3; }
        string ts = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        using var h = SearchFactories.CreateReal(Path.Combine(root.Db, "soak-" + ts), true, ts);
        var lines = new List<string> { "| Round | Searches | Seconds | Managed heap after GC (MB) | Working set (MB) | Handles | Threads |", "|---|---|---|---|---|---|---|" };
        for (int round = 1; round <= rounds; round++)
        {
            var sw = Stopwatch.StartNew();
            foreach (var m in ms)
            {
                string hay = root.Haystack(m.Haystack); if (!File.Exists(m.ReferencePath) || !Directory.Exists(hay)) continue;
                h.Search(new ReferenceSearchOptions { ReferencePath = m.ReferencePath, Roots = { hay }, Mode = SearchMode.ExactAndSimilar }, null, CancellationToken.None).GetAwaiter().GetResult();
            }
            sw.Stop();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            using var p = Process.GetCurrentProcess();
            var line = $"| {round} | {ms.Count} | {sw.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)} | {GC.GetTotalMemory(true) / 1048576.0:F1} | {p.WorkingSet64 / 1048576.0:F0} | {p.HandleCount} | {p.Threads.Count} |";
            Console.WriteLine(line); lines.Add(line);
        }
        File.WriteAllText(Path.Combine(reportDir, $"soak-{cat}-{ts}.md"), $"# Soak ({cat}, {rounds} rounds, same process)\n\n{DateTime.Now:yyyy-MM-dd HH:mm}\n\n" + string.Join("\n", lines) + "\n");
        return 0;
    }

    /// <summary>Full library scans (all analyzers on) over real haystacks, cold then warm (incremental), one fresh database.</summary>
    public static int LibraryScan(string[] a)
    {
        var root = Cli.Root(a);
        string reportDir = Cli.Opt(a, "--report-dir") ?? root.Reports; Directory.CreateDirectory(reportDir);
        string ts = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var lines = new List<string>();
        foreach (var hayName in new[] { "documents", "images", "audio", "fixtures-many" })
        {
            string hay = root.Haystack(hayName);
            if (!Directory.Exists(hay)) continue;
            long files = Directory.EnumerateFiles(hay, "*", SearchOption.AllDirectories).LongCount();
            using var h = SearchFactories.CreateReal(Path.Combine(root.Db, "libscan-" + hayName + "-" + ts), true, ts);
            foreach (var run in new[] { "cold", "warm" })
            {
                var o = new DupScout.Core.Models.ScanOptions { Roots = { hay } };
                var proc = Process.GetCurrentProcess(); proc.Refresh(); var cpu0 = proc.TotalProcessorTime; var sw = Stopwatch.StartNew();
                long peak = 0; using var stop = new CancellationTokenSource();
                var sampler = Task.Run(async () => { while (!stop.IsCancellationRequested) { try { proc.Refresh(); peak = Math.Max(peak, proc.WorkingSet64); } catch { } await Task.Delay(100); } });
                string line;
                try
                {
                    var s = h.Services.Engine.RunAsync(o).GetAwaiter().GetResult();
                    sw.Stop(); stop.Cancel(); try { sampler.Wait(1000); } catch { } proc.Refresh();
                    double cpu = (proc.TotalProcessorTime - cpu0).TotalSeconds / Math.Max(0.001, sw.Elapsed.TotalSeconds * Environment.ProcessorCount) * 100;
                    line = $"| library scan ({hayName}) | {files} | {run} | {sw.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)} | {s.ExactGroups} | {s.SimilarGroups} | {s.Errors} | {Math.Max(peak, proc.PeakWorkingSet64) / 1048576.0:F0} | {cpu:F0} |";
                }
                catch (Exception e) { sw.Stop(); stop.Cancel(); line = $"| library scan ({hayName}) | {files} | {run} | FAILED {e.GetType().Name}: {e.Message} | | | | | |"; }
                Console.WriteLine(line); lines.Add(line);
            }
        }
        var sb = new StringBuilder();
        sb.AppendLine("# DupScout library-scan performance on the accuracy haystacks");
        sb.AppendLine();
        sb.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm}, {Environment.ProcessorCount} logical cores, Balanced mode, all analyzers, GPU off. CPU% = this process only (ffmpeg children excluded). Peak WS includes the harness.");
        sb.AppendLine();
        sb.AppendLine("| Scenario | Files | Run | Seconds | Exact groups | Similar groups | Errors | Peak WS MB | CPU % |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|");
        foreach (var l in lines) sb.AppendLine(l);
        File.WriteAllText(Path.Combine(reportDir, $"libscan-{ts}.md"), sb.ToString());
        return 0;
    }

    static PerfRow Measure(SearchFunc search, string name, ReferenceManifest m, string hay, long files, string run)
    {
        var row = new PerfRow { Scenario = name, Reference = m.ReferenceId, Haystack = m.Haystack, HaystackFiles = files, Run = run };
        var proc = Process.GetCurrentProcess(); proc.Refresh();
        var cpu0 = proc.TotalProcessorTime; var sw = Stopwatch.StartNew();
        long peak = 0; using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () => { while (!stop.IsCancellationRequested) { try { proc.Refresh(); peak = Math.Max(peak, proc.WorkingSet64); } catch { } await Task.Delay(100); } });
        try
        {
            var r = search(new ReferenceSearchOptions { ReferencePath = m.ReferencePath, Roots = { hay }, Mode = SearchMode.ExactAndSimilar }, null, CancellationToken.None).GetAwaiter().GetResult();
            row.FilesEnumerated = r.Stats.FilesEnumerated; row.SimilarityCandidates = r.Stats.SimilarityCandidates; row.DeeplyAnalyzed = r.Stats.DeeplyAnalyzed; row.CacheHits = r.Stats.CacheHits; row.Matches = r.Matches.Count;
            peak = Math.Max(peak, r.Stats.PeakWorkingSetBytes);
        }
        catch (Exception e) { row.Error = e.GetType().Name + ": " + e.Message; }
        sw.Stop(); stop.Cancel(); try { sampler.Wait(1000); } catch { }
        proc.Refresh();
        row.Seconds = sw.Elapsed.TotalSeconds;
        row.CpuPercent = (proc.TotalProcessorTime - cpu0).TotalSeconds / Math.Max(0.001, sw.Elapsed.TotalSeconds * Environment.ProcessorCount) * 100;
        row.PeakWorkingSetMb = Math.Max(peak, proc.PeakWorkingSet64) / 1048576.0;
        return row;
    }

    static void WriteReport(string dir, string ts, List<PerfRow> rows)
    {
        File.WriteAllText(Path.Combine(dir, $"perf-{ts}.json"), JsonSerializer.Serialize(new { generatedUtc = DateTime.UtcNow, cores = Environment.ProcessorCount, rows }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var sb = new StringBuilder();
        sb.AppendLine("# DupScout reference-search performance");
        sb.AppendLine();
        sb.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm}, {Environment.ProcessorCount} logical cores. Process CPU% of all cores while the search ran (external ffmpeg child processes are not included); working set is the process peak (includes the harness).");
        sb.AppendLine();
        sb.AppendLine("| Scenario | Reference | Haystack files | Run | Seconds | Enumerated | Similarity candidates | Deep analysed | Cache hits | Matches | Peak WS MB | CPU % |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in rows)
            sb.AppendLine($"| {r.Scenario} | {r.Reference} | {r.HaystackFiles} | {r.Run} | {r.Seconds.ToString("F1", CultureInfo.InvariantCulture)} | {r.FilesEnumerated} | {r.SimilarityCandidates} | {r.DeeplyAnalyzed} | {r.CacheHits} | {r.Matches} | {r.PeakWorkingSetMb:F0} | {r.CpuPercent:F0} | {r.Error}");
        File.WriteAllText(Path.Combine(dir, $"perf-{ts}.md"), sb.ToString());
    }
}
