using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;

namespace DupScout.Tests.Engine;

public class QuarantineTests
{
    private static QuarantinePlan PlanFor(TestEnv e, params string[] paths) =>
        e.Quarantine.Plan("test", paths.Select(p => (p, GroupKind.Exact)));

    [Fact]
    public void Move_verifies_hash_logs_manifest_and_restore_puts_files_back()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(1, 30_000);
        var a = e.Write("a/photo.jpg", data); var b = e.Write("b/photo.jpg", data);
        var mt = new DateTime(2023, 5, 6, 7, 8, 9, DateTimeKind.Utc); File.SetLastWriteTimeUtc(b, mt);
        var hash = Hasher.Sha256Simple(b);
        var plan = PlanFor(e, b);
        Assert.Single(plan.Moves);
        Assert.False(File.Exists(plan.Moves[0].QuarantinePath));          // planning touches nothing
        var res = e.Quarantine.Execute(plan);
        Assert.Equal(1, res.Succeeded); Assert.Equal(0, res.Failed);
        Assert.False(File.Exists(b)); Assert.True(File.Exists(a));
        Assert.Equal(hash, Hasher.Sha256Simple(plan.Moves[0].QuarantinePath));
        var op = Assert.Single(e.Quarantine.ListOps());
        Assert.True(File.Exists(op.ManifestPath));
        Assert.Contains("photo.jpg", File.ReadAllText(op.ManifestPath!));

        var rr = e.Quarantine.Restore(res.OpId);
        Assert.Equal(1, rr.Succeeded);
        Assert.True(File.Exists(b));
        Assert.Equal(hash, Hasher.Sha256Simple(b));
        Assert.Equal(mt, File.GetLastWriteTimeUtc(b));
        Assert.False(File.Exists(plan.Moves[0].QuarantinePath));
    }

    [Fact]
    public void Same_filename_from_different_folders_never_overwrites()
    {
        using var e = new TestEnv();
        var a = e.Write("x/same.txt", TestEnv.Bytes(1, 500)); var b = e.Write("y/same.txt", TestEnv.Bytes(2, 500));
        var plan = PlanFor(e, a, b);
        Assert.Equal(2, plan.Moves.Select(m => m.QuarantinePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var res = e.Quarantine.Execute(plan);
        Assert.Equal(2, res.Succeeded);
    }

    [Fact]
    public void Restore_does_not_overwrite_a_file_that_reappeared_at_the_original_path()
    {
        using var e = new TestEnv();
        var a = e.Write("a/doc.txt", TestEnv.Bytes(1, 800));
        var res = e.Quarantine.Execute(PlanFor(e, a));
        File.WriteAllText(a, "someone created a new file here");
        var rr = e.Quarantine.Restore(res.OpId);
        Assert.Equal(1, rr.Succeeded);
        Assert.Equal("someone created a new file here", File.ReadAllText(a));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(a)!, "doc (restored 1).txt")));
    }

    [Fact]
    public void Protected_system_files_and_files_inside_review_folder_are_refused()
    {
        using var e = new TestEnv();
        var win = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
        var inside = Path.Combine(e.Review, "already.txt"); File.WriteAllText(inside, "x");
        var plan = PlanFor(e, win, inside, Path.Combine(e.Files, "missing.txt"));
        Assert.Empty(plan.Moves);
        Assert.Equal(3, plan.Refused.Count);
        Assert.True(File.Exists(win));
    }

    [SkippableFact]
    public void Cross_volume_path_copies_verifies_then_removes_source()
    {
        // Map the test folder to a drive letter: same disk, but a different path root => exercises the copy+verify branch.
        // SubstDrive serialises mappings machine-wide and proves the mapping works (see its comment for the race this replaced).
        using var e = new TestEnv();
        using var sd = SubstDrive.Map(e.Files);
        var drive = sd.Drive;
        Assert.True(Directory.Exists(drive + "\\"));
        var data = TestEnv.Bytes(3, 2_000_000);
        var src = sd.Root + "big.bin"; File.WriteAllBytes(src, data);
        var plan = e.Quarantine.Plan("xvol", new[] { (src, GroupKind.Exact) });
        Assert.False(plan.Moves[0].SameVolume);
        Assert.True(plan.HasCrossVolume);
        var res = e.Quarantine.Execute(plan);
        Assert.True(res.Succeeded == 1, QuarantineDiag.Explain(e.Quarantine, res, "execute"));
        Assert.False(File.Exists(src));
        Assert.Equal(Hasher.Sha256Simple(plan.Moves[0].QuarantinePath), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)));
        var rr = e.Quarantine.Restore(res.OpId);
        Assert.True(rr.Succeeded == 1, QuarantineDiag.Explain(e.Quarantine, rr, "restore"));
        Assert.Equal(data.Length, new FileInfo(src).Length);
    }

    [Fact]
    public void Locked_file_fails_gracefully_and_original_stays_put()
    {
        using var e = new TestEnv();
        var a = e.Write("a.txt", TestEnv.Bytes(1, 1000));
        var ok = e.Write("ok.txt", TestEnv.Bytes(2, 1000));
        using var hold = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read);   // blocks rename/delete
        var res = e.Quarantine.Execute(PlanFor(e, a, ok));
        Assert.Equal(1, res.Failed); Assert.Equal(1, res.Succeeded);
        Assert.True(File.Exists(a));
        Assert.False(File.Exists(ok));
    }

    [Fact]
    public void Interrupted_operations_are_reconciled_on_startup()
    {
        using var e = new TestEnv();
        var a = e.Write("a.txt", TestEnv.Bytes(1, 1000));
        var plan = PlanFor(e, a);
        var res = e.Quarantine.Execute(plan);
        // simulate a crash: put the journal back into "Running/Verified" while the move had actually completed
        using (var c = e.Store.OpenRead())
        {
            Core_Exec(c, "UPDATE quarantine_ops SET state='Running'; UPDATE quarantine_items SET state='Verified';");
        }
        Assert.Equal(1, e.Quarantine.RecoverInterrupted());
        Assert.Equal("Moved", Assert.Single(e.Quarantine.GetItems(res.OpId)).State);
        Assert.Equal(1, e.Quarantine.Restore(res.OpId).Succeeded);
    }

    private static void Core_Exec(Microsoft.Data.Sqlite.SqliteConnection c, string sql) => DupScout.Core.Storage.Database.Exec(c, sql);

    [Fact]
    public void History_can_be_rebuilt_from_manifests_after_database_loss()
    {
        using var e = new TestEnv();
        var a = e.Write("a.txt", TestEnv.Bytes(1, 1000));
        e.Quarantine.Execute(PlanFor(e, a));
        using var e2 = new TestEnv();                                       // fresh database, same review folder
        var q2 = new QuarantineService(e2.Store, e.Review);
        Assert.Equal(1, q2.ReimportManifests());
        var op = Assert.Single(q2.ListOps());
        Assert.Equal(1, op.Restorable);
        Assert.Equal(1, q2.Restore(op.Id).Succeeded);
        Assert.True(File.Exists(a));
    }
}
