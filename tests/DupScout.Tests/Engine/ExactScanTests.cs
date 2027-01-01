using System.Runtime.InteropServices;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;

namespace DupScout.Tests.Engine;

public class ExactScanTests
{
    [Fact]
    public async Task Finds_exact_duplicates_across_all_extensions_including_unknown()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(1, 5000);
        foreach (var rel in new[] { "a/x.exe", "b/y.dll", "c/z.qqq", "d/noext", "e/p.iso", "f/q.docx" }) e.Write(rel, data);
        e.Write("u/unique.bin", TestEnv.Bytes(2, 5000));            // same size, different content
        e.Write("u/other.bin", TestEnv.Bytes(3, 777));
        var (s, groups) = await e.Scan();
        var g = Assert.Single(groups);
        Assert.Equal(GroupKind.Exact, g.Kind);
        Assert.Equal(6, g.Members.Count);
        Assert.Equal(5 * 5000, g.ReclaimableBytes);
        Assert.Single(g.Members, m => m.IsSuggestedKeeper);
        Assert.Equal(1, s.ExactGroups);
    }

    [Fact]
    public async Task Same_size_and_same_samples_but_different_middle_is_not_grouped()
    {
        using var e = new TestEnv();
        var a = TestEnv.Bytes(7, 1_000_000); var b = (byte[])a.Clone();
        b[200_000] ^= 0xFF;                                          // outside head/middle/tail samples => quick hash equal
        e.Write("a.bin", a); e.Write("b.bin", b);
        var (_, groups) = await e.Scan();
        Assert.Empty(groups);
    }

    [Fact]
    public async Task Empty_files_and_unicode_and_long_paths_are_handled()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(4, 3000);
        e.Write("日本語/фото/ключ ✓.dat", data); e.Write("emoji 😀/копія.dat", data);
        var deep = string.Join("/", Enumerable.Repeat("long_directory_name_segment", 12));   // > 260 chars
        e.Write(deep + "/deep.dat", data);
        e.Write("empty1.txt", Array.Empty<byte>()); e.Write("empty2.txt", Array.Empty<byte>());
        var (_, groups) = await e.Scan();
        var g = Assert.Single(groups);
        Assert.Equal(3, g.Members.Count);
        Assert.DoesNotContain(g.Members, m => m.File.Size == 0);
    }

    [Fact]
    public async Task Scanning_never_modifies_originals()
    {
        using var e = new TestEnv();
        var d = TestEnv.Bytes(5, 40_000);
        var paths = new[] { e.Write("a.bin", d), e.Write("b.bin", d), e.Write("c.bin", TestEnv.Bytes(6, 1234)) };
        string Snap() => string.Join("|", paths.Select(p => $"{Hasher.Sha256Simple(p)}:{File.GetLastWriteTimeUtc(p).Ticks}:{new FileInfo(p).Attributes}"));
        var before = Snap();
        await e.Scan(); await e.Scan();
        Assert.Equal(before, Snap());
        Assert.Equal(3, Directory.GetFiles(e.Files, "*", SearchOption.AllDirectories).Length);   // no temp files in scanned folder
    }

    [Fact]
    public async Task Rescan_reuses_cached_hashes()
    {
        using var e = new TestEnv();
        var d = TestEnv.Bytes(8, 2_000_000);
        e.Write("a.bin", d); e.Write("b.bin", d);
        long first = 0, second = 0;
        await e.Scan(progress: new Progress<ScanProgress>(p => first = Math.Max(first, p.BytesHashed)));
        await Task.Delay(300);
        var (_, groups) = await e.Scan(progress: new Progress<ScanProgress>(p => second = Math.Max(second, p.BytesHashed)));
        await Task.Delay(300);
        Assert.Single(groups);
        Assert.True(first >= 4_000_000, "first scan hashes both files");
        Assert.Equal(0, second);                                     // incremental: nothing re-hashed
    }

    [Fact]
    public async Task Cache_is_invalidated_when_content_changes_even_if_size_and_mtime_do_not()
    {
        using var e = new TestEnv();
        var mt = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var d = TestEnv.Bytes(9, 100_000);
        var a = e.Write("a.bin", d, mt); e.Write("b.bin", d, mt);
        Assert.Single((await e.Scan()).Groups);
        var changed = (byte[])d.Clone(); changed[10] ^= 0x55;       // inside the head sample
        File.WriteAllBytes(a, changed); File.SetLastWriteTimeUtc(a, mt);
        var (_, groups) = await e.Scan();
        Assert.Empty(groups);
    }

    [Fact]
    public async Task Locked_and_unreadable_files_do_not_crash_the_scan()
    {
        using var e = new TestEnv();
        var d = TestEnv.Bytes(10, 20_000);
        var locked = e.Write("locked.bin", d); e.Write("ok1.bin", d); e.Write("ok2.bin", d);
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var (s, groups) = await e.Scan();
        Assert.True(s.Errors >= 1);
        var g = Assert.Single(groups);
        Assert.Equal(2, g.Members.Count);
    }

    [Fact]
    public async Task Cancel_returns_cancelled_summary_and_a_rescan_completes()
    {
        using var e = new TestEnv();
        for (int i = 0; i < 400; i++) e.Write($"d{i % 20}/f{i}.bin", TestEnv.Bytes(i % 50, 300_000));
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(150);
        var (s1, _) = await e.Scan(ct: cts.Token);
        Assert.True(s1.Cancelled || s1.FilesIndexed > 0);
        var (s2, groups) = await e.Scan();
        Assert.False(s2.Cancelled);
        Assert.Equal(50, groups.Count);                              // 50 distinct contents x 8 copies
    }

    [Fact]
    public async Task Pause_blocks_progress_until_resume()
    {
        using var e = new TestEnv();
        var d = TestEnv.Bytes(11, 10_000);
        for (int i = 0; i < 20; i++) e.Write($"f{i}.bin", d);
        var control = new ScanControl(); control.Pause();
        var task = e.Scan(control: control);
        await Task.Delay(700);
        Assert.False(task.IsCompleted);
        control.Resume();
        var (_, groups) = await task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(groups);
    }

    [Fact]
    public async Task Exclusions_filters_and_hidden_files_are_respected()
    {
        using var e = new TestEnv();
        var d = TestEnv.Bytes(12, 4000);
        e.Write("keep/a.dat", d); e.Write("keep/b.dat", d); e.Write("skip/c.dat", d); e.Write("keep/d.tmp", d);
        var hidden = e.Write("keep/h.dat", d); File.SetAttributes(hidden, FileAttributes.Hidden);
        var (_, g1) = await e.Scan(e.Options(o => { o.ExcludeFolders.Add(Path.Combine(e.Files, "skip")); o.ExcludePatterns.Add("*.tmp"); }));
        Assert.Equal(2, Assert.Single(g1).Members.Count);
        var (_, g2) = await e.Scan(e.Options(o => o.IncludeHidden = true));
        Assert.Equal(5, Assert.Single(g2).Members.Count);
        var (_, g3) = await e.Scan(e.Options(o => o.IncludeExtensions.Add("tmp")));
        Assert.Empty(g3);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string newFile, string existing, IntPtr sec);

    [Fact]
    public async Task Hard_links_to_one_physical_file_are_not_reported_as_wasted_space()
    {
        using var e = new TestEnv();
        var a = e.Write("a.bin", TestEnv.Bytes(13, 50_000));
        Assert.True(CreateHardLink(Path.Combine(e.Files, "link.bin"), a, IntPtr.Zero));
        var (_, groups) = await e.Scan();
        Assert.Empty(groups);
        e.Write("real-copy.bin", File.ReadAllBytes(a));
        var (_, groups2) = await e.Scan();
        var g = Assert.Single(groups2);
        Assert.Equal(50_000, g.ReclaimableBytes);                    // hard link counted once
    }

    [Fact]
    public async Task Tiny_memory_budget_and_one_thread_still_completes()
    {
        using var e = new TestEnv();
        var d = TestEnv.Bytes(14, 8000);
        for (int i = 0; i < 30; i++) e.Write($"f{i}.bin", d);
        var (_, groups) = await e.Scan(e.Options(o => { o.Performance.Threads = 1; o.Performance.MemoryLimitMb = 128; }));
        Assert.Equal(30, Assert.Single(groups).Members.Count);
    }

    [Fact]
    public void Corrupt_database_is_moved_aside_and_recreated()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dupscout-corrupt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "x.db");
        File.WriteAllBytes(path, Enumerable.Repeat((byte)0x41, 4096).ToArray());
        var db = new Database(path);
        Assert.True(db.RecoveredFromCorruption);
        using var s = new Store(db);
        Assert.Empty(s.ListScans());
        Assert.Single(Directory.GetFiles(dir, "x.db.corrupt-*"));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch { }
    }
}
