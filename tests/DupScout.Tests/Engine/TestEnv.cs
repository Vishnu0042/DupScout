using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;

namespace DupScout.Tests.Engine;

/// <summary>Isolated temp workspace: data folder (db), a "files" tree to scan, a review (quarantine) folder.</summary>
public sealed class TestEnv : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "dupscout-test-" + Guid.NewGuid().ToString("N")[..10]);
    public string Files => Path.Combine(Root, "files");
    public string Review => Path.Combine(Root, "review");
    public Database Db { get; }
    public Store Store { get; }
    public ScanEngine Engine { get; }
    public QuarantineService Quarantine { get; }

    public TestEnv(IReadOnlyList<IContentAnalyzer>? analyzers = null)
    {
        Directory.CreateDirectory(Files); Directory.CreateDirectory(Review);
        Db = new Database(Path.Combine(Root, "data", "t.db"));
        Store = new Store(Db);
        Engine = new ScanEngine(Store, NullLog.Instance, new ToolLocator(), analyzers ?? Array.Empty<IContentAnalyzer>());
        Quarantine = new QuarantineService(Store, Review);
    }

    public string Write(string rel, byte[] data, DateTime? mtime = null)
    {
        var p = Path.Combine(Files, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, data);
        if (mtime != null) File.SetLastWriteTimeUtc(p, mtime.Value);
        return p;
    }

    public static byte[] Bytes(int seed, int len) { var b = new byte[len]; new Random(seed).NextBytes(b); return b; }

    public ScanOptions Options(Action<ScanOptions>? tweak = null)
    {
        var o = new ScanOptions { Roots = { Files } };
        o.Performance.Mode = PerformanceMode.Custom; o.Performance.Threads = 4;
        tweak?.Invoke(o);
        return o;
    }

    public async Task<(ScanSummary Summary, List<DuplicateGroup> Groups)> Scan(ScanOptions? o = null, CancellationToken ct = default, ScanControl? control = null, IProgress<ScanProgress>? progress = null)
    {
        var s = await Engine.RunAsync(o ?? Options(), progress, control, ct);
        var groups = new List<DuplicateGroup>();
        foreach (var gs in Store.QueryGroups(new GroupQuery { ScanId = s.ScanId, Take = 100000 })) groups.Add(Store.LoadGroup(gs.Id)!);
        return (s, groups);
    }

    public void Dispose()
    {
        Store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Root, true); } catch { /* test cleanup only */ }
    }
}
