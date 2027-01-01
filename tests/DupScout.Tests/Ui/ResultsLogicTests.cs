using DupScout.App.Results.Logic;
using DupScout.Core.Compare;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.Tests.Ui;

public class ResultCategoryTests
{
    static GroupSummary G(long id, GroupKind k, FileCategory c, bool review = false, long rec = 100, int n = 2, string summary = "", string title = "x.jpg", double? score = null) =>
        new(id, k, c, summary, review, rec, n, 1000, score, title);

    [Fact]
    public void Every_group_belongs_to_exactly_one_category_and_totals_do_not_double_count()
    {
        var all = new[]
        {
            G(1, GroupKind.Exact, FileCategory.Image), G(2, GroupKind.Exact, FileCategory.Document), G(3, GroupKind.Exact, FileCategory.Archive),
            G(4, GroupKind.SimilarImage, FileCategory.Image, summary: "Resized"), G(5, GroupKind.SimilarImage, FileCategory.Image, review: true),
            G(6, GroupKind.SimilarDocument, FileCategory.Document), G(7, GroupKind.SimilarVideo, FileCategory.Video), G(8, GroupKind.SimilarAudio, FileCategory.Audio),
            G(9, GroupKind.SimilarArchive, FileCategory.Archive), G(10, GroupKind.Exact, FileCategory.Video, review: true)
        };
        var stats = ResultCategories.Summarise(all);
        Assert.Equal(all.Length, stats.Sum(s => s.Groups));
        Assert.Equal(all.Sum(g => g.ReclaimableBytes), stats.Sum(s => s.ReclaimBytes));
        Assert.Equal(2, stats[(int)ResultCategory.Exact].Groups);          // image + document exact copies
        Assert.Equal(2, stats[(int)ResultCategory.Other].Groups);          // exact archive + similar archive
        Assert.Equal(2, stats[(int)ResultCategory.Possible].Groups);       // needs review wins over the kind
        Assert.Equal(1, stats[(int)ResultCategory.Modified].Groups);
    }

    [Theory]
    [InlineData("exact", ResultCategory.Exact), InlineData("modified", ResultCategory.Modified), InlineData("images", ResultCategory.Modified),
     InlineData("possible", ResultCategory.Possible), InlineData("review", ResultCategory.Possible), InlineData("documents", ResultCategory.Documents),
     InlineData("videos", ResultCategory.Videos), InlineData("audio", ResultCategory.Audio), InlineData("allfiles", ResultCategory.Other)]
    public void Keys_map_to_categories(string key, ResultCategory expected) => Assert.Equal(expected, ResultCategories.FromKey(key));

    [Fact]
    public void Unknown_keys_and_the_results_key_mean_overview() { Assert.Null(ResultCategories.FromKey("results")); Assert.Null(ResultCategories.FromKey("zzz")); Assert.Null(ResultCategories.FromKey(null)); }

    [Fact]
    public void Category_page_keys_round_trip_through_the_nav_map()
    {
        foreach (var c in ResultCategories.All)
        {
            var key = ResultCategories.Key(c);
            Assert.Equal(c, ResultCategories.FromKey(key));
            Assert.Equal(key, DupScout.App.Shell.Logic.NavMap.ResultsKey(key));
        }
    }

    [Fact]
    public void Possible_matches_say_they_are_not_confirmed_and_ai_similarity_is_not_a_category()
    {
        Assert.Contains("NOT be confirmed", ResultCategories.Description(ResultCategory.Possible));
        Assert.DoesNotContain(ResultCategories.All, c => ResultCategories.Title(c).Contains("visually", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(7, ResultCategories.All.Length);
    }
}

public class GroupFilteringTests
{
    static GroupSummary G(long id, GroupKind k, FileCategory c, long rec, int n, string title, string summary = "", bool review = false, double? score = null) =>
        new(id, k, c, summary, review, rec, n, rec + 10, score, title);

    readonly List<GroupSummary> _all = new()
    {
        G(1, GroupKind.SimilarImage, FileCategory.Image, 5_000_000, 3, "beach.jpg", "Resized / re-compressed", score: 0.9),
        G(2, GroupKind.SimilarImage, FileCategory.Image, 200_000, 2, "Alps.jpg", "Cropped", score: 0.7),
        G(3, GroupKind.SimilarImage, FileCategory.Image, 20_000_000, 5, "city.jpg", "Rotated"),
        G(4, GroupKind.SimilarImage, FileCategory.Image, 100, 2, "dog.jpg", "Mirrored", review: true),
        G(5, GroupKind.Exact, FileCategory.Document, 12_000, 2, "report.docx"),
        G(6, GroupKind.Exact, FileCategory.Image, 50_000, 4, "photo.png"),
    };

    [Fact]
    public void Category_selects_only_its_groups() =>
        Assert.Equal(new long[] { 3, 1, 2 }, GroupFiltering.Apply(_all, ResultCategory.Modified, new GroupFilterState()).Select(g => g.Id));

    [Fact]
    public void Possible_matches_contain_only_unconfirmed_groups() =>
        Assert.Equal(new long[] { 4 }, GroupFiltering.Apply(_all, ResultCategory.Possible, new GroupFilterState()).Select(g => g.Id));

    [Fact]
    public void Minimum_size_filters_on_recoverable_bytes() =>
        Assert.Equal(new long[] { 3, 1 }, GroupFiltering.Apply(_all, ResultCategory.Modified, new GroupFilterState { MinRecoverableBytes = 1 << 20 }).Select(g => g.Id));

    [Fact]
    public void Relation_filter_uses_the_stored_summary()
    {
        var f = new GroupFilterState { Relation = RelationClass.Cropped };
        Assert.Equal(new long[] { 2 }, GroupFiltering.Apply(_all, ResultCategory.Modified, f).Select(g => g.Id));
        f.Relation = RelationClass.Recompressed;
        Assert.Equal(new long[] { 1 }, GroupFiltering.Apply(_all, ResultCategory.Modified, f).Select(g => g.Id));
    }

    [Fact]
    public void File_type_filter_applies_on_exact_page() =>
        Assert.Equal(new long[] { 5 }, GroupFiltering.Apply(_all, ResultCategory.Exact, new GroupFilterState { FileType = FileCategory.Document }).Select(g => g.Id));

    [Fact]
    public void Search_matches_title_case_insensitively_or_path_hits()
    {
        Assert.Equal(new long[] { 2 }, GroupFiltering.Apply(_all, ResultCategory.Modified, new GroupFilterState { Search = "alps" }).Select(g => g.Id));
        var withPaths = GroupFiltering.Apply(_all, ResultCategory.Modified, new GroupFilterState { Search = "holiday" }, new HashSet<long> { 1, 3 });
        Assert.Equal(new long[] { 3, 1 }, withPaths.Select(g => g.Id));
    }

    [Fact]
    public void Folder_filter_needs_a_path_hit()
    {
        var f = new GroupFilterState { Folder = "D:\\Holiday" };
        Assert.Empty(GroupFiltering.Apply(_all, ResultCategory.Modified, f, new HashSet<long>()));
        Assert.Equal(new long[] { 1 }, GroupFiltering.Apply(_all, ResultCategory.Modified, f, new HashSet<long> { 1 }).Select(g => g.Id));
    }

    [Theory]
    [InlineData(GroupSortKey.Recoverable, true, new long[] { 3, 1, 2 })]
    [InlineData(GroupSortKey.Recoverable, false, new long[] { 2, 1, 3 })]
    [InlineData(GroupSortKey.FileCount, true, new long[] { 3, 1, 2 })]
    [InlineData(GroupSortKey.Name, false, new long[] { 2, 1, 3 })]
    [InlineData(GroupSortKey.Name, true, new long[] { 3, 1, 2 })]
    [InlineData(GroupSortKey.BestScore, true, new long[] { 1, 2, 3 })]
    public void Sorting(GroupSortKey key, bool desc, long[] expected) =>
        Assert.Equal(expected, GroupFiltering.Apply(_all, ResultCategory.Modified, new GroupFilterState { Sort = key, Descending = desc }).Select(g => g.Id));

    [Fact]
    public void Equal_keys_are_ordered_by_id_so_the_list_is_stable()
    {
        var tie = new[] { G(9, GroupKind.Exact, FileCategory.Image, 10, 2, "a"), G(3, GroupKind.Exact, FileCategory.Image, 10, 2, "b"), G(5, GroupKind.Exact, FileCategory.Image, 10, 2, "c") };
        Assert.Equal(new long[] { 3, 5, 9 }, GroupFiltering.Sort(tie, GroupSortKey.Recoverable, true).Select(g => g.Id));
    }

    [Fact]
    public void Twenty_thousand_groups_filter_and_sort_in_well_under_a_second()
    {
        var rnd = new Random(7);
        var big = Enumerable.Range(1, 20_000).Select(i => G(i, GroupKind.SimilarImage, FileCategory.Image, rnd.Next(1, 50_000_000), rnd.Next(2, 9), $"img{i}.jpg", "Resized")).ToList();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = GroupFiltering.Apply(big, ResultCategory.Modified, new GroupFilterState { MinRecoverableBytes = 1 << 20, Relation = RelationClass.Resized, Search = "img1" });
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1000, sw.ElapsedMilliseconds + " ms");
        Assert.All(r, g => Assert.True(g.ReclaimableBytes >= 1 << 20));
    }
}

public class MemberBadgeTests
{
    static MemberFacts F(string p, long size = 1000, int w = 1000, int h = 800, int daysOld = 0, int? q = null, double? block = null, bool up = false, bool dmg = false, bool cam = false) =>
        new(p, size, w, h, new DateTime(2024, 1, 1).AddDays(-daysOld), FileCategory.Image, q, block, up, dmg, dmg ? "cut short" : null, cam);

    static string[] Texts(IReadOnlyList<MemberFacts> all, MemberFacts me, string? rec = null, string? user = null) =>
        MemberBadges.Derive(all, me, rec, user).Select(b => b.Text).ToArray();

    [Fact]
    public void Identical_copies_get_no_comparison_badges()
    {
        var a = F("a"); var b = F("b");
        Assert.Empty(Texts(new[] { a, b }, a)); Assert.Empty(Texts(new[] { a, b }, b));
    }

    [Fact]
    public void Higher_resolution_smaller_file_older_and_newer_are_derived_from_the_other_copies()
    {
        var big = F("big", size: 4000, w: 4000, h: 3000, daysOld: 30); var small = F("small", size: 900, w: 1000, h: 750, daysOld: 0);
        var all = new[] { big, small };
        Assert.Contains("Higher resolution", Texts(all, big)); Assert.Contains("Older", Texts(all, big));
        Assert.Contains("Smaller file", Texts(all, small)); Assert.Contains("Newer", Texts(all, small));
        Assert.Contains("Lower resolution", Texts(all, small));
        Assert.DoesNotContain("Higher resolution", Texts(all, small));
    }

    [Fact]
    public void Recommended_and_your_choice_badges_follow_the_decision()
    {
        var a = F("a"); var b = F("b");
        Assert.Contains("Recommended to keep", Texts(new[] { a, b }, a, rec: "A"));            // path comparison is case-insensitive
        Assert.DoesNotContain("Recommended to keep", Texts(new[] { a, b }, b, rec: "a"));
        Assert.Contains("Your choice", Texts(new[] { a, b }, b, rec: "a", user: "b"));
    }

    [Fact]
    public void Damaged_copy_is_flagged_and_never_looks_original()
    {
        var ok = F("ok", cam: true); var bad = F("bad", dmg: true, cam: true);
        var t = Texts(new[] { ok, bad }, bad);
        Assert.Contains("Possible damage", t); Assert.DoesNotContain("Lower quality", t);
        Assert.Contains("Original-looking", Texts(new[] { ok, bad }, ok));
    }

    [Fact]
    public void Lower_quality_needs_measured_signals()
    {
        var good = F("good", q: 95, block: 0.01); var worse = F("worse", q: 60, block: 0.3);
        Assert.Contains("Lower quality", Texts(new[] { good, worse }, worse));
        Assert.DoesNotContain("Lower quality", Texts(new[] { good, worse }, good));
        var up = F("up", up: true);
        Assert.Contains("Lower quality", Texts(new[] { good, up }, up));
        Assert.DoesNotContain("Lower quality", Texts(new[] { F("x", q: 90), F("y", q: 88) }, F("y", q: 88)));
    }

    [Fact]
    public void Original_looking_is_worded_as_an_estimate() =>
        Assert.Contains("Estimate", MemberBadges.Derive(new[] { F("a", cam: true), F("b") }, F("a", cam: true), null, null).First(b => b.Text == "Original-looking").Tip);
}

public class GroupDecisionTests
{
    static GroupDecision D(string? suggested = "b", string? rec = null, params string[] paths) =>
        new(1, paths.Length == 0 ? new[] { "a", "b", "c" } : paths, suggested, rec);

    [Fact]
    public void Keeper_priority_is_user_then_recommendation_then_scan_suggestion_then_first()
    {
        var d = D(suggested: "b"); Assert.Equal("b", d.EffectiveKeeper);
        d.RecommendedPath = "c"; Assert.Equal("c", d.EffectiveKeeper);
        d.OverrideKeeper("a"); Assert.Equal("a", d.EffectiveKeeper); Assert.True(d.IsUserChoice("a"));
        d.ClearChoice(); Assert.Equal("c", d.EffectiveKeeper);
        Assert.Equal("a", D(suggested: null).EffectiveKeeper);
    }

    [Fact]
    public void Nothing_is_offered_until_asked_and_the_keeper_is_never_offered()
    {
        var d = D(); var sel = new SelectionState();
        Assert.Equal(0, sel.Count);
        Assert.False(GroupSelection.Toggle(sel, d, GroupKind.Exact, "b", 10));            // the keeper cannot be ticked
        Assert.Equal(0, sel.Count);
        Assert.Equal(2, GroupSelection.SelectOthers(sel, d, GroupKind.Exact, _ => 10));
        Assert.True(sel.Contains("a")); Assert.True(sel.Contains("c")); Assert.False(sel.Contains("b"));
    }

    [Fact]
    public void Select_all_never_selects_the_keeper_even_if_it_was_ticked_before()
    {
        var d = D(); var sel = new SelectionState();
        sel.Add(new SelectedFile("b", GroupKind.Exact, 10, 1, 3));                       // somehow ticked
        GroupSelection.SelectOthers(sel, d, GroupKind.Exact, _ => 10);
        Assert.False(sel.Contains("b"));
    }

    [Fact]
    public void Keep_this_one_instead_changes_the_keeper_but_ticks_nothing()
    {
        var d = D(); var sel = new SelectionState();
        sel.Add(new SelectedFile("a", GroupKind.Exact, 10, 1, 3));
        d.OverrideKeeper("a"); GroupSelection.AfterKeeperChanged(sel, d);
        Assert.False(sel.Contains("a"));                                                 // the new keeper is un-ticked
        Assert.Equal(0, sel.Count);                                                      // and nothing else got ticked
    }

    [Fact]
    public void Keep_everything_and_keep_both_protect_copies()
    {
        var d = D(); d.KeepEverything();
        Assert.Null(d.EffectiveKeeper); Assert.Empty(d.OthersToSelect());
        var d2 = D(); d2.Protect("c");
        Assert.Equal(new[] { "a" }, d2.OthersToSelect()); Assert.True(d2.IsDecided);
        Assert.False(d2.CanSelect("c"));
    }

    [Fact]
    public void Missing_files_cannot_be_selected()
    {
        var d = D(); d.MarkMissing("a");
        Assert.Equal(new[] { "c" }, d.OthersToSelect());
    }

    [Fact]
    public void Decisions_survive_in_the_store_and_restore_into_a_new_decision()
    {
        var store = new DecisionStore(); long changed = -1; store.GroupChanged += id => changed = id;
        var d = D(); d.OverrideKeeper("c"); d.Protect("a");
        store.Set(1, d.ToChoice()!);
        Assert.Equal(1, changed); Assert.True(store.IsDecided(1));
        var d2 = new GroupDecision(1, new[] { "a", "b", "c" }, "b", null, store.Get(1));
        Assert.Equal("c", d2.EffectiveKeeper); Assert.True(d2.IsProtected("a"));
        store.Clear(); Assert.False(store.IsDecided(1)); Assert.Equal(0, changed);
    }
}

public class QualityTableTests
{
    static FileQuality Q(string name, int w, int h, long size, int? jpeg, double? sharp, DateTime? mod = null, IntegrityStatus ig = IntegrityStatus.Ok) => new()
    {
        Path = "C:\\" + name, Name = name, Category = FileCategory.Image, Width = w, Height = h, SizeBytes = size, JpegQuality = jpeg, Sharpness = sharp, Format = "JPEG",
        Integrity = ig, ModifiedUtc = mod ?? new DateTime(2024, 1, 1), CreatedUtc = new DateTime(2024, 1, 1)
    };

    [Fact]
    public void Rows_mark_the_winner_only_where_better_is_measurable()
    {
        var t = QualityTable.Build(new[] { Q("a.jpg", 4000, 3000, 5_000_000, 95, 12.0), Q("b.jpg", 1000, 750, 900_000, 70, 6.0, new DateTime(2024, 2, 1)) }, "C:\\a.jpg");
        Assert.True(t.Columns[0].IsRecommended);
        var res = t.Rows.First(r => r.Label == "Resolution"); Assert.Equal(0, res.Winner);
        Assert.Equal(0, t.Rows.First(r => r.Label == "JPEG quality").Winner);
        Assert.Equal(0, t.Rows.First(r => r.Label == "Sharpness").Winner);
        Assert.Equal(0, t.Rows.First(r => r.Label == "Modified").Winner);                // earlier date
        Assert.Equal(-1, t.Rows.First(r => r.Label == "File size").Winner);              // size alone is not a quality signal
        Assert.All(t.Rows.Where(r => r.Winner >= 0), r => Assert.True(r.Cells[r.Winner].IsWinner));
    }

    [Fact]
    public void Equal_values_have_no_winner_and_damage_is_shown()
    {
        var t = QualityTable.Build(new[] { Q("a.jpg", 1000, 800, 100, 90, 5.0), Q("b.jpg", 1000, 800, 100, 90, 5.0, ig: IntegrityStatus.Truncated) }, null);
        Assert.Equal(-1, t.Rows.First(r => r.Label == "Resolution").Winner);
        Assert.Equal(-1, t.Rows.First(r => r.Label == "JPEG quality").Winner);
        Assert.Equal("cut short", t.Rows.First(r => r.Label == "Integrity").Cells[1].Text);
        Assert.Equal(0, t.Rows.First(r => r.Label == "Integrity").Winner);
    }
}

public class WhyMatchedTests
{
    static FileRecord R(string p, string? sha = null, long size = 100) => new() { Path = p, Size = size, Sha256 = sha, Category = FileCategory.Image };

    [Fact]
    public void Exact_copies_cite_measured_sha_evidence()
    {
        var hero = R("a", "abc"); var m = new GroupMember { File = R("b", "abc") };
        var lines = WhyMatched.FromScan(GroupKind.Exact, hero, m, false);
        Assert.Contains(lines, l => l.IsMeasured && l.Text.Contains("SHA-256")); Assert.All(lines, l => Assert.True(l.IsMeasured));
    }

    [Fact]
    public void Similar_images_never_present_a_score_as_proof_and_unconfirmed_ones_say_so()
    {
        var m = new GroupMember { File = R("b"), Score = 0.93, Relation = "Resized", Method = "local features" };
        var lines = WhyMatched.FromScan(GroupKind.SimilarImage, R("a"), m, needsReview: true);
        var score = lines.First(l => l.Text.Contains("93%"));
        Assert.False(score.IsMeasured); Assert.Contains("not a probability", score.Text); Assert.Contains("not proof", score.Text);
        Assert.Contains(lines, l => l.Text.Contains("could not confirm") && !l.IsMeasured);
    }

    [Fact]
    public void Group_headline_distinguishes_confirmed_from_possible()
    {
        Assert.Contains("Confirmed", WhyMatched.GroupHeadline(GroupKind.SimilarImage, false));
        Assert.Contains("not confirmed", WhyMatched.GroupHeadline(GroupKind.SimilarImage, true));
        Assert.Contains("identical", WhyMatched.GroupHeadline(GroupKind.Exact, false));
    }
}
