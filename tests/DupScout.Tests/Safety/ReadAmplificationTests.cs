using System.Runtime.InteropServices;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;
using DupScout.Tests.Images;
using Xunit.Abstractions;

namespace DupScout.Tests.Safety;

/// <summary>
/// 5.1.3 audit measurement (opt-in: DUPSCOUT_IO_AUDIT=1, it takes about a minute): how many bytes a cold scan reads per byte of pictures, and how much it writes
/// (to its own data folder; the pictures themselves are checked unchanged elsewhere). Counted with GetProcessIoCounters, which counts every read the process asks
/// for whether Windows serves it from its cache or from the disk, so the ratio is the most a disk could be asked to deliver.
/// </summary>
public class ReadAmplificationTests(ITestOutputHelper output)
{
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [DllImport("kernel32.dll")] private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters c);
    private static IoCounters Now() { GetProcessIoCounters(System.Diagnostics.Process.GetCurrentProcess().Handle, out var c); return c; }

    [SkippableFact]
    public async Task Cold_scan_read_and_write_volume_per_byte_of_pictures_default_and_hard_disk_friendly()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("DUPSCOUT_IO_AUDIT") == "1", "opt-in measurement (DUPSCOUT_IO_AUDIT=1)");
        using var e = new TestEnv(AnalyzerRegistry.Discover());
        for (int i = 0; i < 240; i++)
        {
            var src = ImageFactory.Render(5000 + i, 1600, 1200);
            ImageFactory.Save(src, Dir(Path.Combine(e.Files, $"p{i / 50}", $"photo{i:D3}.jpg")));
            if (i % 5 == 0) File.Copy(Path.Combine(e.Files, $"p{i / 50}", $"photo{i:D3}.jpg"), Path.Combine(e.Files, $"p{i / 50}", $"photo{i:D3} copy.jpg"));
            if (i % 5 == 1) ImageFactory.Save(ImageFactory.Resize(src, 800, 600), Path.Combine(e.Files, $"p{i / 50}", $"photo{i:D3} small.jpg"));
        }
        long dataset = Directory.EnumerateFiles(e.Files, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        int files = Directory.EnumerateFiles(e.Files, "*", SearchOption.AllDirectories).Count();
        output.WriteLine($"dataset: {files} JPEG files, {dataset / 1048576.0:0.0} MB");
        foreach (var hdd in new[] { false, true })
        {
            var db = new Database(Path.Combine(e.Root, "data-" + hdd, "t.db")); using var st = new Store(db);
            var engine = new ScanEngine(st, NullLog.Instance, new ToolLocator(), AnalyzerRegistry.Discover());
            var before = Now(); var sw = System.Diagnostics.Stopwatch.StartNew();
            var stages = new List<(string Stage, ulong Read)>(); string last = "";
            var prog = new SyncProgress(p => { var key = p.Stage + " / " + p.PhaseTitle; if (key != last) { lock (stages) stages.Add((key, Now().ReadBytes)); last = key; } });
            var s = await engine.RunAsync(new ScanOptions { Roots = { e.Files }, Performance = { HddFriendly = hdd } }, prog);
            sw.Stop(); var after = Now();
            double read = after.ReadBytes - before.ReadBytes, written = after.WriteBytes - before.WriteBytes;
            output.WriteLine($"{(hdd ? "HDD-friendly" : "default (Balanced)")}: {sw.Elapsed.TotalSeconds:0.0} s on this SSD; read {read / 1048576.0:0.0} MB = {read / dataset:0.00} x the pictures, " +
                             $"{after.ReadOps - before.ReadOps:N0} read calls; written {written / 1048576.0:0.0} MB (index database, own folder); exact {s.ExactGroups}, similar {s.SimilarGroups}");
            for (int i = 0; i < stages.Count; i++)
                output.WriteLine($"    {stages[i].Stage}: {((i + 1 < stages.Count ? stages[i + 1].Read : after.ReadBytes) - stages[i].Read) / 1048576.0:0.0} MB read");
            Assert.True(s.ExactGroups > 0 && s.SimilarGroups > 0);
        }
    }

    private sealed class SyncProgress(Action<ScanProgress> a) : IProgress<ScanProgress> { public void Report(ScanProgress v) => a(v); }
    private static string Dir(string p) { Directory.CreateDirectory(Path.GetDirectoryName(p)!); return p; }
}
