using System.Runtime.InteropServices;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;

namespace DupScout.Tests.Engine;

/// <summary>
/// 5.1.1 audit of the duplicate -> review folder -> restore chain: interrupted, cancelled and failing copies, read-only files, files edited in the review folder,
/// one file under two paths. Cross-volume behaviour is forced with a hand-made plan (SameVolume = false); real drive-letter tests use SubstDrive.
/// </summary>
public class QuarantineAuditTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static QuarantinePlan CrossPlan(TestEnv e, string src)
    {
        var fi = new FileInfo(src);
        var dest = Path.Combine(e.Review, "20260101-000000", "ExactDuplicates", "0001_" + fi.Name);
        return new QuarantinePlan("cross", e.Review, new[] { new PlannedMove(Path.GetFullPath(src), dest, fi.Length, "ExactDuplicates", false, "Different drive") }, Array.Empty<string>());
    }

    private static string[] LeftoversInReview(TestEnv e) =>
        Directory.EnumerateFiles(e.Review, "*", SearchOption.AllDirectories).Where(f => !f.Contains(@"\_manifests\")).ToArray();

    private static RemovalMember Member(string path, bool remove)
    {
        var fi = new FileInfo(path);
        return new RemovalMember(path, fi.Length, fi.LastWriteTimeUtc, null, remove);
    }

    // ---------------- interrupted / failing copies ----------------
    [Fact]
    public void A_crash_in_the_middle_of_a_cross_drive_copy_leaves_the_original_and_no_half_file_under_the_final_name()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(1, 5_000_000);
        var src = e.Write("a/big.bin", data);
        var plan = CrossPlan(e, src);
        using var reached = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        int chunks = 0;
        e.Quarantine.FaultInjection = (point, _) => { if (point == "copy-chunk" && Interlocked.Increment(ref chunks) == 2) { reached.Set(); release.Wait(Wait); } };
        var run = Task.Run(() => e.Quarantine.Execute(plan));
        Assert.True(reached.Wait(Wait));
        try
        {
            // the process "dies" here: this is exactly what is on disk and in the journal
            var dst = plan.Moves[0].QuarantinePath;
            Assert.False(File.Exists(dst), "a half-written copy must not have the final name");
            var partial = Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(dst)!, "*" + QuarantineService.PartialSuffix));
            Assert.True(new FileInfo(partial).Length < data.Length);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)), Hasher.Sha256Simple(src));      // the original is untouched
            var op = Assert.Single(e.Quarantine.ListOps());
            Assert.Equal("Running", op.State);
            Assert.Equal("Pending", Assert.Single(e.Quarantine.GetItems(op.Id)).State);
            Assert.True(File.Exists(op.ManifestPath!));                                                                             // the journal existed before the first byte was copied
        }
        finally { release.Set(); }
        Assert.Equal(1, run.Result.Succeeded);                       // let it finish normally afterwards
        Assert.True(File.Exists(plan.Moves[0].QuarantinePath)); Assert.False(File.Exists(src));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(plan.Moves[0].QuarantinePath)!, "*" + QuarantineService.PartialSuffix));
    }

    [Fact]
    public void Startup_recovery_removes_an_unfinished_copy_and_marks_the_item_untouched()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(2, 3000);
        var a = e.Write("a.bin", data);
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        var item = Assert.Single(e.Quarantine.GetItems(res.OpId));
        // reconstruct a crash during a cross-drive copy: original in place, an unfinished copy next to where the final one would go, journal still "Running"
        File.Move(item.QuarantinePath, a);
        File.WriteAllBytes(item.QuarantinePath + QuarantineService.PartialSuffix, data[..1000]);
        using (var c = e.Store.OpenRead()) DupScout.Core.Storage.Database.Exec(c, "UPDATE quarantine_ops SET state='Running'; UPDATE quarantine_items SET state='Pending';");
        Assert.Equal(1, e.Quarantine.RecoverInterrupted());
        var after = Assert.Single(e.Quarantine.GetItems(res.OpId));
        Assert.Equal("Failed", after.State); Assert.Contains("original untouched", after.Error);
        Assert.False(File.Exists(item.QuarantinePath + QuarantineService.PartialSuffix));
        Assert.False(File.Exists(item.QuarantinePath));
        Assert.Equal(Hasher.Sha256Simple(a), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)));
        Assert.Equal(0, e.Quarantine.Restore(res.OpId).Succeeded);   // a failed item is never "restored"
        Assert.True(File.Exists(a));
    }

    [Fact]
    public void Cancelling_in_the_middle_of_a_cross_drive_copy_stops_at_once_and_leaves_no_trace()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(3, 5_000_000);
        var src = e.Write("a/big.bin", data);
        using var cts = new CancellationTokenSource();
        int chunks = 0;
        e.Quarantine.FaultInjection = (point, _) => { if (point == "copy-chunk" && Interlocked.Increment(ref chunks) == 2) cts.Cancel(); };
        var res = e.Quarantine.Execute(CrossPlan(e, src), null, cts.Token);
        Assert.Equal(0, res.Succeeded);
        Assert.Equal(OutcomeKind.Cancelled, Assert.Single(res.Files).Kind);
        Assert.True(chunks < 5, "the copy must stop at the next chunk, not run to the end");
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)), Hasher.Sha256Simple(src));
        Assert.Empty(LeftoversInReview(e));                           // no partial, no final file
    }

    [Fact]
    public void A_full_destination_disk_fails_with_a_plain_reason_and_leaves_the_original_and_no_partial_file()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(4, 4_000_000);
        var src = e.Write("a/big.bin", data);
        int chunks = 0;
        e.Quarantine.FaultInjection = (point, _) => { if (point == "copy-chunk" && Interlocked.Increment(ref chunks) == 2) throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)); };
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.Equal(1, res.Failed);
        var o = Assert.Single(res.Files);
        Assert.Equal(OutcomeKind.Failed, o.Kind); Assert.Contains("space", o.Headline);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)), Hasher.Sha256Simple(src));
        Assert.Empty(LeftoversInReview(e));
        Assert.Equal("Failed", Assert.Single(e.Quarantine.GetItems(res.OpId)).State);
    }

    [Fact]
    public void A_file_that_grows_while_it_is_being_copied_is_not_removed_and_the_copy_is_discarded()
    {
        using var e = new TestEnv();
        var src = e.Write("a/live.log", TestEnv.Bytes(5, 4_000_000));
        int chunks = 0;
        e.Quarantine.FaultInjection = (point, _) =>
        {
            if (point == "copy-chunk" && Interlocked.Increment(ref chunks) == 2)
                using (var w = new FileStream(src, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) w.Write(new byte[] { 1, 2, 3 });
        };
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.Equal(0, res.Succeeded); Assert.Equal(1, res.Failed);
        Assert.Equal(OutcomeKind.NotMoved, Assert.Single(res.Files).Kind);
        Assert.True(File.Exists(src)); Assert.Equal(4_000_003, new FileInfo(src).Length);      // the user's file, with the new bytes, still in place
        Assert.Empty(LeftoversInReview(e));
    }

    [Fact]
    public void A_file_changed_after_the_copy_was_verified_but_before_the_source_is_removed_is_kept()
    {
        using var e = new TestEnv();
        var src = e.Write("a/edited.bin", TestEnv.Bytes(6, 100_000));
        e.Quarantine.FaultInjection = (point, _) => { if (point == "before-source-delete") File.AppendAllText(src, "late edit"); };
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.Equal(0, res.Succeeded);
        Assert.True(File.Exists(src)); Assert.EndsWith("late edit", File.ReadAllText(src, System.Text.Encoding.Latin1));
        Assert.Empty(LeftoversInReview(e));                           // the verified copy of the OLD content is dropped, not left as a stray "duplicate"
    }

    [Fact]
    public void A_copy_that_fails_hash_verification_is_discarded_and_the_original_stays()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(7, 200_000);
        var src = e.Write("a/x.bin", data);
        e.Quarantine.FaultInjection = (point, path) =>
        {
            if (point != "copied") return;
            using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite); f.Position = 1234; f.WriteByte(0xEE);       // silent corruption of the new copy
        };
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.Equal(1, res.Failed);
        Assert.Contains("verified", Assert.Single(res.Files).Headline);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)), Hasher.Sha256Simple(src));
        Assert.Empty(LeftoversInReview(e));
    }

    [Fact]
    public void A_read_only_file_can_be_moved_across_drives_and_the_review_copy_keeps_the_flag()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(8, 50_000);
        var src = e.Write("a/ro.bin", data);
        File.SetAttributes(src, FileAttributes.ReadOnly | FileAttributes.Archive);
        var plan = CrossPlan(e, src);
        var res = e.Quarantine.Execute(plan);
        Assert.True(res.Succeeded == 1, QuarantineDiag.Explain(e.Quarantine, res, "execute"));
        Assert.False(File.Exists(src));
        Assert.True((File.GetAttributes(plan.Moves[0].QuarantinePath) & FileAttributes.ReadOnly) != 0);
    }

    [Fact]
    public void A_locked_file_across_drives_fails_and_leaves_no_stray_copy_in_the_review_folder()
    {
        using var e = new TestEnv();
        var src = e.Write("a/locked.bin", TestEnv.Bytes(9, 50_000));
        using var hold = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read);        // readers may copy, nobody may delete it
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.Equal(1, res.Failed);
        Assert.True(File.Exists(src));
        Assert.Empty(LeftoversInReview(e));
    }

    // ---------------- restore ----------------
    [Fact]
    public void Restoring_twice_does_nothing_the_second_time()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(10, 5000);
        var a = e.Write("a/p.jpg", data);
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        Assert.Equal(1, e.Quarantine.Restore(res.OpId).Succeeded);
        var again = e.Quarantine.Restore(res.OpId);
        Assert.Equal(0, again.Succeeded); Assert.Equal(0, again.Failed);
        Assert.Equal(data, File.ReadAllBytes(a));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(a)!, "p (restored 1).jpg")));
        Assert.Equal(2, e.Quarantine.ListOps().Count);              // the move and the one restore that did something
    }

    [Fact]
    public void Two_restores_started_at_the_same_time_restore_once_and_the_journal_stays_true()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(19, 3_000_000);
        var a = e.Write("a/p.jpg", data);
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        using var go = new ManualResetEventSlim();
        var t1 = Task.Run(() => { go.Wait(); return e.Quarantine.Restore(res.OpId); });
        var t2 = Task.Run(() => { go.Wait(); return e.Quarantine.Restore(res.OpId); });
        go.Set();
        var r = Task.WhenAll(t1, t2).Result;
        Assert.Equal(1, r.Sum(x => x.Succeeded)); Assert.Equal(0, r.Sum(x => x.Failed));
        Assert.Equal("Restored", Assert.Single(e.Quarantine.GetItems(res.OpId)).State);
        Assert.Equal(data, File.ReadAllBytes(a));
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(a)!));        // no "(restored 1)" twin
    }

    [Fact]
    public void A_file_edited_in_the_review_folder_is_restored_as_edited_and_the_user_is_told()
    {
        using var e = new TestEnv();
        var a = e.Write("a/note.txt", TestEnv.Bytes(11, 2000));
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        var q = Assert.Single(e.Quarantine.GetItems(res.OpId)).QuarantinePath;
        File.WriteAllText(q, "I edited this in Explorer");
        var rr = e.Quarantine.Restore(res.OpId, acceptChanged: true);             // the user was asked and said yes
        Assert.True(rr.Succeeded == 1, QuarantineDiag.Explain(e.Quarantine, rr, "restore"));
        Assert.Equal("I edited this in Explorer", File.ReadAllText(a));            // the user's edit is not lost and not blocked
        Assert.Contains("changed", Assert.Single(rr.Files).Headline);
        Assert.False(File.Exists(q));
        Assert.Equal("Restored", Assert.Single(e.Quarantine.GetItems(res.OpId)).State);
    }

    [SkippableFact]
    public void Restore_to_a_drive_that_is_gone_explains_the_drive_and_does_not_say_nothing_needs_doing()
    {
        using var e = new TestEnv();
        char free = "QPONM".FirstOrDefault(c => !Directory.Exists(c + ":\\"));
        Skip.If(free == default, "no unused drive letter");
        var a = e.Write("orig/photo.jpg", TestEnv.Bytes(12, 500));
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        using (var c = e.Store.OpenRead()) DupScout.Core.Storage.Database.Exec(c, $"UPDATE quarantine_items SET original_path='{free}:\\\\Photos\\\\photo.jpg'");
        // the preview normally stops this earlier; a direct call must still give an honest message
        var r = e.Quarantine.Restore(res.OpId);
        Assert.Equal(1, r.Failed);
        var o = Assert.Single(r.Files);
        Assert.Contains("drive", o.Headline); Assert.DoesNotContain("Nothing needs to be done", o.Guidance ?? "");
        Assert.True(File.Exists(Assert.Single(e.Quarantine.GetItems(res.OpId)).QuarantinePath));
    }

    // ---------------- drive-letter (subst) tests: real cross-volume paths ----------------
    [SkippableFact]
    public void A_failing_restore_copy_leaves_no_half_file_at_the_original_place_and_can_be_repeated()
    {
        using var e = new TestEnv();
        using var sd = SubstDrive.Map(e.Files);
        var data = TestEnv.Bytes(13, 4_000_000);
        var src = sd.Root + "back.bin"; File.WriteAllBytes(src, data);
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (src, GroupKind.Exact) }));
        Assert.True(res.Succeeded == 1, QuarantineDiag.Explain(e.Quarantine, res, "execute"));
        int chunks = 0;
        e.Quarantine.FaultInjection = (point, _) => { if (point == "restore-chunk" && Interlocked.Increment(ref chunks) == 2) throw new IOException("The device is not ready.", unchecked((int)0x80070015)); };
        var bad = e.Quarantine.Restore(res.OpId);
        Assert.Equal(1, bad.Failed);
        Assert.False(File.Exists(src), "no half-written file at the original place");
        Assert.Empty(Directory.EnumerateFiles(sd.Root, "*" + QuarantineService.PartialSuffix));
        var item = Assert.Single(e.Quarantine.GetItems(res.OpId));
        Assert.Equal("Moved", item.State); Assert.True(File.Exists(item.QuarantinePath));       // still in the review folder, still restorable
        e.Quarantine.FaultInjection = null;
        var good = e.Quarantine.Restore(res.OpId);
        Assert.True(good.Succeeded == 1, QuarantineDiag.Explain(e.Quarantine, good, "second restore"));
        Assert.Equal(data, File.ReadAllBytes(src));
        Assert.False(File.Exists(item.QuarantinePath));
    }

    [SkippableFact]
    public void A_restore_copy_that_fails_verification_is_removed_and_the_review_copy_is_kept()
    {
        using var e = new TestEnv();
        using var sd = SubstDrive.Map(e.Files);
        var data = TestEnv.Bytes(14, 300_000);
        var src = sd.Root + "v.bin"; File.WriteAllBytes(src, data);
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (src, GroupKind.Exact) }));
        Assert.Equal(1, res.Succeeded);
        e.Quarantine.FaultInjection = (point, path) =>
        {
            if (point != "restore-copied") return;
            using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite); f.Position = 77; f.WriteByte(0xAB);
        };
        var bad = e.Quarantine.Restore(res.OpId);
        Assert.Equal(1, bad.Failed);
        Assert.False(File.Exists(src));
        Assert.Empty(Directory.EnumerateFiles(sd.Root, "*" + QuarantineService.PartialSuffix));
        Assert.True(File.Exists(Assert.Single(e.Quarantine.GetItems(res.OpId)).QuarantinePath));
    }

    [SkippableFact]
    public void A_read_only_file_survives_a_full_cross_drive_move_and_restore_with_content_time_and_flag()
    {
        using var e = new TestEnv();
        using var sd = SubstDrive.Map(e.Files);
        var data = TestEnv.Bytes(15, 120_000);
        var src = sd.Root + "ro.bin"; File.WriteAllBytes(src, data);
        var mt = new DateTime(2022, 3, 4, 5, 6, 7, DateTimeKind.Utc); File.SetLastWriteTimeUtc(src, mt);
        File.SetAttributes(src, FileAttributes.ReadOnly);
        var plan = e.Quarantine.Plan("t", new[] { (src, GroupKind.Exact) });
        Assert.False(plan.Moves[0].SameVolume);
        var res = e.Quarantine.Execute(plan);
        Assert.True(res.Succeeded == 1, QuarantineDiag.Explain(e.Quarantine, res, "execute"));
        var rr = e.Quarantine.Restore(res.OpId);
        Assert.True(rr.Succeeded == 1, QuarantineDiag.Explain(e.Quarantine, rr, "restore"));
        Assert.Equal(data, File.ReadAllBytes(src));
        Assert.Equal(mt, File.GetLastWriteTimeUtc(src));
        Assert.True((File.GetAttributes(src) & FileAttributes.ReadOnly) != 0);
        File.SetAttributes(src, FileAttributes.Normal);               // so the test folder can be cleaned up
    }

    // ---------------- one file under two paths ----------------
    [SkippableFact]
    public void A_path_that_is_only_another_name_of_the_kept_file_is_refused_so_one_copy_always_stays()
    {
        using var e = new TestEnv();
        using var sd = SubstDrive.Map(e.Files);
        var data = TestEnv.Bytes(16, 40_000);
        var keep = e.Write("a/dup.bin", data); var copy = e.Write("b/dup.bin", data);
        var alias = sd.Root + @"a\dup.bin";                              // the SAME file as `keep`, reached through the drive letter
        Assert.True(File.Exists(alias));
        var group = new RemovalGroup("dup.bin", new[] { Member(keep, false), Member(alias, true), Member(copy, true) });
        var plan = RemovalPlan.Build(e.Quarantine, "t", new[] { group });
        Assert.Contains(plan.Refused, r => r.Kind == RefusalKind.SameFile && string.Equals(r.Path, alias, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(Path.GetFullPath(copy), Assert.Single(plan.Items).Path, StringComparer.OrdinalIgnoreCase);
        var res = e.Quarantine.Execute(plan);
        Assert.Equal(1, res.Succeeded);
        Assert.True(File.Exists(keep)); Assert.True(File.Exists(alias)); Assert.False(File.Exists(copy));
    }

    [SkippableFact]
    public void The_same_file_ticked_under_two_paths_is_planned_once_and_never_removes_every_copy()
    {
        using var e = new TestEnv();
        using var sd = SubstDrive.Map(e.Files);
        var data = TestEnv.Bytes(17, 40_000);
        var a = e.Write("a/dup.bin", data); var b = e.Write("b/dup.bin", data);
        var aliasA = sd.Root + @"a\dup.bin"; var aliasB = sd.Root + @"b\dup.bin";
        // everything ticked except nothing: all four paths selected -> it must still leave one file in place
        var group = new RemovalGroup("dup.bin", new[] { Member(a, true), Member(aliasA, true), Member(b, true), Member(aliasB, true) });
        var plan = RemovalPlan.Build(e.Quarantine, "t", new[] { group });
        Assert.Empty(plan.Items);                                       // every member is selected: nothing leaves
        Assert.NotEmpty(plan.Refused);
        // two distinct files selected under both of their names, a third copy stays: each file is moved once
        var c = e.Write("c/dup.bin", data);
        var group2 = new RemovalGroup("dup.bin", new[] { Member(a, true), Member(aliasA, true), Member(b, true), Member(aliasB, true), Member(c, false) });
        var plan2 = RemovalPlan.Build(e.Quarantine, "t", new[] { group2 });
        Assert.Equal(2, plan2.Items.Count);
        var res = e.Quarantine.Execute(plan2);
        Assert.Equal(2, res.Succeeded); Assert.Equal(0, res.Failed);
        Assert.True(File.Exists(c));
    }

    [SkippableFact]
    public async Task Scanning_a_folder_together_with_its_drive_letter_never_lets_the_keep_others_selection_remove_every_copy()
    {
        using var e = new TestEnv();
        using var sd = SubstDrive.Map(e.Files);
        var data = TestEnv.Bytes(20, 60_000);
        e.Write("a/dup.bin", data); e.Write("b/dup.bin", data);
        var (_, groups) = await e.Scan(e.Options(o => o.Roots.Add(sd.Root)));          // the same two files are reachable by two roots
        var g = Assert.Single(groups);
        var keeper = g.Members.Single(m => m.IsSuggestedKeeper).File.Path;
        var others = g.Members.Select(m => m.File.Path).Where(p => !string.Equals(p, keeper, StringComparison.OrdinalIgnoreCase)).ToList();       // what "select the others" ticks
        var plan = RemovalPlan.Build(e.Quarantine, "t", new[] { RemovalGroup.FromGroup(g, others) });
        if (plan.CanExecute) Assert.Equal(1, e.Quarantine.Execute(plan).Succeeded);
        Assert.True(File.Exists(keeper), "the copy that was meant to stay must still be in its place");
        Assert.Equal(1, new[] { Path.Combine(e.Files, @"a\dup.bin"), Path.Combine(e.Files, @"b\dup.bin") }.Count(File.Exists));      // exactly one of the two real files left its place
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string newFile, string existing, IntPtr sec);

    [Fact]
    public void A_hard_link_is_a_separate_name_and_may_still_be_moved_while_the_other_name_stays()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(18, 40_000);
        var a = e.Write("a/x.bin", data);
        var link = Path.Combine(e.Files, "b", "x.bin"); Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Assert.True(CreateHardLink(link, a, IntPtr.Zero));
        var copy = e.Write("c/x.bin", data);
        var plan = RemovalPlan.Build(e.Quarantine, "t", new[] { new RemovalGroup("x.bin", new[] { Member(a, false), Member(link, true), Member(copy, true) }) });
        Assert.Empty(plan.Refused);
        Assert.Equal(2, plan.Items.Count);
        var res = e.Quarantine.Execute(plan);
        Assert.Equal(2, res.Succeeded);
        Assert.Equal(data, File.ReadAllBytes(a));                       // the kept name still has all the data
    }
}
