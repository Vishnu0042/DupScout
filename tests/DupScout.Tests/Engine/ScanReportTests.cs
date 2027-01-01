using DupScout.Core.Models;

namespace DupScout.Tests.Engine;

/// <summary>"Do not silently skip files": every filtered file shows up in the scan report with a reason.</summary>
public class ScanReportTests
{
    [Fact]
    public async Task Report_accounts_for_filtered_files_and_exact_check()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(1, 4000);
        e.Write("a/one.bin", data); e.Write("b/two.bin", data);                   // exact pair
        e.Write("c/lonely.bin", TestEnv.Bytes(2, 1234));                          // unique size: never read
        e.Write("c/notes.tmp", TestEnv.Bytes(3, 50));                             // excluded by pattern
        var hidden = e.Write("c/secret.dat", TestEnv.Bytes(4, 60));
        File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);
        e.Write("c/tiny.dat", TestEnv.Bytes(5, 5));                               // below the minimum size
        var (s, groups) = await e.Scan(e.Options(o => { o.ExcludePatterns.Add("*.tmp"); o.MinSizeBytes = 10; }));

        var r = s.Report!;
        Assert.NotNull(r);
        Assert.Equal(3, r.Discovered);
        Assert.Equal(2, r.ExactCandidates);
        Assert.Equal(2, r.FullyHashed);
        Assert.Equal(1, r.Skipped["Names you excluded"]);
        Assert.Equal(1, r.Skipped["Hidden files"]);
        Assert.Equal(1, r.Skipped["Smaller than the minimum size"]);
        Assert.Single(groups);
        Assert.Equal(r.Discovered + r.Skipped.Values.Sum(), 3 + 3);               // nothing vanished unaccounted

        var stored = e.Store.GetScanReport(s.ScanId);                             // persisted for the history view
        Assert.NotNull(stored);
        Assert.Equal(r.Discovered, stored!.Discovered);
        Assert.Equal(r.Skipped["Hidden files"], stored.Skipped["Hidden files"]);
    }

    [Fact]
    public async Task Missing_root_is_reported_as_a_problem_not_ignored()
    {
        using var e = new TestEnv();
        e.Write("a.bin", TestEnv.Bytes(9, 100));
        var o = e.Options(x => x.Roots.Add(Path.Combine(e.Root, "does-not-exist")));
        var (s, _) = await e.Scan(o);
        Assert.True(s.Report!.InaccessibleFolders >= 1);
        Assert.Contains(s.Report.Problems, p => p.Contains("does-not-exist"));
    }
}
