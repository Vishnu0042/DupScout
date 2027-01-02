using System.Diagnostics;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;
using Xunit;

namespace DupScout.Tests.Safety;

/// <summary>The move journal, the review folder's contents and file names are all things someone else may have written.</summary>
public sealed class ReviewFolderTests
{
    private static (string Moved, OpResult Result) MoveOne(TestEnv e, string name = "photos/b.jpg")
    {
        var b = e.Write(name, TestEnv.Bytes(4, 600)); e.Write("photos/keeper.jpg", TestEnv.Bytes(4, 600));
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (b, GroupKind.Exact) }));
        Assert.Equal(1, res.Succeeded);
        return (b, res);
    }

    private static void Sql(TestEnv e, string sql, params (string, object)[] ps)
    {
        using var c = e.Db.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }

    private static void Cmd(string arguments)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + arguments) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact]
    public void Shortening_a_long_name_keeps_its_real_extension()
    {
        using var e = new TestEnv();
        var (_, res) = MoveOne(e, new string('a', 146) + ".exe.jpg");
        var held = Assert.Single(e.Quarantine.GetItems(res.OpId)).QuarantinePath;
        Assert.EndsWith(".jpg", held, StringComparison.OrdinalIgnoreCase);
        Assert.True(Path.GetFileName(held).Length <= 156);
    }

    [Fact]
    public void A_fake_manifests_folder_does_not_make_any_folder_a_review_folder()
    {
        using var e = new TestEnv();
        var (_, res) = MoveOne(e);
        var victim = e.Write("docs/precious.docx", TestEnv.Bytes(3, 500));
        Directory.CreateDirectory(Path.Combine(e.Files, "_manifests"));
        var elsewhere = Path.Combine(e.Root, "taken.docx");
        Sql(e, "UPDATE quarantine_ops SET root=@r; UPDATE quarantine_items SET quarantine_path=@q, original_path=@o", ("@r", e.Files), ("@q", victim), ("@o", elsewhere));
        Assert.Equal(0, e.Quarantine.Restore(res.OpId).Succeeded);
        Assert.True(File.Exists(victim)); Assert.False(File.Exists(elsewhere));
    }

    [Fact]
    public void A_folder_link_inside_the_review_folder_does_not_widen_it()
    {
        using var e = new TestEnv();
        var (_, res) = MoveOne(e);
        var victim = e.Write("docs/precious.docx", TestEnv.Bytes(3, 500));
        var link = Path.Combine(e.Review, "x");
        Cmd($"mklink /J \"{link}\" \"{Path.GetDirectoryName(victim)}\"");
        var elsewhere = Path.Combine(e.Root, "taken.docx");
        Sql(e, "UPDATE quarantine_items SET quarantine_path=@q, original_path=@o", ("@q", Path.Combine(link, "precious.docx")), ("@o", elsewhere));
        try
        {
            Assert.Equal(0, e.Quarantine.Restore(res.OpId).Succeeded);
            Assert.True(File.Exists(victim)); Assert.False(File.Exists(elsewhere));
        }
        finally { Directory.Delete(link); }     // the link only, never what it points to
    }

    [Fact]
    public void The_startup_tidy_up_does_not_walk_through_folder_links()
    {
        using var e = new TestEnv();
        var outside = Path.Combine(e.Files, "outside"); Directory.CreateDirectory(outside);
        var stray = Path.Combine(outside, "stray" + QuarantineService.PartialSuffix);
        File.WriteAllText(stray, "x"); File.SetLastWriteTimeUtc(stray, DateTime.UtcNow.AddDays(-1));
        var link = Path.Combine(e.Review, "x");
        Cmd($"mklink /J \"{link}\" \"{outside}\"");
        try
        {
            var log = new ListLog();
            new QuarantineService(e.Store, e.Review, log).SweepStalePartials();
            Assert.DoesNotContain(log.Lines, l => l.Contains("stray"));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void A_link_planted_under_the_record_s_temporary_name_is_not_written_through()
    {
        using var e = new TestEnv();
        var victim = e.Write("docs/precious.docx", TestEnv.Bytes(3, 500));
        var dir = Path.Combine(e.Review, "_manifests"); Directory.CreateDirectory(dir);
        for (int i = 1; i <= 3; i++) Cmd($"mklink /H \"{Path.Combine(dir, $"op-{i}.json.tmp")}\" \"{victim}\"");
        MoveOne(e);
        Assert.Equal(TestEnv.Bytes(3, 500), File.ReadAllBytes(victim));
    }

    [Fact]
    public void An_edited_journal_cannot_make_put_back_overwrite_a_file_with_the_record()
    {
        using var e = new TestEnv();
        var (_, res) = MoveOne(e);
        var victim = e.Write("docs/precious.docx", TestEnv.Bytes(3, 500));
        Sql(e, "UPDATE quarantine_ops SET manifest_path=@v", ("@v", victim));
        Assert.Equal(1, e.Quarantine.Restore(res.OpId).Succeeded);
        Assert.Equal(TestEnv.Bytes(3, 500), File.ReadAllBytes(victim));
    }

    [SkippableFact]
    public void A_short_name_through_this_computer_s_own_share_does_not_reach_the_startup_folders()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var shortName = ShortName(Path.Combine(appData, "Microsoft"));
        Skip.If(shortName == null, "short file names are switched off on this drive");
        var spelled = @"\\localhost\" + appData[..1] + "$" + Path.Combine(shortName!, "dupscout-test-no-such-file.cmd")[2..];
        using var e = new TestEnv();
        var (_, res) = MoveOne(e);
        Sql(e, "UPDATE quarantine_items SET original_path=@o", ("@o", spelled));
        // preview only: a failing test must not write into the user's profile
        Assert.Equal(RestoreIssue.Protected, Assert.Single(e.Quarantine.PreviewRestore(e.Quarantine.GetItems(res.OpId))).Issue);
    }

    [Fact]
    public void Absurd_sizes_in_the_journal_cannot_overflow_the_totals()
    {
        using var e = new TestEnv();
        var (_, res) = MoveOne(e);
        Sql(e, "UPDATE quarantine_items SET size=@s", ("@s", long.MaxValue));
        var items = e.Quarantine.GetItems(res.OpId);
        Assert.Equal(long.MaxValue >> 20, Assert.Single(items).Size);
    }

    [SkippableFact]
    public void Moving_to_another_drive_and_back_keeps_the_downloaded_from_internet_mark()
    {
        using var e = new TestEnv();
        var share = @"\\localhost\" + e.Review[..1] + "$" + e.Review[2..];
        Skip.IfNot(Directory.Exists(share), "no administrative share to act as a second drive");
        var q = new QuarantineService(e.Store, share);
        var b = e.Write("photos/b.jpg", TestEnv.Bytes(4, 600)); e.Write("photos/keeper.jpg", TestEnv.Bytes(4, 600));
        File.WriteAllText(b + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        var res = q.Execute(q.Plan("t", new[] { (b, GroupKind.Exact) }));
        Assert.Equal(1, res.Succeeded);
        var held = Assert.Single(q.GetItems(res.OpId)).QuarantinePath;
        Assert.Contains("ZoneId=3", File.ReadAllText(held + ":Zone.Identifier"));
        Assert.Equal(1, q.Restore(res.OpId).Succeeded);
        Assert.Contains("ZoneId=3", File.ReadAllText(b + ":Zone.Identifier"));
    }

    [Fact]
    public async Task Names_ending_in_a_dot_or_space_are_left_alone_and_never_stand_in_for_a_neighbour()
    {
        using var e = new TestEnv();
        e.Write("docs/invoice.pdf", TestEnv.Bytes(5, 900));
        var real = Path.Combine(e.Files, "docs", "invoice.pdf");      // \\?\ takes the spelling literally, so no forward slashes
        e.Write("docs/copy.pdf", TestEnv.Bytes(5, 900));
        var odd = @"\\?\" + real + ".";
        File.WriteAllBytes(odd, TestEnv.Bytes(6, 900));
        Directory.CreateDirectory(@"\\?\" + Path.Combine(e.Files, "docs", "more."));
        e.Write("docs/more/inside.pdf", TestEnv.Bytes(7, 100));
        try
        {
            var (summary, groups) = await e.Scan();
            var seen = groups.SelectMany(g => g.Members).Select(m => m.File.Path).ToList();
            Assert.DoesNotContain(seen, p => p.EndsWith('.') || p.EndsWith(' '));
            Assert.Equal(3, summary.FilesIndexed);
            var plan = e.Quarantine.Plan("t", new[] { (real + ".", GroupKind.Exact) });
            var result = e.Quarantine.Execute(plan);
            Assert.Equal(0, result.Succeeded);
            Assert.True(File.Exists(real));
        }
        finally { File.Delete(odd); Directory.Delete(@"\\?\" + Path.Combine(e.Files, "docs", "more.")); }
    }

    // Saved results, cached hashes and a second search can all describe what a kept file held earlier. Moving an "identical" copy asks the file itself.
    [Fact]
    public async Task An_exact_copy_is_not_moved_when_the_kept_file_no_longer_holds_the_same_bytes()
    {
        using var e = new TestEnv();
        var when = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var mine = e.Write("mine.jpg", TestEnv.Bytes(8, 2000), when);
        var theirs = e.Write("shared.jpg", TestEnv.Bytes(8, 2000), when);
        var (_, groups) = await e.Scan();
        var group = new RemovalGroup("g", Assert.Single(groups).Members
            .Select(m => RemovalMember.From(m.File, m.File.Path == mine, GroupKind.Exact, "test")).ToList());
        var plan = RemovalPlan.Build(e.Quarantine, "t", new[] { group });
        File.WriteAllBytes(theirs, TestEnv.Bytes(9, 2000)); File.SetLastWriteTimeUtc(theirs, when);     // same size, same time, other content
        var result = e.Quarantine.Execute(plan);
        Assert.Equal(0, result.Succeeded);
        Assert.True(File.Exists(mine));
    }

    private sealed class ListLog : ILog
    {
        public List<string> Lines { get; } = new();
        public void Info(string message) => Lines.Add(message);
        public void Warn(string message) => Lines.Add(message);
        public void Error(string message, Exception? ex = null) => Lines.Add(message);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string path, System.Text.StringBuilder shortPath, uint size);

    private static string? ShortName(string path)
    {
        var b = new System.Text.StringBuilder(512);
        return GetShortPathName(path, b, (uint)b.Capacity) > 0 && b.ToString().Contains('~') ? b.ToString() : null;
    }
}

/// <summary>Regressions found by the review of the hardening: too-loose "this computer", and history that no longer restores.</summary>
public sealed class ReviewFolderHistoryTests
{
    [Theory]
    [InlineData(@"\\127.attacker.example\C$\x")] [InlineData(@"\\fd00--5.ipv6-literal.net\C$\x")] [InlineData("<machine>.attacker.example")]
    public void A_look_alike_host_name_is_not_this_computer(string path) =>
        Assert.True(ProtectedPaths.IsOtherComputer(path.StartsWith('<') ? @"\\" + Environment.MachineName + @".attacker.example\C$\x" : path), path);

    // Expanding A~1 asks the disk; on another computer that is a connection. ::1 written as a host name reaches this computer's share but is not one of its exact names.
    [SkippableFact]
    public void A_short_name_on_another_computer_is_taken_as_written()
    {
        var spelled = @"\\--1.ipv6-literal.net\C$\PROGRA~1\x";
        Skip.IfNot(Path.GetFullPath(spelled).Contains("Program Files"), "no administrative share or no short names");
        Assert.Equal(spelled, ProtectedPaths.Full(spelled));
    }

    [Fact]
    public void This_computer_s_own_drive_shares_are_still_recognised()
    {
        foreach (var host in new[] { "localhost", "127.0.0.1", Environment.MachineName })
            Assert.False(ProtectedPaths.IsOtherComputer(@"\\" + host + @"\C$\x"), host);
    }

    private static (TestEnv E, string Moved, long Op) MoveOne(int seed = 4, TestEnv? env = null)
    {
        var e = env ?? new TestEnv();
        var b = e.Write($"photos{seed}/b.jpg", TestEnv.Bytes(seed, 600)); e.Write($"photos{seed}/a.jpg", TestEnv.Bytes(seed, 600));
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (b, GroupKind.Exact) }));
        Assert.Equal(1, res.Succeeded);
        return (e, b, res.OpId);
    }

    [Fact]
    public void A_folder_the_user_chose_before_is_trusted_without_its_record()
    {
        var (e, b, op) = MoveOne();
        using (e)
        {
            File.Delete(Path.Combine(e.Review, "_manifests", $"op-{op}.json"));
            var now = new QuarantineService(e.Store, Path.Combine(e.Files, "new-review"), formerRoots: new[] { e.Review });
            Assert.Equal(1, now.Restore(op).Succeeded);
            Assert.True(File.Exists(b));
        }
    }

    [Fact]
    public void Rebuilt_history_still_restores_after_the_review_folder_is_changed()
    {
        var (e, _, first) = MoveOne();
        using (e)
        {
            var (_, second, op) = MoveOne(5, e);
            File.Delete(Path.Combine(e.Review, "_manifests", $"op-{first}.json"));
            var fresh = new Store(new Database(Path.Combine(e.Root, "data2", "t.db")));
            Assert.Equal(1, new QuarantineService(fresh, e.Review).ReimportManifests());
            var later = new QuarantineService(fresh, Path.Combine(e.Files, "new-review"));
            var rebuilt = Assert.Single(later.ListOps());
            Assert.NotEqual(op, rebuilt.Id);
            Assert.Equal(1, later.Restore(rebuilt.Id).Succeeded);
            Assert.True(File.Exists(second));
        }
    }

    [Fact]
    public void A_new_move_never_overwrites_an_earlier_record()
    {
        var (e, _, op) = MoveOne();
        using (e)
        {
            var record = Path.Combine(e.Review, "_manifests", $"op-{op}.json");
            var before = File.ReadAllText(record);
            var fresh = new Store(new Database(Path.Combine(e.Root, "data2", "t.db")));
            var other = new QuarantineService(fresh, e.Review);
            var c = e.Write("later/b.jpg", TestEnv.Bytes(6, 600)); e.Write("later/a.jpg", TestEnv.Bytes(6, 600));
            Assert.Equal(1, other.Execute(other.Plan("t", new[] { (c, GroupKind.Exact) })).Succeeded);
            Assert.Equal(before, File.ReadAllText(record));
        }
    }
}
