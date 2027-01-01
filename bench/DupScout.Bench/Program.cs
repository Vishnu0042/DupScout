using System.Diagnostics;
using System.Text;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;

// DupScout benchmark suite. Usage: DupScout.Bench [enum|hash|db|scan|analyzers|all] [--small] [--out file.md]
// Writes a markdown table of measured results (time, throughput, peak memory, CPU utilisation).
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
var cmds = args.Where(a => !a.StartsWith("--")).ToHashSet();
bool all = cmds.Count == 0 || cmds.Contains("all");
bool small = args.Contains("--small");
var outFile = args.SkipWhile(a => a != "--out").Skip(1).FirstOrDefault();
var rows = new List<string[]>();
var proc = Process.GetCurrentProcess();
int cores = Environment.ProcessorCount;

void Row(string area, string what, TimeSpan t, string throughput, double cpuPct)
{
    proc.Refresh();
    var r = new[] { area, what, $"{t.TotalSeconds:F2} s", throughput, $"{proc.PeakWorkingSet64 / 1048576.0:F0} MB", $"{cpuPct:F0}%" };
    rows.Add(r);
    Console.WriteLine(string.Join(" | ", r));
}

(TimeSpan, double) Run(Action a)
{
    proc.Refresh(); var cpu0 = proc.TotalProcessorTime; var sw = Stopwatch.StartNew();
    a();
    sw.Stop(); proc.Refresh();
    double cpu = (proc.TotalProcessorTime - cpu0).TotalSeconds / (sw.Elapsed.TotalSeconds * cores) * 100;
    return (sw.Elapsed, cpu);
}

var root = Path.Combine(Path.GetTempPath(), "dupscout-bench-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);
try
{
    Console.WriteLine($"Machine: {cores} logical cores, {Environment.OSVersion}, temp={root}");
    Console.WriteLine("area | benchmark | time | throughput | peak RSS | CPU util (of all cores)");

    // ---- file enumeration ----
    int nFiles = small ? 5_000 : 100_000;
    var tree = Path.Combine(root, "tree");
    var rnd = new Random(1);
    var bulk = new byte[64 * 1024]; rnd.NextBytes(bulk);
    var (genT, _) = Run(() =>
    {
        for (int i = 0; i < nFiles; i++)
        {
            var d = Path.Combine(tree, (i % 200).ToString(), (i / 200 % 50).ToString());
            if (i % 50 == 0 || !Directory.Exists(d)) Directory.CreateDirectory(d);
            int len = i % 10 == 0 ? 64 * 1024 : 2048 + i % 4096;
            // 20% of files are duplicates of earlier contents (shared seeds), rest unique
            var data = new byte[len]; new Random(i % 5 == 0 ? i % 1000 : 100000 + i).NextBytes(data);
            File.WriteAllBytes(Path.Combine(d, $"f{i}.dat"), data);
        }
    });
    Console.WriteLine($"(generated {nFiles} files in {genT.TotalSeconds:F1}s)");

    if (all || cmds.Contains("enum"))
    {
        var opts = new ScanOptions { Roots = { tree } };
        long count = 0;
        var (t, cpu) = Run(() =>
        {
            var ch = System.Threading.Channels.Channel.CreateUnbounded<FileRecord>();
            var en = new FileEnumerator(opts, NullLog.Instance);
            var task = Task.Run(async () => { await en.RunAsync(ch.Writer, new ScanControl(), default); ch.Writer.Complete(); });
            while (ch.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult()) while (ch.Reader.TryRead(out _)) count++;
            task.Wait();
        });
        Row("enumeration", $"{count:N0} files", t, $"{count / t.TotalSeconds:N0} files/s", cpu);
    }

    // ---- hashing ----
    if (all || cmds.Contains("hash"))
    {
        var big = Path.Combine(root, "big.bin");
        long size = small ? 256L << 20 : 2L << 30;
        using (var fs = File.Create(big)) { var b = new byte[1 << 20]; new Random(5).NextBytes(b); for (long w = 0; w < size; w += b.Length) fs.Write(b); }
        var mt = File.GetLastWriteTimeUtc(big);
        var (t, cpu) = Run(() => Hasher.Sha256(big, size, mt, default));
        Row("hashing", $"SHA-256 streaming {size >> 20} MB", t, $"{size / 1048576.0 / t.TotalSeconds:N0} MB/s", cpu);
        int n = 20_000; var files = Directory.EnumerateFiles(tree, "*", SearchOption.AllDirectories).Take(n).Select(p => (p, new FileInfo(p).Length)).ToList();
        var (t2, cpu2) = Run(() => Parallel.ForEach(files, f => Hasher.QuickHash(f.p, f.Item2)));
        Row("hashing", $"quick hash (head/mid/tail) {files.Count:N0} files", t2, $"{files.Count / t2.TotalSeconds:N0} files/s", cpu2);
        File.Delete(big);
    }

    // ---- database ----
    if (all || cmds.Contains("db"))
    {
        var db = new Database(Path.Combine(root, "bench.db")); using var store = new Store(db);
        int n = small ? 20_000 : 200_000;
        var recs = Enumerable.Range(0, n).Select(i => new FileRecord { Path = $@"C:\bench\d{i % 500}\file{i}.dat", Size = i % 100000, Extension = ".dat", ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow }).ToList();
        long scan = store.BeginScan(new ScanOptions());
        var (t, cpu) = Run(() => { for (int i = 0; i < n; i += 5000) store.UpsertFiles(recs.Skip(i).Take(5000).ToList(), scan); });
        Row("database", $"insert {n:N0} file rows (batched tx)", t, $"{n / t.TotalSeconds:N0} rows/s", cpu);
        var (t2, cpu2) = Run(() => { for (int i = 0; i < n; i += 5000) store.UpsertFiles(recs.Skip(i).Take(5000).ToList(), scan); });
        Row("database", $"re-upsert (cache hit path) {n:N0} rows", t2, $"{n / t2.TotalSeconds:N0} rows/s", cpu2);
        int look = 20_000;
        var (t3, cpu3) = Run(() =>
        {
            using var c = store.OpenRead(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT id FROM files WHERE path=@p"; var p = cmd.CreateParameter(); p.ParameterName = "@p"; cmd.Parameters.Add(p);
            for (int i = 0; i < look; i++) { p.Value = recs[i * (n / look)].Path; cmd.ExecuteScalar(); }
        });
        Row("database", $"{look:N0} point lookups by path", t3, $"{look / t3.TotalSeconds:N0} lookups/s", cpu3);
        SqliteClear();
    }

    // ---- full scan throughput (exact pipeline, no analyzers) ----
    if (all || cmds.Contains("scan"))
    {
        var db = new Database(Path.Combine(root, "scan.db")); using var store = new Store(db);
        var engine = new ScanEngine(store, NullLog.Instance, new ToolLocator(), Array.Empty<IContentAnalyzer>());
        foreach (var mode in new[] { PerformanceMode.PowerSaver, PerformanceMode.Balanced, PerformanceMode.HighPerformance })
        {
            store.ClearIndex();
            var o = new ScanOptions { Roots = { tree } }; o.Performance.Mode = mode;
            ScanSummary? s = null;
            var (t, cpu) = Run(() => s = engine.RunAsync(o).GetAwaiter().GetResult());
            Row("full scan (cold)", $"{mode}: {s!.FilesIndexed:N0} files, {s.ExactGroups:N0} exact groups", t, $"{s.FilesIndexed / t.TotalSeconds:N0} files/s", cpu);
        }
        var o2 = new ScanOptions { Roots = { tree } }; o2.Performance.Mode = PerformanceMode.Balanced;
        ScanSummary? s2 = null;
        var (t2, cpu2) = Run(() => s2 = engine.RunAsync(o2).GetAwaiter().GetResult());
        Row("full scan (warm, incremental)", $"Balanced: {s2!.FilesIndexed:N0} files", t2, $"{s2.FilesIndexed / t2.TotalSeconds:N0} files/s", cpu2);
        SqliteClear();
    }

    // ---- analyzers (extract speed per content family, generated inputs) ----
    if (all || cmds.Contains("analyzers")) AnalyzerBench.Run(root, small, Row, Run);
}
finally { try { Directory.Delete(root, true); } catch { } }

var sb = new StringBuilder();
sb.AppendLine($"# DupScout benchmark results\n\nMachine: {cores} logical cores, {Environment.OSVersion}, run {DateTime.Now:yyyy-MM-dd HH:mm}{(small ? " (--small dataset)" : "")}\n");
sb.AppendLine("| Area | Benchmark | Time | Throughput | Peak RSS | CPU util |\n|---|---|---|---|---|---|");
foreach (var r in rows) sb.AppendLine("| " + string.Join(" | ", r) + " |");
if (outFile != null) { File.WriteAllText(outFile, sb.ToString()); Console.WriteLine("wrote " + outFile); }

static void SqliteClear() => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
