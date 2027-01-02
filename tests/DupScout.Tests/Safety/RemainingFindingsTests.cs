using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;
using DupScout.Core.Search;
using DupScout.Tests.Engine;
using Xunit;

namespace DupScout.Tests.Safety;

/// <summary>The findings 5.3.1 left open or only partly fixed.</summary>
public sealed class RemainingFindingsTests
{
    // a hand-made plan with SameVolume = false forces the copy, verify, remove-the-source path on one disk
    private static QuarantinePlan CrossPlan(TestEnv e, string src)
    {
        var fi = new FileInfo(src);
        var dest = Path.Combine(e.Review, "20260101-000000", "ExactDuplicates", "0001_" + fi.Name);
        return new QuarantinePlan("cross", e.Review, new[] { new PlannedMove(Path.GetFullPath(src), dest, fi.Length, "ExactDuplicates", false, "Different drive") }, Array.Empty<string>());
    }

    // ---------------- F103: the source is removed through the handle that was checked ----------------
    [Fact]
    public void The_source_cannot_be_swapped_between_the_last_check_and_its_removal()
    {
        using var e = new TestEnv();
        var src = e.Write("a/x.bin", TestEnv.Bytes(6, 100_000));
        bool? swapped = null;
        e.Quarantine.FaultInjection = (point, path) =>
        {
            if (point != "before-delete") return;
            try { File.Move(path, path + ".aside"); File.WriteAllText(path, "somebody else's new file"); swapped = true; }
            catch (IOException) { swapped = false; }
            catch (UnauthorizedAccessException) { swapped = false; }
        };
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.False(swapped, "another program could replace the file after it was checked");
        Assert.Equal(1, res.Succeeded);
        Assert.False(File.Exists(src));
    }

    [Fact]
    public void A_source_that_was_replaced_by_another_file_with_the_same_size_and_time_is_not_removed()
    {
        using var e = new TestEnv();
        var src = e.Write("a/big.bin", new byte[(64 << 20) + 1]);          // over the limit up to which the content is hashed again
        var stamp = File.GetLastWriteTimeUtc(src);
        e.Quarantine.FaultInjection = (point, _) =>
        {
            if (point != "before-source-delete") return;
            File.Move(src, src + ".aside");
            var other = new byte[(64 << 20) + 1]; other[0] = 1;
            File.WriteAllBytes(src, other); File.SetLastWriteTimeUtc(src, stamp);
        };
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.Equal(0, res.Succeeded);
        Assert.True(File.Exists(src), "a file that was never copied was removed");
    }

    [Fact]
    public void A_read_only_source_is_still_moved()
    {
        using var e = new TestEnv();
        var src = e.Write("a/ro.bin", TestEnv.Bytes(6, 1000));
        File.SetAttributes(src, FileAttributes.ReadOnly);
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.Equal(1, res.Succeeded);
        Assert.False(File.Exists(src));
        var held = Assert.Single(e.Quarantine.GetItems(res.OpId)).QuarantinePath;
        Assert.True((File.GetAttributes(held) & FileAttributes.ReadOnly) != 0);
        File.SetAttributes(held, FileAttributes.Normal);
    }

    // ---------------- F86 / F53: cached results of a file that was edited with its time and size put back ----------------
    private sealed class ByteReader : IContentAnalyzer
    {
        public const int At = 100_000;      // outside the parts the quick fingerprint samples
        public int Offset = At;
        public int Extracted;
        public string Kind => "image";
        public int Version => 1;
        public FileCategory Category => FileCategory.Image;
        public bool Supports(string ext) => true;
        public FeatureResult? Extract(AnalysisInput input, CancellationToken ct) { Extracted++; return new FeatureResult(new[] { File.ReadAllBytes(input.File.Path)[Offset] }, null!); }
        public IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct) => Array.Empty<SimilarPair>();
    }

    private static FileRecord Index(TestEnv e, string path)
    {
        var fi = new FileInfo(path);
        var f = new FileRecord { Path = path, Size = fi.Length, Extension = fi.Extension, ModifiedUtc = fi.LastWriteTimeUtc, CreatedUtc = fi.CreationTimeUtc, Category = FileCategory.Image };
        e.Store.UpsertFiles(new[] { f }, 0, touchScan: false);
        return f;
    }

    private static async Task<byte> Run(TestEnv e, ByteReader a, FileRecord f)
    {
        var pipeline = new FeaturePipeline(e.Store, NullLog.Instance, new ToolLocator());
        using var gate = new SemaphoreSlim(1);
        await pipeline.EnsureAsync(a, new[] { f }, e.Options().Performance.Resolve(), gate, new ScanControl(), default);
        using var c = e.Db.Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT data FROM features WHERE file_id=" + f.Id;
        return ((byte[])cmd.ExecuteScalar()!)[0];
    }

    [Fact]
    public async Task A_file_edited_in_place_with_its_time_put_back_is_analysed_again()
    {
        using var e = new TestEnv();
        var path = e.Write("p/big.jpg", new byte[1 << 20]);
        var a = new ByteReader();
        Assert.Equal(0, await Run(e, a, Index(e, path)));
        Assert.Equal(0, await Run(e, a, Index(e, path)));
        Assert.Equal(1, a.Extracted);                                   // unchanged: the cached result is used

        var stamp = File.GetLastWriteTimeUtc(path);
        Thread.Sleep(50);
        using (var s = new FileStream(path, FileMode.Open, FileAccess.Write)) { s.Position = ByteReader.At; s.WriteByte(7); }
        File.SetLastWriteTimeUtc(path, stamp);
        Assert.Equal(7, await Run(e, a, Index(e, path)));
    }

    [Fact]
    public async Task A_cached_result_from_an_older_version_is_checked_against_the_file_once()
    {
        using var e = new TestEnv();
        var path = e.Write("p/small.jpg", new byte[150_000]);
        var a = new ByteReader();
        var f = Index(e, path);
        await Run(e, a, f);
        // what 5.3.1 left behind: a row without a change time, and a fingerprint in the file row that no longer matches the disk
        using (var c = e.Db.Open()) { using var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE features SET chg=NULL; UPDATE features SET quick='stale'; UPDATE files SET quick='stale', chg=NULL"; cmd.ExecuteNonQuery(); }
        await Run(e, a, Index(e, path));
        Assert.Equal(2, a.Extracted);
        await Run(e, a, Index(e, path));
        Assert.Equal(2, a.Extracted);
    }

    // ---------------- F75 / F98: a saved result keeps what the scan saw ----------------
    private static void Rewrite(TestEnv e, string path, byte[] data)
    {
        File.WriteAllBytes(path, data);
        var f = Index(e, path);                 // a later reference search shares the file rows and overwrites them
        f.Sha256 = Hasher.Sha256Simple(path); f.QuickHash = Hasher.QuickHash(path, f.Size).Quick;
        e.Store.SaveHashes(new[] { f });
    }

    [Fact]
    public async Task A_saved_group_is_not_refreshed_by_a_later_search()
    {
        using var e = new TestEnv();
        e.Write("g/a.bin", TestEnv.Bytes(1, 5000)); var b = Path.GetFullPath(e.Write("g/b.bin", TestEnv.Bytes(1, 5000)));
        var (_, groups) = await e.Scan();
        var before = Assert.Single(groups).Members.Single(m => m.File.Path == b).File;
        Rewrite(e, b, TestEnv.Bytes(2, 7000));
        var after = e.Store.LoadGroup(Assert.Single(groups).Id)!.Members.Single(m => m.File.Path == b).File;
        Assert.Equal(before.Size, after.Size);
        Assert.Equal(before.ModifiedUtc, after.ModifiedUtc);
        Assert.Equal(before.Sha256, after.Sha256);
    }

    [Fact]
    public void A_reopened_search_shows_what_it_found_then()
    {
        using var e = new TestEnv();
        var refPath = e.Write("r/ref.bin", TestEnv.Bytes(1, 5000)); var match = e.Write("r/copy.bin", TestEnv.Bytes(1, 5000));
        var reference = Index(e, refPath); var found = Index(e, match);
        found.Sha256 = Hasher.Sha256Simple(match);
        var id = e.Store.BeginRefSearch(new ReferenceSearchOptions { ReferencePath = refPath, Roots = { e.Files } }, reference, FileCategory.Other);
        e.Store.FinishRefSearch(id, "Completed", new RefSearchStats(0, 0, 0, 0, 0, 0, TimeSpan.Zero, 0), Array.Empty<string>(),
            new[] { new RefMatch(found, MatchClass.ExactBinary, "same bytes", "SHA-256", null, "", "") });
        var size = found.Size; var time = found.ModifiedUtc; var sha = found.Sha256; var refTime = reference.ModifiedUtc;
        Rewrite(e, match, TestEnv.Bytes(2, 7000));
        File.SetLastWriteTimeUtc(refPath, refTime.AddHours(1));
        var back = e.Store.LoadRefSearch(id)!;
        var f = Assert.Single(back.Matches).File;
        Assert.Equal((size, time, sha), (f.Size, f.ModifiedUtc, f.Sha256));
        Assert.Equal(refTime, back.Reference.ModifiedUtc);
    }

    // ---------------- F61: a file changed in the review folder is not put back without being asked ----------------
    [Fact]
    public void A_file_changed_in_the_review_folder_is_put_back_only_after_a_yes()
    {
        using var e = new TestEnv();
        var src = e.Write("a/x.bin", TestEnv.Bytes(6, 1000));
        var moved = e.Quarantine.Execute(CrossPlan(e, src));
        var item = Assert.Single(e.Quarantine.GetItems(moved.OpId));
        File.WriteAllText(item.QuarantinePath, "something else");

        var first = e.Quarantine.Restore(moved.OpId);
        Assert.Equal(0, first.Succeeded);
        Assert.Equal(item.Id, Assert.Single(first.Changed));
        Assert.False(File.Exists(src));
        Assert.True(File.Exists(item.QuarantinePath));

        var second = e.Quarantine.Restore(moved.OpId, first.Changed, acceptChanged: true);
        Assert.Equal(1, second.Succeeded);
        Assert.Equal("something else", File.ReadAllText(src));
    }

    // ---------------- extra NTFS streams survive the copy to another drive ----------------
    [Fact]
    public void A_cross_drive_move_keeps_the_extra_streams_of_a_file()
    {
        using var e = new TestEnv();
        var src = e.Write("a/x.bin", TestEnv.Bytes(6, 3_000_000));
        File.WriteAllText(src + ":author", "somebody");
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.Equal(1, res.Succeeded);
        var held = Assert.Single(e.Quarantine.GetItems(res.OpId)).QuarantinePath;
        Assert.Equal("somebody", File.ReadAllText(held + ":author"));
    }

    // ---------------- review: what the first scan after an update may keep, and what it must not throw away ----------------
    private static void Fingerprint(TestEnv e, FileRecord f)          // what the exact pass stores
    {
        var (q, _) = Hasher.QuickHash(f.Path, f.Size, out long chg);
        f.QuickHash = q; f.ChangeTime = chg; f.Sha256 = Hasher.Sha256Simple(f.Path);
        e.Store.SaveHashes(new[] { f });
    }

    [Theory]
    [InlineData("UPDATE features SET chg=NULL")]                              // analysed by 5.3.1, fingerprinted before the edit
    [InlineData("UPDATE features SET chg=NULL; UPDATE files SET chg=NULL")]   // and by a version older than change times
    public async Task A_stored_sha_of_an_edited_file_is_not_carried_over_by_the_update(string asOlderVersionsLeftIt)
    {
        using var e = new TestEnv();
        var path = e.Write("p/big.jpg", new byte[1 << 20]);
        var a = new ByteReader();
        var f = Index(e, path); Fingerprint(e, f);
        await Run(e, a, f);
        using (var c = e.Db.Open()) { using var cmd = c.CreateCommand(); cmd.CommandText = asOlderVersionsLeftIt; cmd.ExecuteNonQuery(); }
        var stamp = File.GetLastWriteTimeUtc(path);
        Thread.Sleep(50);
        using (var s = new FileStream(path, FileMode.Open, FileAccess.Write)) { s.Position = ByteReader.At; s.WriteByte(7); }
        File.SetLastWriteTimeUtc(path, stamp);
        await Run(e, a, Index(e, path));
        Assert.Null(Index(e, path).Sha256);
    }

    [Fact]
    public async Task A_sha_taken_a_moment_ago_survives_a_change_of_attributes()
    {
        using var e = new TestEnv();
        var path = e.Write("p/small.jpg", new byte[1000]);
        var a = new ByteReader { Offset = 10 };
        await Run(e, a, Index(e, path));
        Thread.Sleep(50);
        File.SetAttributes(path, FileAttributes.Hidden);
        var f = Index(e, path); Fingerprint(e, f);
        await Run(e, a, f);
        Assert.NotNull(f.Sha256);
        File.SetAttributes(path, FileAttributes.Normal);
    }
}
