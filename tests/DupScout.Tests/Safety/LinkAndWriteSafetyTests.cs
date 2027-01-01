using System.Diagnostics;
using System.Text.RegularExpressions;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Safety;

/// <summary>Folder links (junctions) must not smuggle a protected file past the location checks, the review folder must be a usable place, and a scan or a removal writes nothing inside the scanned folders.</summary>
public class LinkAndWriteSafetyTests
{
    static void Junction(string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!; p.WaitForExit(); Assert.True(p.ExitCode == 0 && Directory.Exists(link), "could not create the junction used by the test");
    }
    static void DropJunction(string link) { if (Directory.Exists(link)) Directory.Delete(link, false); }     // test cleanup: removes only the link, never its target

    [Fact]
    public void A_file_reached_through_a_junction_into_a_protected_place_is_refused_by_both_planners()
    {
        using var e = new TestEnv();
        var real = Path.Combine(e.Root, "repo", ".git"); Directory.CreateDirectory(real); File.WriteAllBytes(Path.Combine(real, "obj.bin"), TestEnv.Bytes(1, 4000));
        var scan = Path.Combine(e.Files, "photos"); Directory.CreateDirectory(scan);
        var link = Path.Combine(scan, "innocent"); Junction(link, real);
        try
        {
            var viaLink = Path.Combine(link, "obj.bin");
            Assert.EndsWith(Path.Combine("repo", ".git"), Path.GetDirectoryName(QuarantineService.ResolveLinks(viaLink)));
            var r = e.Quarantine.Refusal(viaLink);
            Assert.NotNull(r); Assert.Equal(RefusalKind.Protected, r!.Kind); Assert.Contains("folder link", r.Reason);

            var plan = e.Quarantine.Plan("t", new[] { (viaLink, GroupKind.Exact) });
            Assert.Empty(plan.Moves); Assert.Contains("folder link", Assert.Single(plan.Refused));

            var other = e.Write("keep/obj.bin", TestEnv.Bytes(1, 4000));
            var rp = RemovalPlan.Build(e.Quarantine, "t", new[] { new RemovalGroup("g", new[] {
                new RemovalMember(viaLink, 4000, File.GetLastWriteTimeUtc(viaLink), null, true, GroupKind.Exact), new RemovalMember(other, 4000, File.GetLastWriteTimeUtc(other), null, false, GroupKind.Exact) }) });
            Assert.Empty(rp.Items); Assert.Contains(rp.Refused, x => x.Kind == RefusalKind.Protected);

            // even a hand-made move (as an older journal or a buggy caller could produce) is stopped at the moment of the move
            var forced = new QuarantinePlan("t", e.Review, new[] { new PlannedMove(viaLink, Path.Combine(e.Review, "x", "obj.bin"), 4000, "ExactDuplicates", true, null) }, Array.Empty<string>());
            var res = e.Quarantine.Execute(forced);
            Assert.Equal(1, res.Failed); Assert.True(File.Exists(Path.Combine(real, "obj.bin"))); Assert.False(File.Exists(Path.Combine(e.Review, "x", "obj.bin")));
        }
        finally { DropJunction(link); }
    }

    [Fact]
    public void An_ordinary_file_and_a_harmless_junction_are_still_accepted()
    {
        using var e = new TestEnv();
        var real = Path.Combine(e.Root, "other", "pics"); Directory.CreateDirectory(real);
        var link = Path.Combine(e.Files, "alias"); Junction(link, real);
        try
        {
            File.WriteAllBytes(Path.Combine(real, "a.jpg"), TestEnv.Bytes(2, 3000));
            Assert.Null(e.Quarantine.Refusal(Path.Combine(link, "a.jpg")));
            var plain = e.Write("plain/b.jpg", TestEnv.Bytes(3, 3000)); Assert.Null(e.Quarantine.Refusal(plain));
            Assert.Equal(Path.GetFullPath(plain), QuarantineService.ResolveLinks(Path.GetFullPath(plain)));
        }
        finally { DropJunction(link); }
    }

    [Fact]
    public void A_review_folder_inside_a_windows_location_is_unusable_blocks_the_plan_and_writes_nothing()
    {
        using var e = new TestEnv();
        var win = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "DupScoutReviewTest-" + Guid.NewGuid().ToString("N")[..6]);
        var q = new QuarantineService(e.Store, win);
        Assert.NotNull(q.RootProblem); Assert.Contains("Windows or system", q.RootProblem);
        var a = e.Write("a/x.bin", TestEnv.Bytes(4, 3000)); var b = e.Write("b/x.bin", TestEnv.Bytes(4, 3000));
        var rp = RemovalPlan.Build(q, "t", new[] { new RemovalGroup("g", new[] { new RemovalMember(a, 3000, File.GetLastWriteTimeUtc(a), null, true, GroupKind.Exact), new RemovalMember(b, 3000, File.GetLastWriteTimeUtc(b), null, false, GroupKind.Exact) }) });
        Assert.False(rp.CanExecute); Assert.Contains("Windows or system", rp.Blocker);
        Assert.Throws<InvalidOperationException>(() => q.Execute(q.Plan("t", new[] { (a, GroupKind.Exact) })));
        Assert.True(File.Exists(a)); Assert.False(Directory.Exists(win));
        Assert.Null(e.Quarantine.RootProblem);                                          // the normal review folder is fine
    }

    static string Snapshot(string dir) => string.Join("\n", Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal)
        .Select(x => x + "|" + (Directory.Exists(x) ? "d" : new FileInfo(x).Length + "|" + File.GetLastWriteTimeUtc(x).Ticks)));

    [Fact]
    public async Task A_scan_and_a_planned_removal_create_nothing_inside_the_scanned_folder_and_a_move_only_takes_the_chosen_file_out()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(5, 20_000);
        var a = e.Write("a/dup.bin", data); var b = e.Write("b/dup.bin", data); e.Write("c/other.bin", TestEnv.Bytes(6, 20_000));
        var before = Snapshot(e.Files);
        var (_, groups) = await e.Scan();
        Assert.Equal(before, Snapshot(e.Files));                                         // the scan wrote nothing there (index, logs and cache live in the data folder)
        var group = Assert.Single(groups);
        var plan = e.Quarantine.Plan("t", new[] { (b, GroupKind.Exact) });
        Assert.Equal(before, Snapshot(e.Files));                                         // planning touches nothing
        var res = e.Quarantine.Execute(plan);
        Assert.Equal(1, res.Succeeded);
        var after = Snapshot(e.Files);
        Assert.Equal(before.Split('\n').Where(l => !l.StartsWith(Path.GetFullPath(b) + "|") && !l.StartsWith(b + "|")), after.Split('\n'));      // exactly the moved file is gone: no manifest, temp file or folder was added
        Assert.True(File.Exists(a)); Assert.StartsWith(e.Review, Assert.Single(plan.Moves).QuarantinePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Quarantine_and_other_file_writers_are_limited_to_the_audited_places()
    {
        // File.Move / File.Copy / File.Replace appear only where the data folder, the review folder or the models folder is written
        var root = new DirectoryInfo(AppContext.BaseDirectory); while (root != null && !File.Exists(Path.Combine(root.FullName, "DupScout.sln"))) root = root.Parent;
        var pattern = new Regex(@"\b(File\.(Move|Copy|Replace)|Directory\.Move|new FileInfo\([^)]*\)\.(MoveTo|CopyTo|Replace)|\.MoveTo\()");
        var allowed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["QuarantineService.cs"] = 8,      // 5.1.1: rename into / out of the review folder (same drive), move back after a failed check, temp-name -> final name after a verified cross-drive copy (into the review folder, and back to the original place), manifest replace
                                               // 5.1.3: start-up recovery completes a verified copy whose rename a power cut lost (review copy, restore copy), never over an existing file (2)
            ["ModelStore.cs"] = 4,             // File.Copy: import into the staging folder (1); Directory.Move: swap of a verified model folder (3)
            ["ModelDownloader.cs"] = 1,        // .part -> final name inside the staging folder
            ["AppSettings.cs"] = 1,            // settings.json.tmp -> settings.json
            ["Database.cs"] = 3,               // a damaged database (and its -wal / -shm) is moved aside, never deleted (2); a safety copy is finished by one rename (1)
            ["SettingsPage.xaml.cs"] = 1,      // user-chosen .onnx copied into the models folder (copy only)
        };
        var found = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(Path.Combine(root!.FullName, "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (f.Contains(@"\obj\") || f.Contains(@"\bin\")) continue;
            int n = File.ReadAllLines(f).Count(l => pattern.IsMatch(l) && !l.TrimStart().StartsWith("//") && !l.TrimStart().StartsWith("///"));
            if (n > 0) found[Path.GetFileName(f)] = n;
        }
        Assert.Equal(allowed.OrderBy(x => x.Key).Select(x => $"{x.Key}:{x.Value}"), found.OrderBy(x => x.Key).Select(x => $"{x.Key}:{x.Value}"));
    }
}
