using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Safety;

/// <summary>
/// 5.1.3 audit: a power cut during a cross-drive move or restore. Each drive commits its own file-system journal, so after the cut the drive of the original can have kept
/// the removal of the original while the other drive lost the rename that gave the verified copy its real name. The copy then still carries the temporary
/// ".dupscout-partial" name and is the ONLY copy left. Start-up recovery used to remove every such name (and the copy carries the original's old date, so the
/// "older than 10 minutes" rule never protected it). These tests recreate exactly that disk state and require that nothing is lost.
/// </summary>
public class PowerLossRecoveryTests
{
    private static void Crash(TestEnv e, string itemState)
    {
        using var c = e.Store.OpenRead();
        Database.Exec(c, $"UPDATE quarantine_ops SET state='Running'; UPDATE quarantine_items SET state='{itemState}';");
    }

    [Fact]
    public void A_verified_copy_whose_rename_was_lost_after_the_original_was_removed_is_completed_never_deleted()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(21, 300_000);
        var a = e.Write("photos/a.jpg", data);
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        var item = Assert.Single(e.Quarantine.GetItems(res.OpId));
        var partial = item.QuarantinePath + QuarantineService.PartialSuffix;
        File.Move(item.QuarantinePath, partial);                                  // the rename did not reach the disk ...
        File.SetLastWriteTimeUtc(partial, DateTime.UtcNow.AddYears(-2));         // ... and the copy carries the original's (old) date
        Crash(e, "Verified");
        Assert.False(File.Exists(a));                                             // the removal of the original did reach the disk

        e.Quarantine.RecoverInterrupted();

        Assert.False(File.Exists(partial));
        Assert.Equal(data, File.ReadAllBytes(item.QuarantinePath));
        Assert.Equal("Moved", Assert.Single(e.Quarantine.GetItems(res.OpId)).State);
        Assert.Equal(1, e.Quarantine.Restore(res.OpId).Succeeded);
        Assert.Equal(data, File.ReadAllBytes(a));
    }

    [Fact]
    public void An_unfinished_copy_is_removed_when_the_original_is_still_in_place()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(22, 200_000);
        var a = e.Write("photos/b.jpg", data);
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        var item = Assert.Single(e.Quarantine.GetItems(res.OpId));
        File.Move(item.QuarantinePath, a);                                        // the crash came before the original was removed: it is in place
        var partial = item.QuarantinePath + QuarantineService.PartialSuffix;
        File.WriteAllBytes(partial, data.AsSpan(0, 50_000).ToArray());            // and half a copy was written
        Crash(e, "Copied");

        e.Quarantine.RecoverInterrupted();

        Assert.False(File.Exists(partial));
        Assert.Equal(data, File.ReadAllBytes(a));
        Assert.Equal("Failed", Assert.Single(e.Quarantine.GetItems(res.OpId)).State);
    }

    [Fact]
    public void A_complete_copy_is_removed_as_redundant_when_the_original_is_still_in_place()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(23, 120_000);
        var a = e.Write("c.bin", data);
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        var item = Assert.Single(e.Quarantine.GetItems(res.OpId));
        File.Copy(item.QuarantinePath, a);                                        // the original was never removed
        File.Move(item.QuarantinePath, item.QuarantinePath + QuarantineService.PartialSuffix);
        Crash(e, "Verified");

        e.Quarantine.RecoverInterrupted();

        Assert.False(File.Exists(item.QuarantinePath + QuarantineService.PartialSuffix));
        Assert.Equal(data, File.ReadAllBytes(a));
    }

    [Fact]
    public void A_restore_copy_whose_rename_was_lost_after_the_review_copy_was_removed_is_put_back_never_deleted()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(24, 250_000);
        var a = e.Write("docs/report.pdf", data);
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        var item = Assert.Single(e.Quarantine.GetItems(res.OpId));
        // restore across drives: copy into a temporary name next to the original place, verify, rename, then remove the review copy.
        // The cut kept the removal of the review copy but lost the rename.
        var temp = Path.Combine(Path.GetDirectoryName(a)!, "~0a1b2c3d" + QuarantineService.PartialSuffix);
        File.WriteAllBytes(temp, data);
        File.SetLastWriteTimeUtc(temp, DateTime.UtcNow.AddYears(-1));
        File.Delete(item.QuarantinePath);
        Assert.False(File.Exists(a));

        e.Quarantine.RecoverInterrupted();

        Assert.False(File.Exists(temp));
        Assert.Equal(data, File.ReadAllBytes(a));
        var after = Assert.Single(e.Quarantine.GetItems(res.OpId));
        Assert.Equal("Restored", after.State);
        Assert.Equal(Path.GetFullPath(a), Path.GetFullPath(after.RestoredPath!), ignoreCase: true);
    }

    [Fact]
    public void An_unfinished_copy_that_no_journal_entry_explains_is_kept_not_deleted()
    {
        using var e = new TestEnv();
        var orphan = Path.Combine(e.Review, "20200101-000000", "ExactDuplicates", "0001_old.jpg" + QuarantineService.PartialSuffix);
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        File.WriteAllBytes(orphan, TestEnv.Bytes(25, 10_000));
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddYears(-1));          // the database lost the journal rows in the same cut

        e.Quarantine.RecoverInterrupted();

        Assert.True(File.Exists(orphan));
    }
}
