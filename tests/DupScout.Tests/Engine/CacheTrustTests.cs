using DupScout.Core.Models;

namespace DupScout.Tests.Engine;

/// <summary>
/// 5.2 audit: a cached SHA-256 or cached picture features must never survive a content change, even one that keeps the size and restores the modified time
/// (tools with a "keep file date" option, in-place editors, copy tools that preserve times). Size + modified time + the 3 x 64 KB fingerprint used to be the
/// only checks, so an edit outside the fingerprint windows was invisible to a rescan.
/// </summary>
public class CacheTrustTests
{
    private static void EditInPlaceKeepingTimes(string path, long offset)
    {
        var fi = new FileInfo(path); var (c, m, a) = (fi.CreationTimeUtc, fi.LastWriteTimeUtc, fi.LastAccessTimeUtc);
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite)) { fs.Position = offset; int b = fs.ReadByte(); fs.Position = offset; fs.WriteByte((byte)(b ^ 0x5A)); }
        File.SetCreationTimeUtc(path, c); File.SetLastWriteTimeUtc(path, m); File.SetLastAccessTimeUtc(path, a);
    }

    [Fact]
    public async Task An_edit_outside_the_fingerprint_windows_with_the_times_restored_is_not_reported_as_an_exact_duplicate()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(77, 1_000_000);
        e.Write("a/one.bin", data); var b = e.Write("b/two.bin", data);
        Assert.Single((await e.Scan()).Groups);
        EditInPlaceKeepingTimes(b, 200_000);                        // head window 0-64 KB, middle 468-532 KB, tail last 64 KB: 200,000 is in none
        var (_, groups) = await e.Scan();
        Assert.Empty(groups);
    }

    [Fact]
    public async Task An_unchanged_library_still_reuses_its_hashes()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(78, 2_000_000);
        e.Write("a.bin", data); e.Write("b.bin", data);
        await e.Scan();
        long rehashed = 0;
        var (_, groups) = await e.Scan(progress: new Sync(p => rehashed = Math.Max(rehashed, p.BytesHashed)));
        Assert.Single(groups);
        Assert.Equal(0, rehashed);
    }

    private sealed class Sync(Action<ScanProgress> f) : IProgress<ScanProgress> { public void Report(ScanProgress p) => f(p); }
}
