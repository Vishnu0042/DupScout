using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;
using Microsoft.Data.Sqlite;

namespace DupScout.Tests.Images;

/// <summary>
/// Pair-verdict cache: a rescan must give exactly the groups, confidence and wording of a cold scan, re-verify only pairs that involve a
/// new or changed file, never trust a verdict from another engine version, stay bounded, and never keep a half-made verdict.
/// </summary>
public class PairVerdictCacheTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed class CaptureLog : ILog
    {
        public readonly List<string> Lines = new();
        public void Info(string m) { lock (Lines) Lines.Add(m); }
        public void Warn(string m) { lock (Lines) Lines.Add("WARN " + m); }
        public void Error(string m, Exception? ex = null) { lock (Lines) Lines.Add("ERROR " + m); }
        public (int Reused, int Total, int Saved) Last()
        {
            lock (Lines)
            {
                var m = Lines.Select(l => Regex.Match(l, @"verdict cache: (\d+) of (\d+) pairs reused, (\d+) new verdicts saved")).Last(x => x.Success);
                return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
            }
        }
    }

    /// <summary>Originals plus the usual edited copies (resized, re-compressed, rotated, mirrored, cropped) and some unrelated pictures.</summary>
    private static void Library(TestEnv e, int originals, int firstSeed = 500)
    {
        for (int i = 0; i < originals; i++)
        {
            var img = ImageFactory.Render(firstSeed + i, 480, 360);
            ImageFactory.Save(img, Path.Combine(e.Files, $"o{i}.jpg"), 92);
            ImageFactory.Save(ImageFactory.Resize(img, 240, 180), Path.Combine(e.Files, $"o{i}_small.jpg"), 80);
            ImageFactory.Save(img, Path.Combine(e.Files, $"o{i}_q40.jpg"), 40);
            ImageFactory.Save(ImageFactory.Rotate(img, 90), Path.Combine(e.Files, $"o{i}_rot.jpg"), 90);
            ImageFactory.Save(ImageFactory.MirrorH(img), Path.Combine(e.Files, $"o{i}_mir.jpg"), 90);
            ImageFactory.Save(ImageFactory.Crop(img, 0.1, 0.1, 0.75, 0.75), Path.Combine(e.Files, $"o{i}_crop.jpg"), 90);
        }
        for (int i = 0; i < 4; i++) ImageFactory.Save(ImageFactory.Render(9000 + i, 400, 300), Path.Combine(e.Files, $"u{i}.jpg"), 90);
    }

    private static ScanEngine Engine(TestEnv e, CaptureLog log, ImageAnalyzer? a = null) =>
        new(e.Store, log, new ToolLocator(), new IContentAnalyzer[] { a ?? new ImageAnalyzer() });

    private static async Task<List<DuplicateGroup>> Scan(TestEnv e, ScanEngine engine, CancellationToken ct = default, IProgress<ScanProgress>? progress = null, Action<ScanOptions>? tweak = null)
    {
        var s = await engine.RunAsync(e.Options(tweak), progress, null, ct);
        var groups = new List<DuplicateGroup>();
        if (s.Cancelled) return groups;
        foreach (var gs in e.Store.QueryGroups(new GroupQuery { ScanId = s.ScanId, Take = 100000 })) groups.Add(e.Store.LoadGroup(gs.Id)!);
        return groups;
    }

    /// <summary>Everything a user can see about the groups (kind, category, wording, confidence, relation, evidence text, keeper), independent of database ids and of the folder.</summary>
    private static string Canon(IEnumerable<DuplicateGroup> groups, string root) =>
        string.Join("\n", groups.Select(g => $"{g.Kind}|{g.Category}|{g.Summary}|{g.NeedsReview}|{g.ReclaimableBytes}|" +
            string.Join(";", g.Members.OrderBy(m => m.File.Path, StringComparer.OrdinalIgnoreCase).Select(m =>
                $"{Path.GetRelativePath(root, m.File.Path)}|{m.Score?.ToString("R")}|{m.Relation}|{m.Method}|{m.IsSuggestedKeeper}|{m.KeeperReason}")))
            .OrderBy(x => x, StringComparer.Ordinal));

    // ---------- identical results, reuse ----------

    [Fact]
    public async Task Warm_rescan_reuses_every_verdict_and_gives_exactly_the_groups_of_the_cold_scan()
    {
        using var e = new TestEnv();
        Library(e, 5);
        var log = new CaptureLog();
        var engine = Engine(e, log);

        var cold = await Scan(e, engine);
        var (r0, n0, s0) = log.Last();
        Assert.True(n0 >= 20, $"fixture produced only {n0} candidate pairs");
        Assert.Equal(0, r0); Assert.Equal(n0, s0);
        Assert.Equal(n0, e.Store.CountPairVerdicts("image"));
        Assert.Contains(cold, g => g.Kind == GroupKind.SimilarImage && g.Members.Count >= 6);    // the fixture really found modified copies

        var warm = await Scan(e, engine);
        var (r1, n1, s1) = log.Last();
        Assert.Equal(n0, n1); Assert.Equal(n0, r1); Assert.Equal(0, s1);                    // every pair came from the cache, nothing re-verified
        Assert.Equal(n0, e.Store.CountPairVerdicts("image"));
        Assert.Equal(Canon(cold, e.Files), Canon(warm, e.Files));
        Assert.Equal(cold.SelectMany(g => g.Members).Count(), warm.SelectMany(g => g.Members).Count());
    }

    /// <summary>A true cold scan of the same index: the verdict table is emptied, nothing else (file ids stay, so pair directions stay too).</summary>
    private static async Task<List<DuplicateGroup>> ColdAgain(TestEnv e, ScanEngine engine, CaptureLog log, Action<ScanOptions>? tweak = null)
    {
        using (var c = e.Store.Database.Open()) Database.Exec(c, "DELETE FROM pair_verdicts");
        var groups = await Scan(e, engine, tweak: tweak);
        Assert.Equal(0, log.Last().Reused);
        return groups;
    }

    [Fact]
    public async Task A_cold_scan_with_the_cache_emptied_equals_the_warm_scan_of_the_same_files()
    {
        using var e = new TestEnv(); Library(e, 3);
        var log = new CaptureLog(); var engine = Engine(e, log);
        await Scan(e, engine);
        var warm = await Scan(e, engine);
        Assert.Equal(log.Last().Total, log.Last().Reused);
        var cold = await ColdAgain(e, engine, log);
        Assert.Equal(Canon(cold, e.Files), Canon(warm, e.Files));
    }

    [Fact]
    public async Task A_modified_file_invalidates_exactly_its_pairs_and_the_result_equals_a_cold_scan()
    {
        using var e = new TestEnv(); Library(e, 4);
        var log = new CaptureLog(); var engine = Engine(e, log);
        await Scan(e, engine);
        var (_, total, _) = log.Last();

        string victim = Path.Combine(e.Files, "o1_small.jpg");
        long victimId; long involving;
        using (var c = e.Store.OpenRead())
        {
            victimId = Convert.ToInt64(Database.Scalar(c, $"SELECT id FROM files WHERE path='{victim.Replace("'", "''")}'"));
            involving = Convert.ToInt64(Database.Scalar(c, $"SELECT count(*) FROM pair_verdicts WHERE a={victimId} OR b={victimId}"));
        }
        Assert.True(involving >= 2, $"only {involving} cached pairs involve the file");
        // replace it with a different picture (new size, new mtime)
        ImageFactory.Save(ImageFactory.Render(777, 300, 200), victim, 85);
        File.SetLastWriteTimeUtc(victim, DateTime.UtcNow.AddMinutes(5));

        var warm = await Scan(e, engine);
        var (reused, n, saved) = log.Last();
        Assert.True(reused > 0, "unchanged pairs were not reused");
        Assert.True(reused <= total - involving, $"{reused} reused but only {total - involving} cached pairs did not involve the changed file");
        Assert.Equal(n, reused + saved);
        Assert.True(saved >= 1);
        using (var c = e.Store.OpenRead())   // the changed file's old verdicts are gone, only current ones remain
        {
            long newSize = new FileInfo(victim).Length;
            Assert.Equal(0L, Convert.ToInt64(Database.Scalar(c, $"SELECT count(*) FROM pair_verdicts WHERE (a={victimId} AND a_size<>{newSize}) OR (b={victimId} AND b_size<>{newSize})")));
        }

        var cold = await ColdAgain(e, engine, log);
        Assert.Equal(Canon(cold, e.Files), Canon(warm, e.Files));
    }

    [Fact]
    public async Task A_new_file_is_verified_against_the_others_and_nothing_else_is_redone()
    {
        using var e = new TestEnv(); Library(e, 3);
        var log = new CaptureLog(); var engine = Engine(e, log);
        await Scan(e, engine);
        var (_, total, _) = log.Last();
        ImageFactory.Save(ImageFactory.Tweak(ImageFactory.Render(500, 480, 360), 1.1, 12), Path.Combine(e.Files, "new_copy_of_o0.jpg"), 88);   // an edited copy of o0 (same seed)
        var warm = await Scan(e, engine);
        var (reused, n, saved) = log.Last();
        // the new picture can push an older nominee out of another picture's capped candidate list, so not every old pair is still a candidate; most are
        Assert.True(reused >= total * 3 / 4, $"only {reused} of the earlier {total} pairs were reused");
        Assert.True(saved >= 1 && saved <= n / 3 && n == reused + saved, $"reused {reused}, saved {saved}, of {n}");
        Assert.Contains(warm, g => g.Members.Any(m => m.File.Name == "new_copy_of_o0.jpg") && g.Members.Any(m => m.File.Name == "o0.jpg"));
    }

    [Fact]
    public async Task An_engine_version_bump_invalidates_every_verdict_and_removes_the_old_rows()
    {
        using var e = new TestEnv(); Library(e, 3);
        var log = new CaptureLog();
        var v1 = Engine(e, log, new ImageAnalyzer());
        var cold = await Scan(e, v1);
        var (_, n0, _) = log.Last();

        var v2 = Engine(e, log, new ImageAnalyzer { VerdictEngine = new ImageAnalyzer().VerdictEngine + 1 });
        var again = await Scan(e, v2);
        var (r, n, s) = log.Last();
        Assert.Equal(0, r); Assert.Equal(n, s); Assert.Equal(n0, n);                       // nothing from the old engine was trusted
        Assert.Equal(n0, e.Store.CountPairVerdicts("image"));                              // and the old rows were removed, not accumulated
        Assert.Equal(Canon(cold, e.Files), Canon(again, e.Files));

        await Scan(e, v2);
        Assert.Equal(log.Last().Total, log.Last().Reused);                                 // the new engine's verdicts are reused normally
    }

    private sealed class BrokenStore(bool loadThrows) : IPairVerdictStore
    {
        public Dictionary<(long A, long B), byte[]> Load(string kind, long engine, IReadOnlyDictionary<(long A, long B), (FileStamp A, FileStamp B)> wanted) => loadThrows ? throw new IOException("disk gone") : new();
        public void Put(string kind, long engine, IReadOnlyList<PairVerdictRow> rows) => throw new IOException("disk gone");
        public void Maintain(string kind, long engine, IReadOnlyCollection<(long A, long B)> used, int maxRows) => throw new IOException("disk gone");
    }

    [Fact]
    public void An_unusable_verdict_store_changes_nothing_but_speed()
    {
        using var e = new TestEnv(); Library(e, 2);
        var a = new ImageAnalyzer();
        var items = new List<FeatureItem>(); long id = 1;
        foreach (var f in Directory.GetFiles(e.Files).OrderBy(x => x)) { var it = ImageFactory.Extract(a, f, id++); it.File.QuickHash = "q"; items.Add(it); }
        string Run(IPairVerdictStore? s) => string.Join("\n", a.Match(items, new MatchContext { Settings = new SimilaritySettings(), Log = NullLog.Instance, Verdicts = s }, CancellationToken.None)
            .OrderBy(p => p.A).ThenBy(p => p.B).Select(p => $"{p.A}-{p.B}|{p.Score:R}|{p.Relation}|{p.Method}"));
        var plain = Run(null);
        Assert.NotEqual("", plain);
        Assert.Equal(plain, Run(new BrokenStore(true)));     // loading throws: every pair is verified
        Assert.Equal(plain, Run(new BrokenStore(false)));    // loading finds nothing, saving and maintenance throw: still the same pairs
    }

    // ---------- enumeration order must not matter ----------

    /// <summary>Copies of the same pictures spread over three folders (exact copies, resized, re-compressed, rotated, mirrored in different folders).</summary>
    private static string[] MultiFolderLibrary(TestEnv e)
    {
        var dirs = new[] { "f0", "f1", "f2" }.Select(n => Directory.CreateDirectory(Path.Combine(e.Files, n)).FullName).ToArray();
        for (int i = 0; i < 4; i++)
        {
            var img = ImageFactory.Render(800 + i, 480, 360);
            ImageFactory.Save(img, Path.Combine(dirs[0], $"o{i}.jpg"), 92);
            File.Copy(Path.Combine(dirs[0], $"o{i}.jpg"), Path.Combine(dirs[1], $"o{i}_exact_copy.jpg"));
            ImageFactory.Save(ImageFactory.Resize(img, 240, 180), Path.Combine(dirs[1], $"o{i}_small.jpg"), 80);
            ImageFactory.Save(img, Path.Combine(dirs[2], $"o{i}_q40.jpg"), 40);
            ImageFactory.Save(ImageFactory.Rotate(img, 90), Path.Combine(dirs[2], $"o{i}_rot.jpg"), 90);
            ImageFactory.Save(ImageFactory.MirrorH(img), Path.Combine(dirs[0], $"o{i}_mir.jpg"), 90);
            ImageFactory.Save(ImageFactory.Crop(img, 0.1, 0.1, 0.75, 0.75), Path.Combine(dirs[1], $"o{i}_crop.jpg"), 90);
        }
        return dirs;
    }

    [Fact]
    public async Task Folder_order_changes_neither_the_groups_nor_how_many_verdicts_are_reused()
    {
        using var e = new TestEnv();
        var dirs = MultiFolderLibrary(e);
        var log = new CaptureLog(); var engine = Engine(e, log);
        var cold = await Scan(e, engine, tweak: o => { o.Roots.Clear(); o.Roots.AddRange(dirs); });
        var (r0, total, s0) = log.Last();
        Assert.Equal(0, r0); Assert.True(total >= 40, $"only {total} candidate pairs");

        foreach (var order in new[] { dirs.Reverse().ToArray(), new[] { dirs[1], dirs[2], dirs[0] }, new[] { dirs[2], dirs[0], dirs[1] } })
        {
            var warm = await Scan(e, engine, tweak: o => { o.Roots.Clear(); o.Roots.AddRange(order); });
            var (reused, n, saved) = log.Last();
            Assert.Equal(total, n); Assert.Equal(total, reused); Assert.Equal(0, saved);   // every pair is found again in the same direction: all reused
            Assert.Equal(Canon(cold, e.Files), Canon(warm, e.Files));
        }
        var coldReversed = await ColdAgain(e, engine, log, o => { o.Roots.Clear(); o.Roots.AddRange(dirs.Reverse()); });   // and a cold scan in another order gives the same result
        Assert.Equal(Canon(cold, e.Files), Canon(coldReversed, e.Files));
    }

    [Fact]
    public void Matching_does_not_depend_on_the_order_the_items_arrive_in()
    {
        using var e = new TestEnv(); var dirs = MultiFolderLibrary(e);
        var a = new ImageAnalyzer();
        var items = new List<FeatureItem>(); long id = 1;
        foreach (var f in dirs.SelectMany(d => Directory.GetFiles(d)).OrderBy(x => x)) items.Add(ImageFactory.Extract(a, f, id++));
        string Run(IReadOnlyList<FeatureItem> it) => string.Join("\n", a.Match(it, new MatchContext { Settings = new SimilaritySettings(), Log = NullLog.Instance }, CancellationToken.None)
            .OrderBy(p => p.A).ThenBy(p => p.B).Select(p => $"{p.A}-{p.B}|{p.Score:R}|{p.Relation}|{p.Method}"));
        var inOrder = Run(items);
        Assert.NotEqual("", inOrder);
        Assert.Equal(inOrder, Run(items.AsEnumerable().Reverse().ToList()));
        var rnd = new Random(11);
        for (int k = 0; k < 3; k++) Assert.Equal(inOrder, Run(items.OrderBy(_ => rnd.Next()).ToList()));
    }

    // ---------- pictures without usable local features ----------

    /// <summary>A picture made of soft blobs (a photo shrunk to 8x6 and stretched back): its hashes are stable, but ORB finds almost no corners.</summary>
    private static System.Windows.Media.Imaging.BitmapSource Smooth(int seed) => ImageFactory.Resize(ImageFactory.Resize(ImageFactory.Render(seed, 400, 300), 8, 6), 400, 300);

    [Fact]
    public async Task A_pair_with_too_few_local_features_is_cached_as_such_and_reused()
    {
        using var e = new TestEnv();
        var smooth = Smooth(21);
        ImageFactory.Save(smooth, Path.Combine(e.Files, "g.png")); ImageFactory.Save(smooth, Path.Combine(e.Files, "g_q70.jpg"), 70); ImageFactory.Save(ImageFactory.Resize(smooth, 200, 150), Path.Combine(e.Files, "g_small.png"));
        ImageFactory.Save(ImageFactory.Crop(smooth, 0.1, 0.1, 0.8, 0.8), Path.Combine(e.Files, "g_crop.png"));        ImageFactory.Save(ImageFactory.Tweak(smooth, 0.5, 30), Path.Combine(e.Files, "g_dim.jpg"), 10);
        var log = new CaptureLog(); var engine = Engine(e, log);
        await Scan(e, engine);
        Assert.True(log.Lines.Any(l => l.Contains("verdict cache")), "no candidate pair: " + string.Join(" | ", log.Lines));
        var (_, total, saved) = log.Last();
        Assert.True(total >= 1, "the smooth pictures were not candidates");
        Assert.Equal(total, saved);
        using (var c = e.Store.OpenRead())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT payload FROM pair_verdicts";
            using var r = cmd.ExecuteReader();
            var all = new List<ImageVerdict>();
            while (r.Read()) all.Add(ImageVerdict.Parse((byte[])r[0])!);
            Assert.True(all.Any(v => v.GeoUnavailable), string.Join(" | ", all.Select(v => $"k{v.Kind} px={v.Pixel?.Describe()} geo={v.Geo?.Describe()}")));   // a stable property of the pictures
        }
        await Scan(e, engine);
        Assert.Equal(total, log.Last().Reused);                                           // so it is reused
    }

    // ---------- cancel / interruption ----------

    [Fact]
    public async Task A_cancelled_verification_keeps_only_complete_verdicts_and_the_next_scan_equals_a_cold_scan()
    {
        using var e = new TestEnv(); Library(e, 12);
        var log = new CaptureLog(); var engine = Engine(e, log);
        using var cts = new CancellationTokenSource();
        var sink = new Sink { OnReport = p => { if (p.PhaseTitle == "Verifying candidate matches" && p.PhaseFraction > 0.05) cts.Cancel(); } };
        var s = await engine.RunAsync(e.Options(), sink, null, cts.Token);
        Assert.True(s.Cancelled);
        Assert.Empty(e.Store.QueryGroups(new GroupQuery { ScanId = s.ScanId }));         // a cancelled scan saves no groups

        long stored = e.Store.CountPairVerdicts("image");
        output.WriteLine($"cancelled run stored {stored} verdicts");
        // every stored row is a complete, parseable verdict about files that are still unchanged
        using (var c = e.Store.OpenRead())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT payload FROM pair_verdicts";
            using var r = cmd.ExecuteReader();
            int n = 0;
            while (r.Read()) { Assert.NotNull(ImageVerdict.Parse((byte[])r[0])); n++; }
            Assert.Equal(stored, n);
        }

        var resumed = await Scan(e, engine);
        var (reused, total, saved) = log.Last();
        output.WriteLine($"resumed: {reused} reused, {saved} verified of {total}");
        Assert.Equal(total, reused + saved);
        Assert.True(reused <= stored);
        var cold = await ColdAgain(e, engine, log);
        Assert.Equal(Canon(cold, e.Files), Canon(resumed, e.Files));
        Assert.Equal(total, e.Store.CountPairVerdicts("image"));
    }

    private sealed class Sink : IProgress<ScanProgress>
    {
        public Action<ScanProgress>? OnReport;
        public void Report(ScanProgress p) => OnReport?.Invoke(p);
    }

    // ---------- payload ----------

    [Fact]
    public void Verdict_payload_round_trips_every_number_exactly()
    {
        var v = new Verification(true, 0.1234567890123456789, 0.9300000000000001, double.Epsilon * 3, 77);
        var g = new GeoResult(true, 61, 44, 0.7123456789012345, -13.37, 1.0000000000000002, true, "perspective", 0.95, 0.9, 120);
        foreach (var x in new[] { new ImageVerdict(3, 1, 5, true, v, false, null), new ImageVerdict(3, 3, 0, true, null, false, g), new ImageVerdict(2, 0, 0, false, v, true, g), new ImageVerdict(1, 3, 0, true, null, false, null) })
        {
            var back = ImageVerdict.Parse(x.Serialize());
            Assert.Equal(x, back);
            Assert.Equal(x.Pixel?.Describe(), back!.Pixel?.Describe());
            Assert.Equal(x.Geo?.Describe(), back.Geo?.Describe());
        }
        Assert.Null(ImageVerdict.Parse(new byte[] { 9, 9, 9 }));                                  // foreign format
        Assert.Null(ImageVerdict.Parse(new ImageVerdict(3, 1, 0, true, v, false, g).Serialize()[..20]));   // truncated
        Assert.Null(ImageVerdict.Parse(new ImageVerdict(3, 1, 0, true, v, false, g).Serialize().Append((byte)1).ToArray()));   // trailing garbage
    }

    // ---------- store: bounded, cascades, engine and identity ----------

    private static (List<FileRecord> Files, TestEnv Env) Files(int n)
    {
        var e = new TestEnv();
        var list = new List<FileRecord>();
        for (int i = 0; i < n; i++)
            list.Add(new FileRecord { Path = Path.Combine(e.Files, $"f{i}.jpg"), Size = 100 + i, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i), CreatedUtc = DateTime.UtcNow });
        e.Store.UpsertFiles(list, 1);
        return (list, e);
    }

    private static PairVerdictRow Row(FileRecord x, FileRecord y, byte tag = 1)
    {
        var (a, b) = x.Id < y.Id ? (x, y) : (y, x);   // A is the lower file id, and so is stamp A
        return new(a.Id, b.Id, new FileStamp(a.Size, a.ModifiedUtc.Ticks, "q" + a.Id), new FileStamp(b.Size, b.ModifiedUtc.Ticks, "q" + b.Id), new[] { tag });
    }

    private static Dictionary<(long A, long B), (FileStamp A, FileStamp B)> Want(params PairVerdictRow[] rows) =>
        rows.ToDictionary(r => (r.A, r.B), r => (r.StampA, r.StampB));

    [Fact]
    public void Store_put_load_is_keyed_by_engine_and_stamps_and_ignores_unknown_files()
    {
        var (f, e) = Files(4); using var _ = e;
        var r01 = Row(f[0], f[1]); var r12 = Row(f[1], f[2]); var r23 = Row(f[2], f[3]);
        e.Store.Put("t", 7, new[] { r01, r12, new PairVerdictRow(f[0].Id, 99999, default, default, new byte[] { 1 }) });
        Assert.Equal(2, e.Store.CountPairVerdicts("t"));                                   // the row for an unknown file was ignored, the batch survived
        var want = Want(r01, r12, r23);
        Assert.Equal(2, e.Store.Load("t", 7, want).Count);
        Assert.Empty(e.Store.Load("t", 8, want));                                          // other engine number: invisible
        Assert.Empty(e.Store.Load("other", 7, want));
        e.Store.Put("t", 7, new[] { Row(f[0], f[1], 2) });                                 // replace, not duplicate
        Assert.Equal(2, e.Store.CountPairVerdicts("t"));
        Assert.Equal(2, e.Store.Load("t", 7, want)[(f[0].Id, f[1].Id)][0]);

        // a stale stamp (size, mtime or quick hash of either file) hides the row
        foreach (var bad in new[] { r01 with { StampA = r01.StampA with { Size = 1 } }, r01 with { StampB = r01.StampB with { MtimeTicks = 1 } }, r01 with { StampA = r01.StampA with { Quick = "other" } }, r01 with { StampB = r01.StampB with { Quick = null } } })
            Assert.DoesNotContain((r01.A, r01.B), e.Store.Load("t", 7, Want(bad, r12)).Keys);
        Assert.Contains((r12.A, r12.B), e.Store.Load("t", 7, Want(r01 with { StampA = r01.StampA with { Size = 1 } }, r12)).Keys);
    }

    private static void Age(TestEnv e, string kind, long days)
    {
        using var c = e.Store.Database.Open();
        Database.Exec(c, $"UPDATE pair_verdicts SET seen = seen - {TimeSpan.FromDays(days).Ticks} WHERE kind='{kind}'");
    }

    private static long Seen(TestEnv e, long a, long b)
    {
        using var c = e.Store.OpenRead();
        return Convert.ToInt64(Database.Scalar(c, $"SELECT seen FROM pair_verdicts WHERE a={a} AND b={b}"));
    }

    [Fact]
    public void Maintain_removes_other_engines_changed_files_and_the_least_recently_used_beyond_the_cap()
    {
        var (f, e) = Files(8); using var _ = e;
        e.Store.Put("t", 1, new[] { Row(f[0], f[1]) });                                    // old engine
        e.Store.Put("t", 2, new[] { Row(f[2], f[3]) });                                    // will go stale below
        foreach (var (x, y) in new[] { (4, 5), (5, 6), (6, 7), (4, 7) }) { Thread.Sleep(15); e.Store.Put("t", 2, new[] { Row(f[x], f[y]) }); }   // oldest first
        long before = e.Store.CountPairVerdicts("t");
        Assert.True(before >= 5);
        // f[2] changes on disk: UpsertFiles records the new mtime
        f[2].ModifiedUtc = f[2].ModifiedUtc.AddHours(1);
        e.Store.UpsertFiles(new[] { f[2] }, 1);

        e.Store.Maintain("t", 2, Array.Empty<(long, long)>(), 1000);
        using (var c = e.Store.OpenRead())
        {
            Assert.Equal(0L, Convert.ToInt64(Database.Scalar(c, "SELECT count(*) FROM pair_verdicts WHERE engine<>2")));
            Assert.Equal(0L, Convert.ToInt64(Database.Scalar(c, $"SELECT count(*) FROM pair_verdicts WHERE a={f[2].Id} OR b={f[2].Id}")));
        }
        long left = e.Store.CountPairVerdicts("t");
        Assert.Equal(before - 2, left);

        // cap: the least recently used rows go first; a row reported as used is refreshed (only if its last use is more than a day old)
        Age(e, "t", 3);
        var keep = (f[4].Id, f[5].Id);                                                      // the oldest remaining row
        e.Store.Maintain("t", 2, new[] { keep }, (int)left - 2);
        Assert.Equal(left - 2, e.Store.CountPairVerdicts("t"));
        Assert.Equal(1, e.Store.Load("t", 2, Want(Row(f[4], f[5]))).Count);
        Assert.Equal(0, e.Store.Load("t", 2, Want(Row(f[5], f[6]))).Count);                // next oldest was dropped
    }

    [Fact]
    public void Maintain_does_not_rewrite_rows_used_within_the_last_day_but_refreshes_older_ones_in_chunks()
    {
        var (f, e) = Files(40); using var _ = e;
        var rows = new List<PairVerdictRow>();
        for (int i = 0; i < 40; i++) for (int j = i + 1; j < 40; j++) rows.Add(Row(f[i], f[j]));   // 780 rows
        e.Store.Put("t", 1, rows);
        long fresh = Seen(e, rows[0].A, rows[0].B);
        e.Store.Maintain("t", 1, rows.Select(r => (r.A, r.B)).ToList(), 100_000);
        Assert.Equal(fresh, Seen(e, rows[0].A, rows[0].B));                                 // used a moment ago: not rewritten

        Age(e, "t", 2);
        long old = Seen(e, rows[0].A, rows[0].B);
        e.Store.Maintain("t", 1, rows.Take(500).Select(r => (r.A, r.B)).ToList(), 100_000);
        Assert.True(Seen(e, rows[0].A, rows[0].B) > old);                                   // refreshed
        Assert.Equal(old, Seen(e, rows[700].A, rows[700].B));                               // not reported as used: left alone
        Assert.Equal(780, e.Store.CountPairVerdicts("t"));
    }

    [Fact]
    public void Maintain_removes_a_row_whose_quick_hash_changed_even_if_size_and_mtime_did_not()
    {
        var (f, e) = Files(3); using var _ = e;
        using (var c = e.Store.Database.Open()) Database.Exec(c, "UPDATE files SET quick='q' || id");
        e.Store.Put("t", 1, new[] { Row(f[0], f[1]), Row(f[1], f[2]) });
        using (var c = e.Store.Database.Open()) Database.Exec(c, $"UPDATE files SET quick='changed' WHERE id={f[0].Id}");   // content changed under identical size + mtime
        e.Store.Maintain("t", 1, Array.Empty<(long, long)>(), 1000);
        Assert.Equal(1, e.Store.CountPairVerdicts("t"));
        Assert.Equal(1, e.Store.Load("t", 1, Want(Row(f[1], f[2]))).Count);
    }

    [Fact]
    public void Load_of_a_few_pairs_from_a_200k_row_table_is_fast_and_does_not_hold_the_table_in_memory()
    {
        var (f, e) = Files(640); using var _ = e;                                           // 640 files -> 204,480 pairs
        using (var c = e.Store.Database.Open())
        {
            Database.Exec(c, "UPDATE files SET quick='q' || id");
            Database.Exec(c, @"INSERT INTO pair_verdicts(kind,a,b,engine,a_size,a_mtime,a_quick,b_size,b_mtime,b_quick,seen,payload)
SELECT 'image', x.id, y.id, 5, x.size, x.mtime, x.quick, y.size, y.mtime, y.quick, 1, zeroblob(120) FROM files x JOIN files y ON x.id < y.id");
        }
        Assert.True(e.Store.CountPairVerdicts("image") > 200_000);
        var rnd = new Random(3);
        var wanted = new Dictionary<(long A, long B), (FileStamp A, FileStamp B)>();
        while (wanted.Count < 1000)
        {
            var x = f[rnd.Next(640)]; var y = f[rnd.Next(640)]; if (x.Id == y.Id) continue;
            var r = Row(x, y); wanted[(r.A, r.B)] = (r.StampA, r.StampB);
        }
        var stale = wanted.Keys.First();                                                    // one of them is stale
        wanted[stale] = (wanted[stale].A with { Size = -1 }, wanted[stale].B);
        var bigWanted = new Dictionary<(long A, long B), (FileStamp A, FileStamp B)>(wanted);
        for (int i = 0; i < 640 && bigWanted.Count < 60_000; i++) for (int j = i + 1; j < 640 && bigWanted.Count < 60_000; j++) { var r = Row(f[i], f[j]); bigWanted[(r.A, r.B)] = (r.StampA, r.StampB); }
        bigWanted[stale] = wanted[stale];

        long mem0 = GC.GetAllocatedBytesForCurrentThread();   // allocation on this thread: unaffected by tests running in parallel
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var got = e.Store.Load("image", 5, wanted);
        long ms = sw.ElapsedMilliseconds; long mem = GC.GetAllocatedBytesForCurrentThread() - mem0;
        Assert.Equal(999, got.Count);
        Assert.DoesNotContain(stale, got.Keys);
        Assert.All(got.Values, p => Assert.Equal(120, p.Length));
        Assert.True(ms < 20000, $"loading 1,000 pairs took {ms} ms");      // wall clock is only a gross guard (parallel tests share the CPU); the allocation check below is the real one
        Assert.True(mem < 30L * 1024 * 1024, $"{mem / 1048576} MB allocated for loading 1,000 pairs");

        sw.Restart();                                                                      // a wanted set that is not small is streamed instead
        var many = e.Store.Load("image", 5, bigWanted);
        Assert.Equal(bigWanted.Count - 1, many.Count);
        Assert.True(sw.ElapsedMilliseconds < 20_000, $"streaming {bigWanted.Count} pairs took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Verdicts_disappear_with_their_files_when_the_index_prunes_them_and_when_it_is_cleared()
    {
        var (f, e) = Files(3); using var _ = e;
        e.Store.Put("t", 1, new[] { Row(f[0], f[1]), Row(f[1], f[2]), Row(f[0], f[2]) });
        Assert.Equal(3, e.Store.CountPairVerdicts("t"));
        // a scan that no longer sees f[2] (last_scan differs) prunes it, and its verdicts with it
        e.Store.UpsertFiles(new[] { f[0], f[1] }, 2);
        Assert.Equal(1, e.Store.PruneUnseen(2, new[] { e.Files }));
        Assert.Equal(1, e.Store.CountPairVerdicts("t"));
        e.Store.ClearIndex();
        Assert.Equal(0, e.Store.CountPairVerdicts("t"));
        await Task.CompletedTask;
    }

    // ---------- schema ----------

    [Fact]
    public void Database_v4_is_migrated_to_v5_keeping_all_data_and_gets_an_empty_verdict_table()
    {
        using var env = new TestEnv();
        var path = Path.Combine(env.Root, "v4", "dupscout.db");
        var db = new Database(path);
        using (var c = db.Open())
        {
            Database.Exec(c, "DROP TABLE pair_verdicts; PRAGMA user_version=4;");        // what a 4.0.x install left on disk
            Database.Exec(c, "INSERT INTO files(path,size,ext,category) VALUES('C:\\old\\a.jpg',123,'.jpg',1),('C:\\old\\b.jpg',123,'.jpg',1); INSERT INTO scans(started_utc,status,roots,options) VALUES(1,'Completed','C:\\old','{}');");
            Database.Exec(c, "INSERT INTO features(file_id,kind,version,size,mtime,quick,data) VALUES(1,'image',3,123,5,'q',x'0102'); INSERT INTO collections(name,kind,created) VALUES('Trip','album',1);");
        }
        SqliteConnection.ClearAllPools();
        var migrated = new Database(path);
        Assert.False(migrated.RecoveredFromCorruption);
        using var c2 = migrated.Open();
        Assert.Equal(5L, Convert.ToInt64(Database.Scalar(c2, "PRAGMA user_version")));
        Assert.Equal(2L, Convert.ToInt64(Database.Scalar(c2, "SELECT count(*) FROM files")));
        Assert.Equal(1L, Convert.ToInt64(Database.Scalar(c2, "SELECT count(*) FROM scans")));
        Assert.Equal(1L, Convert.ToInt64(Database.Scalar(c2, "SELECT count(*) FROM features")));
        Assert.Equal(1L, Convert.ToInt64(Database.Scalar(c2, "SELECT count(*) FROM collections")));
        Assert.Equal(0L, Convert.ToInt64(Database.Scalar(c2, "SELECT count(*) FROM pair_verdicts")));
        Assert.Equal(1L, Convert.ToInt64(Database.Scalar(c2, "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='pair_verdicts_b'")));
        Database.Exec(c2, "INSERT INTO pair_verdicts(kind,a,b,engine,a_size,a_mtime,b_size,b_mtime,seen,payload) VALUES('image',1,2,1,1,1,1,1,1,x'01')");   // usable
        Database.Exec(c2, "DELETE FROM files WHERE id=2");
        Assert.Equal(0L, Convert.ToInt64(Database.Scalar(c2, "SELECT count(*) FROM pair_verdicts")));   // cascade
    }

    [Fact]
    public void A_failing_migration_rolls_back_completely_and_loses_nothing()
    {
        using var env = new TestEnv();
        var path = Path.Combine(env.Root, "v4bad", "dupscout.db");
        var db = new Database(path);
        using (var c = db.Open())
        {
            Database.Exec(c, "DROP TABLE pair_verdicts; PRAGMA user_version=4;");
            Database.Exec(c, "INSERT INTO files(path,size,ext,category) VALUES('C:\\old\\a.jpg',123,'.jpg',1);");
            Database.Exec(c, "CREATE TABLE pair_verdicts_b(x)");                           // a stray object that makes the v5 index step fail after the table step succeeded
        }
        SqliteConnection.ClearAllPools();
        Assert.ThrowsAny<Exception>(() => new Database(path));
        SqliteConnection.ClearAllPools();
        using var raw = new SqliteConnection($"Data Source={path};Pooling=False"); raw.Open();
        Assert.Equal(4L, Convert.ToInt64(Database.Scalar(raw, "PRAGMA user_version")));   // still version 4: the half-done step was rolled back
        Assert.Equal(0L, Convert.ToInt64(Database.Scalar(raw, "SELECT count(*) FROM sqlite_master WHERE name='pair_verdicts'")));
        Assert.Equal(1L, Convert.ToInt64(Database.Scalar(raw, "SELECT count(*) FROM files")));
    }

    // ---------- the version number cannot silently go stale ----------

    // To change the verification logic: edit the files below, bump ImageAnalyzer.VerdictVersion, then update both pinned values (the hash is printed by the failure).
    // ImageAnalyzer.cs is hashed without the VerdictVersion line, so the pixel / geometry thresholds, crop rescue, CropSearch and the thumbnail decode in it are covered too.
    private const int PinnedVerdictVersion = 4;      // 5.2 (D38): a perspective match must also hold with the pictures swapped
    // 5.1.3 (D35): hash updated WITHOUT a VerdictVersion bump. The edit in ImageAnalyzer.cs only schedules reads (an optional read gate around the two picture decodes of the
    // verification step, and the Pause check between candidate ranges); every threshold, decode size and decision is byte-for-byte the same code. Evidence: the
    // DataIntegrityAuditTests runs (default vs hard-disk friendly, fresh indexes, identical group lists) and this file's verdict tests.
    // 5.2 (D36): hash updated again WITHOUT a bump. The analysis step reads a picture into memory once and runs its two decodes from there (new Stream overloads of
    // WicDecoder.Load, GeometricVerifier.Signatures and .Extract; hard-disk friendly verification reads under the gate and decodes outside it); ImageReadOnceTests proves
    // the stored feature bytes and the 640-px ORB keypoints/descriptors are identical to the 5.1.3 read-from-file path for every format. Verification shares immutable feature
    // snapshots between threads (GeometricVerifier.Snap / FromSnapshot): Geometric_verdicts_from_shared_snapshots_equal_verdicts_from_fresh_features.
    // Security fix F83: hash updated WITHOUT a bump. ImageAnalyzer.cs only limits how many neighbours each hash tier nominates per picture; no threshold, decode or decision
    // of a nominated pair changed (the lower file id is still the query side). ServiceFindingsTests covers the limit.
    private const string PinnedVerifierSourceHash = "213B5C2272D3C40E8091E5978AF9DF8B3475240F54BFA08CB7494D1C86FF23A5";

    [Fact]
    public void Verifier_source_and_verdict_version_move_together()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "DupScout.sln"))) d = d.Parent;
        var dir = Path.Combine(d!.FullName, "src", "DupScout.Core", "Analysis", "Images");
        var sb = new StringBuilder();
        foreach (var f in new[] { "GeometricVerifier.cs", "ImageVerifier.cs", "WicDecoder.cs", "ImageHashing.cs", "ImageAnalyzer.cs", "CaptureTime.cs", Path.Combine("..", "..", "Compare", "JpegInfo.cs") })
        {
            var text = File.ReadAllText(Path.Combine(dir, f)).Replace("\r\n", "\n");
            if (f == "ImageAnalyzer.cs") text = Regex.Replace(text, @"public const int VerdictVersion = \d+;", "");
            sb.Append(f).Append('\n').Append(text).Append('\n');
        }
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        Assert.True(hash == PinnedVerifierSourceHash && ImageAnalyzer.VerdictVersion == PinnedVerdictVersion,
            $"Verification code changed (source hash {hash}). Cached pair verdicts must not survive that: bump ImageAnalyzer.VerdictVersion (now {ImageAnalyzer.VerdictVersion}), then set PinnedVerdictVersion and PinnedVerifierSourceHash in PairVerdictCacheTests.");
    }

    [Fact]
    public void Engine_number_carries_the_verifier_version_the_feature_format_and_the_opencv_build()
    {
        long e = new ImageAnalyzer().VerdictEngine;
        Assert.Equal(ImageAnalyzer.VerdictVersion * 1000 + ImageFeatures.FormatVersion, (int)(e >> 32));
        Assert.NotEqual(0u, (uint)(e & 0xFFFFFFFF));                                       // hash of the OpenCvSharp assembly version
        Assert.Equal(e, new ImageAnalyzer().VerdictEngine);                                // stable within and across runs (FNV, not string.GetHashCode)
    }
}
