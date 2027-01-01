using System.Diagnostics;
using System.Globalization;
using DupScout.Core;
using DupScout.Core.Models;

namespace DupScout.Accuracy;

/// <summary>
/// realscan --folder F --db D [--cancel-in "step title" --cancel-delay-ms N]
/// Runs the production ScanEngine over a REAL folder (opened read-only by the engine) with a database under D, logging every step change,
/// whether the overall bar ever hit 100% early or went backwards, peak memory and cancel latency. Prints counts only, never file names.
/// </summary>
public static class RealScanCommand
{
    private sealed class Sink : IProgress<ScanProgress>
    {
        public volatile ScanProgress? Last; public Action<ScanProgress>? On;
        public void Report(ScanProgress p) { Last = p; On?.Invoke(p); }
    }

    public static int Run(string[] a)
    {
        string? folder = Cli.Opt(a, "--folder"), db = Cli.Opt(a, "--db");
        if (folder == null || db == null || !Directory.Exists(folder)) { Console.Error.WriteLine("need --folder <existing dir> --db <dir>"); return 3; }
        string? cancelIn = Cli.Opt(a, "--cancel-in"); int cancelDelay = int.TryParse(Cli.Opt(a, "--cancel-delay-ms"), out var d) ? d : 0;
        bool gpu = a.Contains("--gpu");
        Directory.CreateDirectory(db);
        using var svc = new AppServices(db, new DupScout.Core.Infrastructure.AppSettings(), new DupScout.Core.Infrastructure.FileLog(Path.Combine(db, "realscan.log")));
        var o = new ScanOptions { Roots = { folder } }; o.Performance.Gpu = gpu ? GpuMode.Auto : GpuMode.Off;

        var sw = Stopwatch.StartNew(); var cts = new CancellationTokenSource();
        double prev = 0; bool backwards = false, early100 = false, active100 = false; string lastTitle = ""; long peakWs = 0;
        double cancelRequestedAt = -1; var steps = new List<string>();
        var sink = new Sink();
        sink.On = p =>
        {
            if (p.Overall < prev - 1e-9) backwards = true; prev = p.Overall;
            if (p.Stage != ScanStage.Done && p.Overall >= 1.0) early100 = true;
            if (p.Phases.Any(x => x.State == PhaseState.Active && x.Fraction >= 1.0)) active100 = true;
            if (p.PhaseTitle != lastTitle && p.PhaseTitle.Length > 0)
            {
                lastTitle = p.PhaseTitle;
                var line = $"[{sw.Elapsed.TotalSeconds,7:F1}s] step '{p.PhaseTitle}' overall {(p.OverallKnown ? p.Overall.ToString("P1", CultureInfo.InvariantCulture) : "unknown")}, found {p.FilesFound:N0}";
                steps.Add(line); Console.WriteLine(line);
                if (cancelIn != null && p.PhaseTitle == cancelIn && cancelRequestedAt < 0)
                    Task.Run(async () => { await Task.Delay(cancelDelay); cancelRequestedAt = sw.Elapsed.TotalSeconds; cts.Cancel(); });
            }
        };
        using var sampler = new CancellationTokenSource();
        var mon = Task.Run(async () => { var pr = Process.GetCurrentProcess(); while (!sampler.IsCancellationRequested) { try { pr.Refresh(); peakWs = Math.Max(peakWs, pr.WorkingSet64); } catch { } await Task.Delay(200); } });
        var tick = Task.Run(async () => { while (!sampler.IsCancellationRequested) { await Task.Delay(15000); var p = sink.Last; if (p != null) Console.WriteLine($"  .. {sw.Elapsed.TotalSeconds,6:F0}s  {p.PhaseTitle}: {(p.PhaseDeterminate ? p.PhaseFraction.ToString("P1", CultureInfo.InvariantCulture) : "indeterminate")}  overall {(p.OverallKnown ? p.Overall.ToString("P1", CultureInfo.InvariantCulture) : "unknown")}  eta {(p.PhaseEta is { } e ? e.ToString(@"h\:mm\:ss") : "-")}  ws {peakWs / 1048576} MB"); } });

        var s = svc.Engine.RunAsync(o, sink, null, cts.Token).GetAwaiter().GetResult();
        double finished = sw.Elapsed.TotalSeconds; sampler.Cancel(); try { Task.WaitAll(mon, tick); } catch { }

        Console.WriteLine();
        Console.WriteLine($"cancelled={s.Cancelled} files={s.FilesIndexed:N0} exact groups={s.ExactGroups:N0} similar groups={s.SimilarGroups:N0} reclaim={s.ReclaimableBytes / 1048576.0:F0} MB errors={s.Errors}");
        Console.WriteLine($"elapsed {finished:F1}s, peak working set {peakWs / 1048576} MB");
        Console.WriteLine($"overall went backwards: {backwards}; overall hit 100% before Done: {early100}; an active step showed 100%: {active100}");
        if (cancelRequestedAt >= 0) Console.WriteLine($"cancel requested at {cancelRequestedAt:F1}s in step '{cancelIn}', scan returned {finished - cancelRequestedAt:F2}s later");
        Console.WriteLine($"last report: stage {sink.Last?.Stage}, overall {sink.Last?.Overall:P1}");
        return backwards || early100 || active100 ? 1 : 0;
    }
}
