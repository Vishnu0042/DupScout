using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DupScout.Core;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.Accuracy;

/// <summary>
/// rescan --folder dir [--work scratch-dir --mutate N] [--db dir]
/// Measures the pair-verdict cache on a generated (never personal) image folder. Scans: cold (empty database), warm (nothing changed), cold again
/// (verdict table emptied, same database: same file ids and cached features), all of which must give identical groups. With --work the folder is
/// copied and N files are replaced by copies of other files plus one new file is added; that is scanned warm, then warm again (metadata settled),
/// then cold again, and the groups are compared. The source folder is only read; every change is made in the --work copy. Prints counts and times only.
/// Note: exact-group keeper wording depends on whether metadata of *changed* files was saved by an earlier scan, which is why the first scan after a change
/// is compared on the similar-image groups only (the pair cache cannot influence exact groups) and the settled scans on everything.
/// </summary>
public static class RescanCommand
{
    private static string Canon(Store store, long scanId, string root, bool similarOnly)
    {
        var lines = new List<string>();
        foreach (var gs in store.QueryGroups(new GroupQuery { ScanId = scanId, Take = 1_000_000 }))
        {
            if (similarOnly && gs.Kind != GroupKind.SimilarImage) continue;
            var g = store.LoadGroup(gs.Id)!;
            lines.Add($"{g.Kind}|{g.Category}|{g.Summary}|{g.NeedsReview}|{g.ReclaimableBytes}|" + string.Join(";", g.Members.OrderBy(m => m.File.Path, StringComparer.OrdinalIgnoreCase)
                .Select(m => $"{Path.GetRelativePath(root, m.File.Path)}|{m.Score?.ToString("R")}|{m.Relation}|{m.Method}|{m.IsSuggestedKeeper}|{m.KeeperReason}")));
        }
        lines.Sort(StringComparer.Ordinal);
        return string.Join("\n", lines);
    }

    private static string Short(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..12];

    private sealed record Run1(double Seconds, string Canon, string CanonSimilar);

    private static Run1 One(string db, string folder, string label)
    {
        Directory.CreateDirectory(db);
        using var svc = new AppServices(db);
        var o = new ScanOptions { Roots = { folder }, AnalyzeVideos = false, AnalyzeAudio = false, AnalyzeDocuments = false, AnalyzeArchives = false };
        var sw = Stopwatch.StartNew();
        var sum = svc.Engine.RunAsync(o).GetAwaiter().GetResult();
        double secs = sw.Elapsed.TotalSeconds;
        var canon = Canon(svc.Store, sum.ScanId, folder, false);
        int groups = svc.Store.QueryGroups(new GroupQuery { ScanId = sum.ScanId, Take = 1_000_000 }).Count;
        Console.WriteLine($"{label,-36} {sum.FilesIndexed,6} files  {secs,7:0.0}s  groups {groups,4}  result {Short(canon)}");
        Console.WriteLine("    " + ImageAnalyzer.LastMatchStats);
        File.WriteAllText(Path.Combine(db, "groups-" + Regex.Replace(label, "[^a-z0-9]+", "-") + ".txt"), canon);   // so two runs can be diffed
        return new Run1(secs, canon, Canon(svc.Store, sum.ScanId, folder, true));
    }

    private static void ClearVerdicts(string db)
    {
        var d = new Database(Path.Combine(db, "dupscout.db"));
        using var c = d.Open();
        Database.Exec(c, "DELETE FROM pair_verdicts");
    }

    private static string Speed(Run1 slow, Run1 fast) => $"{slow.Seconds / Math.Max(0.01, fast.Seconds):0.0}x";

    public static int Run(string[] a)
    {
        string? folder = Cli.Opt(a, "--folder");
        if (folder == null || !Directory.Exists(folder)) { Console.Error.WriteLine("need --folder <existing dir>"); return 3; }
        string? work = Cli.Opt(a, "--work"); int mutate = int.TryParse(Cli.Opt(a, "--mutate"), out var m) ? m : 5;
        string db = Cli.Opt(a, "--db") ?? Path.Combine(Path.GetTempPath(), "dupscout-rescan-" + Guid.NewGuid().ToString("N")[..8]);
        string target = folder;
        if (work != null)
        {
            if (Directory.Exists(work) && Directory.EnumerateFileSystemEntries(work).Any()) { Console.Error.WriteLine("--work must be an empty or new directory"); return 3; }
            Directory.CreateDirectory(work);
            foreach (var f in Directory.GetFiles(folder, "*.jpg")) File.Copy(f, Path.Combine(work, Path.GetFileName(f)));
            target = work;
        }
        Console.WriteLine($"folder {folder}{(work != null ? " (copied to " + work + ")" : "")}, database {db}");
        bool ok = true;
        var cold = One(db, target, "cold (empty database)");
        var warm = One(db, target, "warm (nothing changed)");
        ClearVerdicts(db);   // same database, same file ids (the direction in which a pair is compared depends on them), features still cached
        var coldB = One(db, target, "cold verdicts (features cached)");
        bool same1 = cold.Canon == warm.Canon && warm.Canon == coldB.Canon; ok &= same1;
        Console.WriteLine($"identical groups cold / warm / cold again: {same1}   speed-up warm vs cold-features-cached {Speed(coldB, warm)}, vs empty database {Speed(cold, warm)}");

        if (work != null)
        {
            var files = Directory.GetFiles(work, "*.jpg").OrderBy(x => x, StringComparer.Ordinal).ToList();
            var rnd = new Random(12345);
            for (int i = 0; i < mutate && files.Count > 2 * mutate; i++)      // replace picture i with the bytes of another picture (a changed file: new size/time)
            {
                var victim = files[rnd.Next(files.Count)]; var donor = files[rnd.Next(files.Count)];
                if (victim == donor) { i--; continue; }
                File.Copy(donor, victim, true); File.SetLastWriteTimeUtc(victim, DateTime.UtcNow.AddMinutes(1 + i));
            }
            File.Copy(files[0], Path.Combine(work, "added-copy.jpg"), true);   // plus one new file
            var warm2 = One(db, work, $"warm after {mutate} changes + 1 new");
            var warm3 = One(db, work, "warm again (nothing changed)");
            ClearVerdicts(db);
            var cold3 = One(db, work, "cold verdicts after the changes");
            bool same2 = warm2.CanonSimilar == cold3.CanonSimilar, same3 = warm3.Canon == cold3.Canon; ok &= same2 & same3;
            Console.WriteLine($"identical similar-image groups, first warm scan after the changes vs cold: {same2}; identical groups (all kinds), settled warm vs cold: {same3}");
            Console.WriteLine($"speed-up after the changes: {Speed(cold3, warm2)} (cold with features cached {cold3.Seconds:0.0}s, warm {warm2.Seconds:0.0}s)");
        }
        return ok ? 0 : 1;
    }
}
