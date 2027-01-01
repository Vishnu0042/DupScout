using DupScout.App.Photos.Logic;
using DupScout.Core.Ai;

namespace DupScout.Tests.Ui;

/// <summary>5.1.1 usability of the quality filter: counts per category, "marked fine", "not measured yet", sorting by the measured numbers, and the plain-language words.</summary>
public class PhotoQualityUsabilityTests
{
    static readonly DateTime Now = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    static readonly DateTime Mod = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A photo with a measurement: sharpness, brightness; flags derived from the same numbers the app uses.</summary>
    static PhotoInfo M(long id, float sharp, float bright = 120f, bool fine = false, float highlight = 230f, float shadow = 10f, float median = 120f, float detail = 500f, string[]? kinds = null, float residual = 100f)
    {
        var q = new PhotoQuality(sharp, bright, 0f, 0f, 40f, shadow, highlight, median, detail, residual);
        var tech = new List<string>(); if (q.Blurry) tech.Add(PhotoFlags.Blurry); if (q.Dark) tech.Add(PhotoFlags.Dark); if (q.Overexposed) tech.Add(PhotoFlags.Over);
        return new PhotoInfo(id, $@"C:\Pics\{id}.jpg", 1000, Mod, 640, 480, kinds ?? Array.Empty<string>(), 0, 0, 0, tech, q, fine, "sig" + id);
    }
    static PhotoInfo U(long id) => new(id, $@"C:\Pics\{id}.jpg", 1000, Mod, 640, 480, Array.Empty<string>(), 0, 0, 0, null, null, false, "sig" + id);
    static PhotoInfo X(long id) => U(id) with { Unmeasurable = true };
    static IEnumerable<long> Ids(IEnumerable<PhotoInfo> l) => l.Select(p => p.Id);

    [Fact]
    public void Flags_come_from_the_measured_numbers_and_a_mark_hides_them_from_every_flag_filter_but_not_from_Marked_fine()
    {
        var all = new[] { M(1, 10), M(2, 500), M(3, 10, fine: true), M(4, 500, highlight: 60f, bright: 20f), M(5, 500, median: 230f, shadow: 150f), U(6) };
        Assert.Equal(new long[] { 1 }, Ids(PhotoBrowse.Apply(all, new BrowseFilter(Technical: PhotoFlags.Blurry), Now)));        // 3 is blurry too but was marked fine
        Assert.Equal(new long[] { 4 }, Ids(PhotoBrowse.Apply(all, new BrowseFilter(Technical: PhotoFlags.Dark), Now)));
        Assert.Equal(new long[] { 5 }, Ids(PhotoBrowse.Apply(all, new BrowseFilter(Technical: PhotoFlags.Over), Now)));
        Assert.Equal(new long[] { 3 }, Ids(PhotoBrowse.Apply(all, new BrowseFilter(Technical: PhotoFlags.Fine), Now)));
        Assert.Equal(new long[] { 6 }, Ids(PhotoBrowse.Apply(all, new BrowseFilter(Technical: PhotoFlags.NotMeasured), Now)));
        Assert.Empty(PhotoBrowse.ActiveFlags(all[2])); Assert.Equal(new[] { PhotoFlags.Blurry }, PhotoBrowse.ActiveFlags(all[0])); Assert.Empty(PhotoBrowse.ActiveFlags(all[5]));
    }

    [Fact]
    public void Counts_per_category_follow_the_other_filters_and_never_count_the_category_itself_as_a_filter()
    {
        var all = new[] { M(1, 10, kinds: new[] { "Animals" }), M(2, 10, kinds: new[] { "People" }), M(3, 10, kinds: new[] { "Animals" }, fine: true), M(4, 500, highlight: 60f, kinds: new[] { "Animals" }), U(5) };
        var c = PhotoBrowse.Counts(all, new BrowseFilter(), Now).Technical!;
        Assert.Equal(2, c[PhotoFlags.Blurry]); Assert.Equal(1, c[PhotoFlags.Dark]); Assert.Equal(1, c[PhotoFlags.Fine]); Assert.Equal(1, c[PhotoFlags.NotMeasured]);
        var animals = PhotoBrowse.Counts(all, new BrowseFilter(Kind: "Animals"), Now).Technical!;                                  // other filters apply
        Assert.Equal(1, animals[PhotoFlags.Blurry]); Assert.Equal(1, animals[PhotoFlags.Fine]); Assert.False(animals.ContainsKey(PhotoFlags.NotMeasured));
        var chosen = PhotoBrowse.Counts(all, new BrowseFilter(Technical: PhotoFlags.Dark), Now).Technical!;                          // the chosen category does not hide the others' numbers
        Assert.Equal(2, chosen[PhotoFlags.Blurry]);
    }

    [Fact]
    public void Blurriest_first_puts_the_softest_first_and_plain_pictures_and_unmeasured_photos_last_darkest_and_brightest_use_the_mean()
    {
        var all = new[] { M(1, 300), M(2, 5), M(3, 60), M(4, 0, detail: 2f, residual: 1f), U(5), M(6, 20) };
        Assert.Equal(new long[] { 2, 6, 3, 1, 4, 5 }, Ids(PhotoBrowse.Sort(all, PhotoSort.Blurriest)));          // 4 is plain (sky, fog): nothing to judge, so last among the measured
        var tones = new[] { M(1, 100, bright: 80f), M(2, 100, bright: 10f), M(3, 100, bright: 200f), U(4) };
        Assert.Equal(new long[] { 2, 1, 3, 4 }, Ids(PhotoBrowse.Sort(tones, PhotoSort.Darkest)));
        Assert.Equal(new long[] { 3, 1, 2, 4 }, Ids(PhotoBrowse.Sort(tones, PhotoSort.Brightest)));
        Assert.Equal(new long[] { 1, 2, 3 }, Ids(PhotoBrowse.Sort(new[] { M(3, 100, bright: 5f), M(1, 100, bright: 5f), M(2, 100, bright: 5f) }, PhotoSort.Darkest)));     // equal numbers: ordered by path, so the list does not jump around
    }

    [Fact]
    public void The_filter_menu_shows_a_count_per_choice_and_only_offers_marked_and_not_measured_when_there_are_some()
    {
        var counts = new Dictionary<string, int> { [PhotoFlags.Blurry] = 12, [PhotoFlags.Over] = 3 };
        var e = QualityText.FilterEntries(counts, null);
        Assert.Equal(new[] { "Any quality", "Blurry  (12)", "Too dark  (0)", "Over-exposed  (3)" }, e.Select(x => x.Text));
        Assert.Equal(new[] { "", PhotoFlags.Blurry, PhotoFlags.Dark, PhotoFlags.Over }, e.Select(x => x.Value));
        var more = QualityText.FilterEntries(new Dictionary<string, int> { [PhotoFlags.Fine] = 2, [PhotoFlags.NotMeasured] = 40 }, null).Select(x => x.Text).ToList();
        Assert.Contains("Marked fine  (2)", more); Assert.Contains("Not measured yet  (40)", more);
        Assert.Contains(QualityText.FilterEntries(null, PhotoFlags.Fine), x => x.Value == PhotoFlags.Fine);                    // the current choice never vanishes from the list
    }

    [Fact]
    public void A_tile_says_why_it_is_listed_with_its_numbers_and_how_to_clear_it()
    {
        var blurry = M(1, 12.4f); Assert.Equal("Blurry", QualityText.Badge(blurry));
        var tip = QualityText.BadgeTip(blurry); Assert.Contains("12", tip); Assert.Contains("40", tip); Assert.Contains("mark it as fine", tip);
        var both = M(2, 10, highlight: 50f); Assert.Equal("Blurry, Too dark", QualityText.Badge(both));
        var fine = M(3, 10, fine: true); Assert.Equal("Marked fine", QualityText.Badge(fine)); Assert.Contains("marked this photo as fine", QualityText.BadgeTip(fine)); Assert.Contains("remove the mark", QualityText.BadgeTip(fine));
        Assert.Equal("", QualityText.Badge(M(4, 500))); Assert.Equal("", QualityText.BadgeTip(M(4, 500))); Assert.Equal("", QualityText.Badge(U(5))); Assert.Equal("", QualityText.BadgeTip(U(5)));
    }

    [Fact]
    public void Not_measured_is_explicit_and_says_what_measuring_costs()
    {
        var none = QualityText.Note(108, 0, null, false)!; Assert.Contains("not been measured yet", none); Assert.Contains("108", none); Assert.Contains("no download", none);
        Assert.Null(QualityText.Note(100, 100, null, false));                                              // everything measured and no quality filter: say nothing
        Assert.Contains("12 of 100 photos are not measured yet", QualityText.Note(100, 88, null, false)!);
        var filtered = QualityText.Note(100, 88, PhotoFlags.Blurry, false)!; Assert.Contains("very little fine detail", filtered); Assert.Contains("12 of 100", filtered); Assert.Contains("nothing is deleted", filtered);
        Assert.DoesNotContain("nothing is deleted", QualityText.Note(100, 88, PhotoFlags.Blurry, false, compact: true)!);            // a short window gets only the meaning
        Assert.True(QualityText.NeedsMeasuring(100, 88)); Assert.False(QualityText.NeedsMeasuring(100, 100)); Assert.False(QualityText.NeedsMeasuring(0, 0));
        Assert.Null(QualityText.Note(0, 0, null, false));
    }

    [Fact]
    public void Every_text_is_plain_language_and_promises_nothing_is_done_to_the_photo()
    {
        string[] jargon = { "laplac", "kurtosis", "percentile", "variance", "histogram", "gaussian", "derivative", "pixel value", "threshold" };
        var texts = new List<string> { QualityText.HowMeasured, QualityText.Detail(""), QualityText.Note(10, 0, null, false)!, QualityText.Note(10, 5, null, true)! };
        foreach (var f in new[] { PhotoFlags.Blurry, PhotoFlags.Dark, PhotoFlags.Over, PhotoFlags.Fine, PhotoFlags.NotMeasured }) { texts.Add(QualityText.Explain(f)); texts.Add(QualityText.Detail(f)); }
        foreach (var t in texts) { Assert.NotEmpty(t); foreach (var j in jargon) Assert.DoesNotContain(j, t, StringComparison.OrdinalIgnoreCase); Assert.True(t.Length < 400, t); }
        Assert.Contains("not by AI", QualityText.HowMeasured); Assert.Contains("nothing is deleted, moved or changed", QualityText.HowMeasured);
        Assert.Contains("Blurriest first", QualityText.SortLabel(PhotoSort.Blurriest));
    }

    [Fact]
    public void Every_count_equals_the_list_behind_it_even_for_marked_unmeasured_and_unreadable_photos()
    {
        // a byte-identical copy marked fine whose own measurement is missing (old 5.1.0 result): it is "marked fine", not also "not measured yet"
        var all = new[] { M(1, 10), M(2, 10, fine: true), U(3) with { MarkedFine = true }, U(4), X(5), X(6) with { MarkedFine = true }, M(7, 500) };
        var counts = PhotoBrowse.Counts(all, new BrowseFilter(), Now).Technical!;
        foreach (var tag in new[] { PhotoFlags.Blurry, PhotoFlags.Dark, PhotoFlags.Over, PhotoFlags.Fine, PhotoFlags.NotMeasured, PhotoFlags.Unreadable })
            Assert.Equal(counts.GetValueOrDefault(tag), PhotoBrowse.Apply(all, new BrowseFilter(Technical: tag), Now).Count);
        Assert.Equal(3, counts[PhotoFlags.Fine]); Assert.Equal(1, counts[PhotoFlags.NotMeasured]); Assert.Equal(1, counts[PhotoFlags.Unreadable]); Assert.Equal(1, counts[PhotoFlags.Blurry]);
        Assert.Equal(all.Length, counts.Values.Sum() + 1);                        // every photo is in exactly one category, except the sharp measured one that has none
    }

    [Fact]
    public void Photos_that_can_never_be_read_do_not_keep_Measure_now_switched_on()
    {
        Assert.False(QualityText.NeedsMeasuring(10, 10));                          // the page counts unreadable photos as settled
        Assert.Contains("1 photo could not be read", QualityText.Note(10, 10, PhotoFlags.Blurry, false, unreadable: 1)!);
        Assert.Contains("2 photos could not be read", QualityText.Note(10, 10, PhotoFlags.Blurry, false, unreadable: 2)!);
        Assert.Contains("None of these 3 photos could be read", QualityText.Note(3, 3, null, false, unreadable: 3)!);
        Assert.Contains(QualityText.FilterEntries(new Dictionary<string, int> { [PhotoFlags.Unreadable] = 2 }, null), x => x.Value == PhotoFlags.Unreadable);
        Assert.DoesNotContain(QualityText.FilterEntries(null, null), x => x.Value == PhotoFlags.Unreadable);
    }
}
