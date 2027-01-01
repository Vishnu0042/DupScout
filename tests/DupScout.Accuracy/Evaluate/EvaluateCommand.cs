using System.Text;
using DupScout.Core.Infrastructure;

namespace DupScout.Accuracy;

public static class CodecNotes
{
    public static Dictionary<string, string> Gather(DataRoot root)
    {
        var notes = new Dictionary<string, string>();
        var tools = new ToolLocator(null);
        notes["ffmpeg"] = tools.HasFfmpeg ? $"found ({tools.Ffmpeg}); video and audio similarity available" : "NOT found: video/audio similarity is unavailable, only exact (SHA-256) matches can be returned for those types";
        string hay = Path.Combine(root.Haystacks, "images");
        foreach (var ext in new[] { ".webp", ".tif", ".bmp", ".gif" })
        {
            string? f = Directory.Exists(hay) ? Directory.EnumerateFiles(hay, "*" + ext, SearchOption.AllDirectories).FirstOrDefault() : null;
            if (f == null) { notes["decode " + ext] = "no sample in the images haystack"; continue; }
            try { var r = Raster.Load(f); notes["decode " + ext] = $"decodes through WIC on this machine ({r.W}x{r.H})"; }
            catch (Exception e) { notes["decode " + ext] = "WIC cannot decode it here (" + e.GetType().Name + "): similarity for this format cannot work, expect false negatives"; }
        }
        notes["heic/avif"] = "not generated: HEIC/AVIF decoding needs optional Windows image extensions, so those formats are untested";
        return notes;
    }
}

public static class EvaluateCommand
{
    public static int Run(string[] a)
    {
        var root = Cli.Root(a);
        var opt = new EvaluateOptions
        {
            Category = Cli.Opt(a, "--category"), ReferenceId = Cli.Opt(a, "--reference"), CpuOnly = Cli.Flag(a, "--cpu-only"),
            ReportDir = Cli.Opt(a, "--report-dir") ?? root.Reports, Limit = int.TryParse(Cli.Opt(a, "--limit"), out var l) ? l : 0,
            CheckpointDir = Cli.Opt(a, "--checkpoint-dir"), Resume = Cli.Flag(a, "--resume"),
            PerfMode = string.Equals(Cli.Opt(a, "--perf-mode"), "powersaver", StringComparison.OrdinalIgnoreCase) ? DupScout.Core.Models.PerformanceMode.PowerSaver : DupScout.Core.Models.PerformanceMode.Balanced,
            MinFreeMemoryMb = long.TryParse(Cli.Opt(a, "--min-free-mb"), out var mf) ? mf : 1200,
        };
        string ts = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        SearchFunc search; IDisposable? handle = null; string service = "ReferenceSearchService";
        if (Cli.Opt(a, "--fake") == "sha256") { search = SearchFactories.Sha256Only(); service = "SHA-256 brute-force stand-in (harness self-test)"; }
        else
        {
            var h = SearchFactories.CreateReal(Path.Combine(root.Db, "eval-" + ts), opt.CpuOnly, ts);
            search = h.Search; handle = h;
        }
        try
        {
            var ev = new Evaluator(root, search);
            var res = ev.RunAsync(opt).GetAwaiter().GetResult();
            res.ServiceName = service;
            res.CodecNotes = CodecNotes.Gather(root);
            var (json, md) = ReportWriter.Write(res, opt.ReportDir!, ts);
            Console.WriteLine();
            using (var self = System.Diagnostics.Process.GetCurrentProcess()) Console.WriteLine($"PEAK_WORKING_SET_MB {self.PeakWorkingSet64 / (1024 * 1024)}  PEAK_PRIVATE_MB {self.PeakVirtualMemorySize64 / (1024 * 1024)}");
            Console.WriteLine("report: " + md);
            Console.WriteLine("json:   " + json);
            foreach (var cat in res.Aggregate.Categories.Keys.OrderBy(x => x))
            {
                var c = res.Aggregate.Cell(cat, "*");
                Console.WriteLine($"{cat,-10} cases={c.Cases} strictR={Fmt(c.Strict.Recall)} strictP={Fmt(c.Strict.Precision)} looseR={Fmt(c.Loose.Recall)} looseP={Fmt(c.Loose.Precision)} support={c.SupportLevel}");
            }
            if (res.Incomplete) { Console.WriteLine("INCOMPLETE: stopped on low memory; re-run with --resume"); return 4; }
            return res.Aggregate.Categories.Count == 0 ? 3 : 0;
        }
        finally { handle?.Dispose(); }
    }

    static string Fmt(double v) => double.IsNaN(v) ? "n/a" : v.ToString("P1");
}
