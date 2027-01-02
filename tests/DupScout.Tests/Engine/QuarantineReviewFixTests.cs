using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;

namespace DupScout.Tests.Engine;

/// <summary>5.1.1 review follow-ups: removal through a guard handle, a moved file is never stranded, shared locks, temp-file sweeping.</summary>
public class QuarantineReviewFixTests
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

    private static string Sha(byte[] b) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b));

    // ---------- 1: a live writer ----------
    [Fact]
    public void A_program_still_writing_to_the_original_blocks_its_removal_and_its_late_bytes_survive()
    {
        using var e = new TestEnv();
        var src = e.Write("a/live.log", TestEnv.Bytes(1, 100_000));
        FileStream? writer = null;
        e.Quarantine.FaultInjection = (point, _) =>
        {
            if (point != "before-source-delete") return;
            writer = new FileStream(src, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);      // a logger that keeps the file open
            writer.Write(new byte[] { 9, 9, 9, 9 }); writer.Flush();
        };
        try
        {
            var res = e.Quarantine.Execute(CrossPlan(e, src));
            Assert.Equal(0, res.Succeeded); Assert.Equal(1, res.Failed);
            Assert.Contains("in use", Assert.Single(res.Files).Headline);
            Assert.True(File.Exists(src));
            Assert.Empty(LeftoversInReview(e));                       // our verified copy of the OLD content is dropped
            Assert.Equal("Failed", Assert.Single(e.Quarantine.GetItems(res.OpId)).State);
        }
        finally { writer?.Dispose(); }
        Assert.Equal(100_004, new FileInfo(src).Length);              // the late bytes are in the user's file
    }

    // ---------- 2: same-volume rename must never strand the file ----------
    [Fact]
    public void A_lock_on_the_moved_file_after_a_same_drive_rename_leaves_it_recorded_as_moved_and_restorable()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(2, 50_000);
        var a = e.Write("a/p.jpg", data);
        FileStream? av = null;
        e.Quarantine.FaultInjection = (point, path) => { if (point == "after-rename") av = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); };      // "antivirus" holds it exclusively
        OpResult res;
        try { res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) })); }
        finally { av?.Dispose(); }
        Assert.Equal(1, res.Succeeded); Assert.Equal(0, res.Failed);
        var item = Assert.Single(e.Quarantine.GetItems(res.OpId));
        Assert.Equal("Moved", item.State);
        Assert.Contains("restored", item.Error);                      // says what really happened
        Assert.False(File.Exists(a)); Assert.True(File.Exists(item.QuarantinePath));
        e.Quarantine.FaultInjection = null;
        Assert.Equal(1, e.Quarantine.Restore(res.OpId).Succeeded);
        Assert.Equal(data, File.ReadAllBytes(a));
    }

    [Fact]
    public void A_cancel_that_arrives_right_after_a_same_drive_rename_does_not_report_the_moved_file_as_not_touched()
    {
        using var e = new TestEnv();
        var a = e.Write("a/p.jpg", TestEnv.Bytes(3, 50_000));
        using var cts = new CancellationTokenSource();
        e.Quarantine.FaultInjection = (point, _) => { if (point == "after-rename") cts.Cancel(); };
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }), null, cts.Token);
        Assert.Equal(1, res.Succeeded);
        Assert.Equal(OutcomeKind.Moved, Assert.Single(res.Files).Kind);
        Assert.Equal("Moved", Assert.Single(e.Quarantine.GetItems(res.OpId)).State);
        Assert.False(File.Exists(a));
    }

    // ---------- 4 and 8: another window / another service instance ----------
    [Fact]
    public void Recovery_in_a_second_window_does_not_touch_an_operation_that_is_running_in_the_first()
    {
        using var e = new TestEnv();
        var src = e.Write("a/big.bin", TestEnv.Bytes(4, 5_000_000));
        using var reached = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        int chunks = 0;
        e.Quarantine.FaultInjection = (point, _) => { if (point == "copy-chunk" && Interlocked.Increment(ref chunks) == 2) { reached.Set(); release.Wait(Wait); } };
        var run = Task.Run(() => e.Quarantine.Execute(CrossPlan(e, src)));
        Assert.True(reached.Wait(Wait));
        try
        {
            Assert.True(QuarantineService.AnyOperationRunning);                 // the window asks before closing now
            var second = new QuarantineService(e.Store, e.Review);              // what a second DupScout window (or ApplySettings) creates
            Assert.Equal(0, second.RecoverInterrupted());
            var op = Assert.Single(second.ListOps());
            Assert.Equal("Running", op.State);
            Assert.Equal("Pending", Assert.Single(second.GetItems(op.Id)).State);
        }
        finally { release.Set(); }
        Assert.Equal(1, run.Result.Succeeded);
    }

    [Fact]
    public void Recovery_waits_out_another_process_that_holds_the_operation_lock_and_recovers_once_it_is_gone()
    {
        using var e = new TestEnv();
        var a = e.Write("a.bin", TestEnv.Bytes(5, 1000));
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        using (var c = e.Store.OpenRead()) DupScout.Core.Storage.Database.Exec(c, "UPDATE quarantine_ops SET state='Running'; UPDATE quarantine_items SET state='Verified';");
        using var held = new ManualResetEventSlim(); using var free = new ManualResetEventSlim();
        var other = new Thread(() => { using var m = new Mutex(false, e.Quarantine.OperationLockName); m.WaitOne(); held.Set(); free.Wait(Wait); m.ReleaseMutex(); });
        other.Start();
        try
        {
            Assert.True(held.Wait(Wait));
            Assert.Equal(0, e.Quarantine.RecoverInterrupted());                  // somebody else is working: not a crash
            Assert.Equal("Running", Assert.Single(e.Quarantine.ListOps()).State);
        }
        finally { free.Set(); other.Join(); }
        Assert.Equal(1, e.Quarantine.RecoverInterrupted());
        Assert.Equal("Moved", Assert.Single(e.Quarantine.GetItems(res.OpId)).State);
    }

    [Fact]
    public void A_second_service_object_on_the_same_database_shares_the_operation_lock()
    {
        using var e = new TestEnv();
        var a = e.Write("a/big.bin", TestEnv.Bytes(6, 5_000_000));
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        var b = e.Write("b/big.bin", TestEnv.Bytes(7, 5_000_000));
        using var reached = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        int chunks = 0;
        e.Quarantine.FaultInjection = (point, _) => { if (point == "copy-chunk" && Interlocked.Increment(ref chunks) == 2) { reached.Set(); release.Wait(Wait); } };
        var run = Task.Run(() => e.Quarantine.Execute(CrossPlan(e, b)));
        Assert.True(reached.Wait(Wait));
        var second = new QuarantineService(e.Store, e.Review);
        var restore = Task.Run(() => second.Restore(res.OpId));
        try { Assert.False(restore.Wait(400), "a restore through another service object must wait for the running move"); }
        finally { release.Set(); }
        Assert.Equal(1, run.Result.Succeeded);
        Assert.Equal(1, restore.Result.Succeeded);
    }

    // ---------- 5: temp files ----------
    [Fact]
    public void Startup_sweep_removes_only_old_unfinished_copies_of_our_own_pattern()
    {
        using var e = new TestEnv();
        var a = e.Write("docs/x.txt", TestEnv.Bytes(8, 500));
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (a, GroupKind.Exact) }));
        var dir = Path.GetDirectoryName(a)!;
        var stale = Path.Combine(dir, "~0a1b2c3d" + QuarantineService.PartialSuffix);       // our restore pattern, old
        var fresh = Path.Combine(dir, "~ffffffff" + QuarantineService.PartialSuffix);       // our pattern, but young (may belong to a running copy)
        var foreign = Path.Combine(dir, "holiday" + QuarantineService.PartialSuffix);       // not our pattern: never touched
        var inReview = Path.Combine(e.Review, "20200101-000000", "0001_old" + QuarantineService.PartialSuffix);
        Directory.CreateDirectory(Path.GetDirectoryName(inReview)!);
        foreach (var f in new[] { stale, fresh, foreign, inReview }) File.WriteAllText(f, "partial");
        foreach (var f in new[] { stale, foreign, inReview }) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddHours(-3));
        Assert.Equal(1, e.Quarantine.SweepStalePartials());
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(inReview));        // 5.1.3: no journal entry explains it, so after a power cut it could be the only copy left: kept (PowerLossRecoveryTests)
        Assert.True(File.Exists(fresh)); Assert.True(File.Exists(foreign));
        Assert.Equal("Moved", Assert.Single(e.Quarantine.GetItems(res.OpId)).State);
    }

    [Fact]
    public async Task A_scan_never_indexes_an_unfinished_temporary_copy()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(9, 4000);
        e.Write("a/one.dat", data); e.Write("b/two" + QuarantineService.PartialSuffix, data);
        var (_, groups) = await e.Scan();
        Assert.Empty(groups);
    }

    [SkippableFact]
    public void A_file_with_a_very_long_name_restores_across_drives_because_the_temp_name_is_short()
    {
        using var e = new TestEnv();
        using var sd = SubstDrive.Map(e.Files);
        var data = TestEnv.Bytes(10, 20_000);
        var name = new string('n', 247) + ".bin";                      // 251 characters: the old temp name (name + 25) exceeded the 255 limit of one path component
        var src = sd.Root + name; File.WriteAllBytes(src, data);
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (src, GroupKind.Exact) }));
        Assert.True(res.Succeeded == 1, QuarantineDiag.Explain(e.Quarantine, res, "execute"));
        var rr = e.Quarantine.Restore(res.OpId);
        Assert.True(rr.Succeeded == 1, QuarantineDiag.Explain(e.Quarantine, rr, "restore"));
        Assert.Equal(data, File.ReadAllBytes(src));
    }

    // ---------- 10: erase people data also removes the pre-update copy that holds it ----------
    [Fact]
    public void Erasing_people_data_removes_the_safety_copies_which_all_can_hold_it()
    {
        using var e = new TestEnv();
        var people = e.Db.Path + ".bak-v5-people"; var part = people + ".partial"; var v4 = e.Db.Path + ".bak-v4";
        foreach (var f in new[] { people, part, v4 }) File.WriteAllText(f, "copy of rows");
        e.Store.ClearPeopleData();
        Assert.False(File.Exists(people)); Assert.False(File.Exists(part));
        Assert.False(File.Exists(v4));       // a version 4 database holds typed person names and face boxes
    }

    // ---------- 3: headless scheduled run never shows a dialog ----------
    [Fact]
    public void A_scheduled_run_that_cannot_open_its_database_exits_with_a_code_before_any_message_box()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !File.Exists(Path.Combine(d.FullName, "DupScout.sln"))) d = d.Parent;
        var text = File.ReadAllText(Path.Combine(d!.FullName, "src", "DupScout.App", "App.xaml.cs"));
        int startup = text.IndexOf("LogFallback(\"Startup failed\"", StringComparison.Ordinal);
        int exit = text.IndexOf("if (scheduled != null) { Shutdown(ScheduledDatabaseFailureExitCode)", StringComparison.Ordinal);
        int box = text.IndexOf("MessageBox.Show(\"DupScout could not open its data folder", StringComparison.Ordinal);
        Assert.True(startup > 0 && exit > startup && box > exit, "the scheduled exit must come after logging and before the dialog");
        Assert.Contains("ex is DupScout.Core.Storage.DatabaseOpenException", text);          // a database problem does not get the unrelated "profile folder writable" advice
    }

    // ---------- 6: restore must not delete a review copy that is being written ----------
    [SkippableFact]
    public void A_review_copy_that_is_being_written_during_a_cross_drive_restore_is_kept_and_the_user_is_told()
    {
        using var e = new TestEnv();
        using var sd = SubstDrive.Map(e.Files);
        var data = TestEnv.Bytes(11, 200_000);
        var src = sd.Root + "r.bin"; File.WriteAllBytes(src, data);
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (src, GroupKind.Exact) }));
        Assert.Equal(1, res.Succeeded);
        var review = Assert.Single(e.Quarantine.GetItems(res.OpId)).QuarantinePath;
        FileStream? writer = null;
        e.Quarantine.FaultInjection = (point, _) =>
        {
            if (point != "restore-copied") return;
            writer = new FileStream(review, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            writer.Write(new byte[] { 7, 7, 7 }); writer.Flush();
        };
        try
        {
            var rr = e.Quarantine.Restore(res.OpId);
            Assert.Equal(1, rr.Succeeded);
            Assert.Contains("left there", Assert.Single(rr.Files).Guidance);
        }
        finally { writer?.Dispose(); }
        Assert.Equal(data, File.ReadAllBytes(src));                   // restored
        Assert.True(File.Exists(review));                             // the review copy (with the late bytes) was not deleted
        Assert.Equal(data.Length + 3, new FileInfo(review).Length);
        Assert.Equal("Restored", Assert.Single(e.Quarantine.GetItems(res.OpId)).State);
    }
}
