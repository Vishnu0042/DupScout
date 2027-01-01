using System.Diagnostics;
using DupScout.Core.Models;
using DupScout.Core.Storage;
using Xunit.Abstractions;

namespace DupScout.Tests.Ui;

/// <summary>
/// Scale checks for the results list data path: 20,000 groups written to and read back from a real SQLite store, then filtered and sorted in memory.
/// With DUPSCOUT_BUILD_PERF_DB=&lt;folder&gt; the same synthetic database is written to that folder (as dupscout.db) so the app can be started on it
/// (DUPSCOUT_DATA=&lt;folder&gt; DUPSCOUT_QA_PERF=&lt;log&gt; DupScout.exe --page exact) to measure scrolling.
/// </summary>
public sealed class ResultsScaleTests : IDisposable
{
    readonly ITestOutputHelper _out;
    readonly string _dir;
    public ResultsScaleTests(ITestOutputHelper o) { _out = o; _dir = Environment.GetEnvironmentVariable("DUPSCOUT_BUILD_PERF_DB") ?? Path.Combine(Path.GetTempPath(), "dupscout-scale-" + Guid.NewGuid().ToString("N")[..8]); }
    public void Dispose() { if (Environment.GetEnvironmentVariable("DUPSCOUT_BUILD_PERF_DB") == null) { SqliteClear(); try { Directory.Delete(_dir, true); } catch { } } }
    static void SqliteClear() => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

    [Fact]
    public void Twenty_thousand_groups_round_trip_and_filter_quickly()
    {
        const int Groups = 20_000;
        var pool = Directory.Exists(@"C:\dev\dupscout-v4\ui-b-sample\micro")
            ? Directory.GetFiles(@"C:\dev\dupscout-v4\ui-b-sample\micro", "*.jpg") : Array.Empty<string>();
        var rnd = new Random(42);
        var db = new Database(Path.Combine(_dir, "dupscout.db"));
        using var store = new Store(db);
        var scan = store.BeginScan(new ScanOptions { Roots = { "C:\\synthetic" } });

        var files = new List<FileRecord>(); var groups = new List<DuplicateGroup>();
        var sw = Stopwatch.StartNew();
        for (int g = 0; g < Groups; g++)
        {
            int n = rnd.Next(2, 6);
            var allOneList = Environment.GetEnvironmentVariable("DUPSCOUT_PERF_ALL_EXACT") != null;   // one 20,000-group list for the scroll probe
            var kind = allOneList ? GroupKind.Exact : (g % 10) switch { < 4 => GroupKind.Exact, < 8 => GroupKind.SimilarImage, 8 => GroupKind.SimilarDocument, _ => GroupKind.SimilarImage };
            bool review = !allOneList && g % 10 == 9;
            var cat = kind == GroupKind.SimilarDocument ? FileCategory.Document : FileCategory.Image;
            var grp = new DuplicateGroup { Kind = kind, Category = cat, NeedsReview = review, Summary = kind == GroupKind.SimilarImage ? (g % 3 == 0 ? "Resized / re-compressed" : g % 3 == 1 ? "Cropped" : "Rotated") : "" };
            long size = rnd.Next(50_000, 20_000_000);
            for (int m = 0; m < n; m++)
            {
                var real = pool.Length > 0 ? pool[(g + m) % pool.Length] : null;
                var f = new FileRecord
                {
                    Path = real != null && m == 0 ? real : $"C:\\synthetic\\group{g:D5}\\copy{m}{(cat == FileCategory.Image ? ".jpg" : ".docx")}", Size = size / (m + 1),
                    Extension = cat == FileCategory.Image ? ".jpg" : ".docx", Category = cat, ModifiedUtc = DateTime.UtcNow.AddDays(-rnd.Next(1000)), CreatedUtc = DateTime.UtcNow.AddDays(-rnd.Next(1000)),
                    Meta = cat == FileCategory.Image ? new FileMeta(rnd.Next(800, 4000), rnd.Next(600, 3000), null, "JPEG") : null
                };
                if (real != null && m == 0) f.Path = real;       // real file so thumbnails load during the scroll test
                files.Add(f);
                grp.Members.Add(new GroupMember { File = f, IsSuggestedKeeper = m == 0, Relation = m == 0 ? "" : grp.Summary, Score = kind == GroupKind.SimilarImage ? 0.8 + rnd.NextDouble() * 0.2 : null });
            }
            grp.ReclaimableBytes = grp.Members.Skip(1).Sum(x => x.File.Size);
            groups.Add(grp);
        }
        // the same real file can be the keeper of many groups: index each distinct path once
        var distinct = files.GroupBy(f => f.Path).Select(x => x.First()).ToList();
        for (int i = 0; i < distinct.Count; i += 5000) store.UpsertFiles(distinct.Skip(i).Take(5000).ToList(), scan);
        var ids = store.SnapshotFiles(scan).ToDictionary(x => x.path, x => x.id);
        foreach (var f in files) f.Id = ids[f.Path];
        store.SaveGroups(scan, groups);
        store.FinishScan(scan, "Completed", new ScanSummary(scan, distinct.Count, 1_000_000_000, 8000, 12000, groups.Sum(x => x.ReclaimableBytes), 0, TimeSpan.FromSeconds(1), false));
        _out.WriteLine($"built {Groups:N0} groups / {files.Count:N0} members in {sw.ElapsedMilliseconds} ms");

        // read everything back the way ResultsCatalog does
        sw.Restart();
        var all = new List<GroupSummary>(); var q = new GroupQuery { ScanId = scan, Take = 5000 };
        while (true) { var page = store.QueryGroups(q); all.AddRange(page); if (page.Count < q.Take) break; q.Skip += page.Count; }
        var loadMs = sw.ElapsedMilliseconds;
        Assert.Equal(Groups, all.Count);
        _out.WriteLine($"loaded {all.Count:N0} summaries in {loadMs} ms");
        Assert.True(loadMs < 3000, $"{loadMs} ms");

        sw.Restart();
        var stats = DupScout.App.Results.Logic.ResultCategories.Summarise(all);
        var list = DupScout.App.Results.Logic.GroupFiltering.Apply(all, DupScout.App.Results.Logic.ResultCategory.Modified,
            new DupScout.App.Results.Logic.GroupFilterState { Sort = DupScout.App.Results.Logic.GroupSortKey.FileCount, Relation = DupScout.App.Results.Logic.RelationClass.Cropped });
        _out.WriteLine($"summarise + filter + sort in {sw.ElapsedMilliseconds} ms -> {list.Count:N0} groups; per category: " + string.Join(", ", stats.Select(s => $"{s.Category} {s.Groups}")));
        Assert.True(sw.ElapsedMilliseconds < 500);
        Assert.Equal(Groups, stats.Sum(s => s.Groups));

        sw.Restart();
        var path = store.QueryGroups(new GroupQuery { ScanId = scan, Search = "group12345", Take = 50 });
        _out.WriteLine($"database path search over {Groups:N0} groups: {sw.ElapsedMilliseconds} ms, {path.Count} hit(s)");
        var one = store.LoadGroup(all[0].Id);
        Assert.NotNull(one); Assert.True(one!.Members.Count >= 2);
    }
}
