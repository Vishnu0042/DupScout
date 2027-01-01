using System.Diagnostics;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Safety;

/// <summary>Invariants of the shared safe-removal flow: never the last copy, never protected places, never a file changed after the scan, honest outcomes.</summary>
public class RemovalPlanTests
{
    private static RemovalMember Member(string path, bool remove, GroupKind kind = GroupKind.Exact, bool withHash = false)
    {
        var fi = new FileInfo(path);
        return new RemovalMember(path, fi.Exists ? fi.Length : 100, fi.Exists ? fi.LastWriteTimeUtc : DateTime.UtcNow, withHash && fi.Exists ? Hasher.Sha256Simple(path) : null, remove, kind);
    }

    private static RemovalPlan Plan(TestEnv e, string title, params RemovalMember[] members) =>
        RemovalPlan.Build(e.Quarantine, "test", new[] { new RemovalGroup(title, members) });

    // ---------------- keeper survival ----------------
    [Fact]
    public void Selecting_every_member_of_a_group_is_refused_and_nothing_is_planned()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(1, 5000);
        var a = e.Write("a/x.jpg", data); var b = e.Write("b/x.jpg", data);
        var plan = Plan(e, "x.jpg", Member(a, true), Member(b, true));
        Assert.Empty(plan.Items);
        Assert.False(plan.CanExecute);
        Assert.Equal(2, plan.Refused.Count(r => r.Kind == RefusalKind.LastCopy));
        Assert.True(File.Exists(a) && File.Exists(b));
    }

    [Fact]
    public void One_kept_copy_is_enough_and_is_listed_as_kept()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(2, 5000);
        var a = e.Write("a/x.jpg", data); var b = e.Write("b/x.jpg", data); var c = e.Write("c/x.jpg", data);
        var plan = Plan(e, "x.jpg", Member(a, false), Member(b, true), Member(c, true));
        Assert.Equal(2, plan.Count);
        Assert.Empty(plan.Refused);
        var g = Assert.Single(plan.Groups);
        Assert.Equal(Path.GetFullPath(a), Assert.Single(g.Kept).Path);
        Assert.Equal(2, g.MovedCount);
        Assert.All(plan.Items, i => Assert.Equal(Path.GetFullPath(a), Assert.Single(i.Kept).Path));
        Assert.Equal("Move 2 files to the review folder", plan.ConfirmText);
    }

    [Fact]
    public void A_keeper_that_is_missing_or_edited_does_not_count_as_a_surviving_copy()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(3, 4000);
        var keep = e.Write("a/keep.bin", data); var dup = e.Write("b/dup.bin", data);
        var kMember = Member(keep, false); var dMember = Member(dup, true);
        File.WriteAllBytes(keep, TestEnv.Bytes(9, 4100));              // keeper edited after the scan (size differs)
        var plan = Plan(e, "g", kMember, dMember);
        Assert.Empty(plan.Items);
        Assert.Contains(plan.Refused, r => r.Kind == RefusalKind.LastCopy);

        File.Delete(keep);                                              // test cleanup of our own temp file
        plan = Plan(e, "g", kMember, dMember);
        Assert.Empty(plan.Items);
        Assert.True(File.Exists(dup));
    }

    [Fact]
    public void A_file_that_is_a_keeper_in_one_group_but_removed_in_another_is_not_a_survivor()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(4, 3000);
        var a = e.Write("a.jpg", data); var b = e.Write("b.jpg", data);
        var g1 = new RemovalGroup("exact", new[] { Member(a, false), Member(b, true) });
        var g2 = new RemovalGroup("similar", new[] { Member(a, true, GroupKind.SimilarImage), Member(b, false, GroupKind.SimilarImage) });
        var plan = RemovalPlan.Build(e.Quarantine, "t", new[] { g1, g2 });
        // both a and b are removed somewhere, so neither can be the survivor of the other group
        Assert.Empty(plan.Items);
        Assert.Equal(2, plan.Refused.Count(r => r.Kind == RefusalKind.LastCopy));
    }

    [Fact]
    public void A_selected_file_that_is_refused_stays_in_place_and_counts_as_a_survivor_with_a_note()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(21, 3000);
        var a = e.Write("a.jpg", data);
        var inGit = e.Write("repo/.git/obj/b.jpg", data);                          // protected: refused, but it physically stays
        var plan = Plan(e, "g", Member(a, true), Member(inGit, true));
        var item = Assert.Single(plan.Items);
        Assert.Equal(Path.GetFullPath(a), item.Path);
        Assert.Contains(plan.Refused, r => r.Kind == RefusalKind.Protected);
        var kept = Assert.Single(item.Kept);
        Assert.Equal(Path.GetFullPath(inGit), kept.Path);
        Assert.NotNull(kept.Note);
        Assert.True(File.Exists(inGit));
    }

    [Fact]
    public void The_same_path_ticked_twice_is_planned_once()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(5, 3000);
        var a = e.Write("a.jpg", data); var b = e.Write("b.jpg", data);
        var plan = Plan(e, "g", Member(a, false), Member(b, true), Member(b, true));
        Assert.Single(plan.Items);
    }

    // ---------------- protected places ----------------
    [Fact]
    public void Protected_locations_are_refused_with_a_reason()
    {
        using var e = new TestEnv();
        var keep = e.Write("keep.bin", TestEnv.Bytes(6, 100));
        string win = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
        string pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "any", "file.dll");
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string profileRoot = Path.Combine(profile, "ntuser-like.dat");
        string msData = Path.Combine(profile, "AppData", "Roaming", "Microsoft", "Windows", "x.lnk");
        string git = Path.Combine(e.Files, "repo", ".git", "objects", "pack", "p.pack");
        string ssh = Path.Combine(profile, ".ssh", "id_rsa");
        string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DupScout", "dupscout.db");
        string sysRoot = Path.Combine(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!, "pagefile-like.sys");
        var paths = new[] { win, pf, profileRoot, msData, git, ssh, appData, sysRoot };
        var plan = Plan(e, "g", new[] { Member(keep, false) }.Concat(paths.Select(p => Member(p, true))).ToArray());
        Assert.Empty(plan.Items);
        Assert.Equal(paths.Length, plan.Refused.Count(r => r.Kind == RefusalKind.Protected));
        Assert.All(plan.Refused, r => Assert.False(string.IsNullOrWhiteSpace(r.Reason)));
        Assert.True(File.Exists(win));
    }

    [Fact]
    public void Files_inside_the_review_folder_and_outside_the_scanned_folders_are_refused()
    {
        using var e = new TestEnv();
        var keep = e.Write("scan/keep.bin", TestEnv.Bytes(7, 800));
        var inside = Path.Combine(e.Review, "moved.bin"); File.WriteAllBytes(inside, TestEnv.Bytes(7, 800));
        var elsewhere = Path.Combine(e.Root, "other", "dup.bin"); Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!); File.WriteAllBytes(elsewhere, TestEnv.Bytes(7, 800));
        var opts = new RemovalPlanOptions { ScannedRoots = new[] { Path.Combine(e.Files, "scan") } };
        var plan = RemovalPlan.Build(e.Quarantine, "t", new[] { new RemovalGroup("g", new[] { Member(keep, false), Member(inside, true), Member(elsewhere, true) }) }, opts);
        Assert.Empty(plan.Items);
        Assert.Contains(plan.Refused, r => r.Kind == RefusalKind.InReviewFolder);
        Assert.Contains(plan.Refused, r => r.Kind == RefusalKind.OutsideScannedFolders);
        Assert.True(File.Exists(elsewhere));
    }

    [Fact]
    public void Links_system_files_and_missing_files_are_refused()
    {
        using var e = new TestEnv();
        var keep = e.Write("keep.bin", TestEnv.Bytes(8, 500));
        var sys = e.Write("sys.bin", TestEnv.Bytes(8, 500)); File.SetAttributes(sys, FileAttributes.System);
        var missing = Path.Combine(e.Files, "missing.bin");
        var plan = Plan(e, "g", Member(keep, false), Member(sys, true), new RemovalMember(missing, 500, DateTime.UtcNow, null, true));
        Assert.Empty(plan.Items);
        Assert.Contains(plan.Refused, r => r.Kind == RefusalKind.SystemFile);
        Assert.Contains(plan.Refused, r => r.Kind == RefusalKind.Missing);
        File.SetAttributes(sys, FileAttributes.Normal);
    }

    // ---------------- changed since scan ----------------
    [Fact]
    public void A_file_edited_after_the_scan_is_refused_by_size_or_time()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(10, 3000);
        var keep = e.Write("keep.bin", data); var dup = e.Write("dup.bin", data); var dup2 = e.Write("dup2.bin", data);
        var m1 = Member(dup, true); var m2 = Member(dup2, true);
        File.WriteAllBytes(dup, TestEnv.Bytes(11, 3500));                          // different size
        File.SetLastWriteTimeUtc(dup2, File.GetLastWriteTimeUtc(dup2).AddMinutes(5)); // same size, newer time
        var plan = Plan(e, "g", Member(keep, false), m1, m2);
        Assert.Empty(plan.Items);
        Assert.Equal(2, plan.Refused.Count(r => r.Kind == RefusalKind.ChangedSinceScan));
        Assert.All(plan.Refused, r => Assert.Contains("Scan again", r.Reason));
    }

    [Fact]
    public void A_file_edited_between_planning_and_confirming_is_not_moved_size_time_or_content()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(12, 6000);
        var keep = e.Write("keep.bin", data);
        var bySize = e.Write("size.bin", data); var byTime = e.Write("time.bin", data); var byContent = e.Write("content.bin", data); var fine = e.Write("fine.bin", data);
        var plan = Plan(e, "g", Member(keep, false), Member(bySize, true, withHash: true), Member(byTime, true, withHash: true), Member(byContent, true, withHash: true), Member(fine, true, withHash: true));
        Assert.Equal(4, plan.Count);

        File.AppendAllText(bySize, "x");                                            // user edits while the dialog is open
        File.SetLastWriteTimeUtc(byTime, DateTime.UtcNow.AddHours(1));
        var mt = File.GetLastWriteTimeUtc(byContent);
        var changed = (byte[])data.Clone(); changed[100] ^= 0xFF;                   // same size, same time, different bytes
        File.WriteAllBytes(byContent, changed); File.SetLastWriteTimeUtc(byContent, mt);

        var res = e.Quarantine.Execute(plan);
        Assert.Equal(1, res.Succeeded); Assert.Equal(3, res.Failed);
        Assert.True(File.Exists(bySize) && File.Exists(byTime) && File.Exists(byContent));
        Assert.False(File.Exists(fine));
        Assert.Equal(3, res.Files.Count(o => o.Kind == OutcomeKind.NotMoved));
        Assert.All(res.Files.Where(o => o.Kind == OutcomeKind.NotMoved), o => Assert.Contains("scan", o.Guidance!, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Keeper_removed_after_planning_stops_the_move()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(13, 2000);
        var keep = e.Write("keep.bin", data); var dup = e.Write("dup.bin", data);
        var plan = Plan(e, "g", Member(keep, false), Member(dup, true));
        Assert.Equal(1, plan.Count);
        File.Delete(keep);                                                          // user deletes the keeper in Explorer meanwhile (test cleanup of our own temp file)
        var res = e.Quarantine.Execute(plan);
        Assert.Equal(0, res.Succeeded);
        Assert.True(File.Exists(dup));
        var o = Assert.Single(res.Files);
        Assert.Equal(OutcomeKind.NotMoved, o.Kind);
        Assert.Contains("keeps one copy", o.Guidance!, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------- happy path, outcomes ----------------
    [Fact]
    public void Confirmed_plan_moves_only_ticked_files_keeps_the_keeper_and_can_be_restored()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(14, 20_000);
        var keep = e.Write("keep/x.jpg", data); var dup = e.Write("dup/x.jpg", data);
        var plan = Plan(e, "x.jpg", Member(keep, false, withHash: true), Member(dup, true, withHash: true));
        var res = e.Quarantine.Execute(plan);
        Assert.Equal(1, res.Succeeded); Assert.Equal(0, res.Failed);
        Assert.True(File.Exists(keep)); Assert.False(File.Exists(dup));
        var o = Assert.Single(res.Files);
        Assert.Equal(OutcomeKind.Moved, o.Kind);
        Assert.True(File.Exists(o.ReviewPath));
        Assert.Equal(1, e.Quarantine.Restore(res.OpId).Succeeded);
        Assert.True(File.Exists(dup));
    }

    [Fact]
    public void A_locked_file_reports_a_plain_language_reason_and_stays_in_place()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(15, 2000);
        var keep = e.Write("keep.bin", data); var locked = e.Write("locked.bin", data);
        var plan = Plan(e, "g", Member(keep, false), Member(locked, true));
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read);
        var res = e.Quarantine.Execute(plan);
        var o = Assert.Single(res.Files);
        Assert.Equal(OutcomeKind.Failed, o.Kind);
        Assert.Contains("in use", o.Headline, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Close the program", o.Guidance!);
        Assert.True(File.Exists(locked));
    }

    [Fact]
    public void Read_only_files_warn_but_are_moved_and_restored()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(16, 2000);
        var keep = e.Write("keep.bin", data); var ro = e.Write("ro.bin", data);
        File.SetAttributes(ro, FileAttributes.ReadOnly);
        var plan = Plan(e, "g", Member(keep, false), Member(ro, true));
        var item = Assert.Single(plan.Items);
        Assert.Contains(item.Warnings, w => w.Kind == WarningKind.ReadOnly);
        Assert.True(plan.HasWarnings);
        var res = e.Quarantine.Execute(plan);
        Assert.Equal(1, res.Succeeded);
        var back = e.Quarantine.Restore(res.OpId);
        Assert.Equal(1, back.Succeeded);
        File.SetAttributes(ro, FileAttributes.Normal);
    }

    [Fact]
    public void Cancelling_marks_untouched_items_instead_of_leaving_them_pending()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(17, 1000);
        var keep = e.Write("keep.bin", data);
        var members = new List<RemovalMember> { Member(keep, false) };
        for (int i = 0; i < 4; i++) members.Add(Member(e.Write($"d{i}.bin", data), true));
        var plan = RemovalPlan.Build(e.Quarantine, "t", new[] { new RemovalGroup("g", members) });
        using var cts = new CancellationTokenSource();
        var progress = new Progress<(int, int)>();
        var res = e.Quarantine.Execute(plan, null, cts.Token);       // not cancelled: baseline
        Assert.Equal(4, res.Succeeded);

        var data2 = TestEnv.Bytes(18, 1000);
        var keep2 = e.Write("k2.bin", data2);
        var m2 = new List<RemovalMember> { Member(keep2, false) };
        for (int i = 0; i < 3; i++) m2.Add(Member(e.Write($"e{i}.bin", data2), true));
        var plan2 = RemovalPlan.Build(e.Quarantine, "t2", new[] { new RemovalGroup("g2", m2) });
        cts.Cancel();
        var res2 = e.Quarantine.Execute(plan2, null, cts.Token);
        Assert.Equal(0, res2.Succeeded);
        Assert.All(res2.Files, o => Assert.Equal(OutcomeKind.Cancelled, o.Kind));
        Assert.DoesNotContain(e.Quarantine.GetItems(res2.OpId), i => i.State == "Pending");
        Assert.True(File.Exists(Path.Combine(e.Files, "e0.bin")));
    }

    // ---------------- cross-volume: space check ----------------
    [SkippableFact]
    public void Not_enough_space_for_a_cross_drive_copy_blocks_the_plan()
    {
        using var e = new TestEnv();
        using var sd = SubstDrive.Map(e.Files);      // machine-wide serialised, proven usable (see SubstDrive)
        var drive = sd.Drive;
        {
            var data = TestEnv.Bytes(19, 100_000);
            var keep = drive + "\\keep.bin"; var dup = drive + "\\dup.bin";
            File.WriteAllBytes(keep, data); File.WriteAllBytes(dup, data);
            var tight = new RemovalPlanOptions { FreeSpace = _ => 1000 };
            var plan = RemovalPlan.Build(e.Quarantine, "t", new[] { new RemovalGroup("g", new[] { Member(keep, false), Member(dup, true) }) }, tight);
            Assert.True(plan.HasCrossVolume);
            Assert.NotNull(plan.Blocker);
            Assert.False(plan.CanExecute);
            Assert.Throws<InvalidOperationException>(() => e.Quarantine.Execute(plan));
            Assert.True(File.Exists(dup));
            var roomy = RemovalPlan.Build(e.Quarantine, "t", new[] { new RemovalGroup("g", new[] { Member(keep, false), Member(dup, true) }) }, new RemovalPlanOptions { FreeSpace = _ => 1L << 40 });
            Assert.Null(roomy.Blocker);
            var res = e.Quarantine.Execute(roomy);
            Assert.True(res.Succeeded == 1, QuarantineDiag.Explain(e.Quarantine, res, "execute"));
            Assert.True(File.Exists(keep)); Assert.False(File.Exists(dup));
        }
    }

    // ---------------- wording ----------------
    [Fact]
    public void Confirm_text_never_says_delete_and_reassurance_states_files_can_be_restored()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(20, 500);
        var keep = e.Write("k.bin", data); var one = e.Write("o.bin", data);
        var plan = Plan(e, "g", Member(keep, false), Member(one, true));
        Assert.Equal("Move 1 file to the review folder", plan.ConfirmText);
        Assert.DoesNotContain("delete", plan.ConfirmText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Nothing is deleted", RemovalPlan.ReassuranceText);
        Assert.Contains("put them back", RemovalPlan.ReassuranceText);
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException), "Access denied")]
    [InlineData(typeof(PathTooLongException), "too long")]
    [InlineData(typeof(FileNotFoundException), "no longer there")]
    public void Guidance_headlines_for_common_errors(Type exType, string expected)
    {
        var ex = (Exception)Activator.CreateInstance(exType, "x")!;
        var (kind, headline, guidance) = RemovalGuidance.Describe(ex);
        Assert.Equal(OutcomeKind.Failed, kind);
        Assert.Contains(expected, headline, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(guidance));
    }

    [Fact]
    public void Guidance_recognises_sharing_violation_disk_full_and_refusals()
    {
        Assert.Contains("in use", RemovalGuidance.Describe(new IOException("x", unchecked((int)0x80070020))).Headline, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("free space", RemovalGuidance.Describe(new IOException("x", unchecked((int)0x80070070))).Headline, StringComparison.OrdinalIgnoreCase);
        var r = RemovalGuidance.Describe(new MoveRefusedException(RefusalKind.ChangedSinceScan, "it changed"));
        Assert.Equal(OutcomeKind.NotMoved, r.Kind);
        Assert.Contains("original", RemovalGuidance.Describe(new IOException("Hash verification failed after copy; original left untouched")).Guidance, StringComparison.OrdinalIgnoreCase);
    }
}
