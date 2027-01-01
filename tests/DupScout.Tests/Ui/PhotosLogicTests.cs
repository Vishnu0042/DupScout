using DupScout.App.Photos.Logic;
using DupScout.Core.Ai;

namespace DupScout.Tests.Ui;

/// <summary>The pure rules of the Photos page: filters, sorting, facet counts, score words, label search, grid arithmetic, model wording, progress tracking.</summary>
public class PhotosLogicTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    private static PhotoInfo P(long id, string path, long size = 500_000, int ageDays = 10, string[]? kinds = null, int people = 0, int pets = 0) =>
        new(id, path, size, Now.AddDays(-ageDays), 100, 100, kinds ?? Array.Empty<string>(), people, pets, 0);

    private static readonly List<PhotoInfo> Library = new()
    {
        P(1, @"C:\Pics\Holiday\beach_dog.jpg", 2_000_000, 5, new[] { "Pets and animals", "Landscapes" }, 0, 1),
        P(2, @"C:\Pics\Holiday\family.jpg", 6_500_000, 40, new[] { "People" }, 3, 0),
        P(3, @"C:\Pics\Holiday\Sub\sunset.JPG", 300_000, 400, new[] { "Landscapes" }),
        P(4, @"C:\Pics\Screens\Screenshot 1.png", 80_000, 2, new[] { "Screenshots" }),
        P(5, @"C:\Pics\Screens\café menu.png", 1_500_000, 200, new[] { "Documents" }),
        P(6, @"C:\Other\cat.jpg", 3_000_000, 20, new[] { "Pets and animals" }, 0, 2),
    };

    [Fact]
    public void Empty_filter_shows_everything_and_each_part_narrows()
    {
        Assert.Equal(6, PhotoBrowse.Apply(Library, new BrowseFilter(), Now).Count);
        Assert.True(new BrowseFilter().IsEmpty);
        Assert.Equal(new long[] { 1, 6 }, PhotoBrowse.Apply(Library, new BrowseFilter(Kind: "Pets and animals"), Now).Select(p => p.Id).OrderBy(i => i));
        Assert.Equal(new long[] { 2 }, PhotoBrowse.Apply(Library, new BrowseFilter(HasPeople: true), Now).Select(p => p.Id));
        Assert.Equal(new long[] { 1, 6 }, PhotoBrowse.Apply(Library, new BrowseFilter(HasPet: true), Now).Select(p => p.Id).OrderBy(i => i));
        Assert.Equal(new long[] { 4, 5 }, PhotoBrowse.Apply(Library, new BrowseFilter(Folder: @"C:\Pics\Screens"), Now).Select(p => p.Id).OrderBy(i => i));
        Assert.Equal(new long[] { 1, 2, 3 }, PhotoBrowse.Apply(Library, new BrowseFilter(Folder: @"C:\Pics\Holiday\"), Now).Select(p => p.Id).OrderBy(i => i));     // subfolders included, trailing slash fine
        Assert.Empty(PhotoBrowse.Apply(Library, new BrowseFilter(Folder: @"C:\Pic"), Now));                                                                         // a prefix of a name is not a folder
        Assert.Equal(new long[] { 1 }, PhotoBrowse.Apply(Library, new BrowseFilter(Kind: "pets and animals", Folder: @"C:\Pics"), Now).Select(p => p.Id));      // kind is case-insensitive
    }

    [Fact]
    public void Date_size_and_name_filters()
    {
        Assert.Equal(new long[] { 1, 4, 6 }, PhotoBrowse.Apply(Library, new BrowseFilter(Date: DatePreset.Last30Days), Now).Select(p => p.Id).OrderBy(i => i));
        Assert.Equal(new long[] { 1, 2, 4, 5, 6 }, PhotoBrowse.Apply(Library, new BrowseFilter(Date: DatePreset.ThisYear), Now).Select(p => p.Id).OrderBy(i => i));
        Assert.Equal(new long[] { 3 }, PhotoBrowse.Apply(Library, new BrowseFilter(Date: DatePreset.Older), Now).Select(p => p.Id).OrderBy(i => i));
        Assert.Equal(new long[] { 3, 4 }, PhotoBrowse.Apply(Library, new BrowseFilter(Size: SizeBand.Small), Now).Select(p => p.Id).OrderBy(i => i));
        Assert.Equal(new long[] { 1, 5, 6 }, PhotoBrowse.Apply(Library, new BrowseFilter(Size: SizeBand.Medium), Now).Select(p => p.Id).OrderBy(i => i));
        Assert.Equal(new long[] { 2 }, PhotoBrowse.Apply(Library, new BrowseFilter(Size: SizeBand.Large), Now).Select(p => p.Id));    // 6.5 MB only; 2 MB is "medium"
        Assert.Equal(new long[] { 5 }, PhotoBrowse.Apply(Library, new BrowseFilter(Name: "CAFE"), Now).Select(p => p.Id));              // no accents, any case
        Assert.Equal(new long[] { 4 }, PhotoBrowse.Apply(Library, new BrowseFilter(Name: "shot 1"), Now).Select(p => p.Id));            // every word must be in the name
    }

    [Fact]
    public void Counts_per_filter_ignore_that_filters_own_choice()
    {
        var none = PhotoBrowse.Counts(Library, new BrowseFilter(), Now);
        Assert.Equal(6, none.Total); Assert.Equal(1, none.People); Assert.Equal(2, none.Pets);
        Assert.Equal(2, none.Kinds["Pets and animals"]); Assert.Equal(2, none.Kinds["Landscapes"]);
        // with a kind chosen, the other kinds still show how many they would give (counted without the kind choice)
        var pets = PhotoBrowse.Counts(Library, new BrowseFilter(Kind: "Pets and animals"), Now);
        Assert.Equal(2, pets.Total); Assert.Equal(2, pets.Kinds["Pets and animals"]); Assert.Equal(2, pets.Kinds["Landscapes"]);
        // other filters do narrow every count
        var screens = PhotoBrowse.Counts(Library, new BrowseFilter(Folder: @"C:\Pics\Screens"), Now);
        Assert.Equal(2, screens.Total); Assert.False(screens.Kinds.ContainsKey("People")); Assert.Equal(0, screens.Pets);
        // people/pet counts ignore their own switch
        var hp = PhotoBrowse.Counts(Library, new BrowseFilter(HasPeople: true), Now);
        Assert.Equal(1, hp.Total); Assert.Equal(1, hp.People); Assert.Equal(0, hp.Pets);
    }

    [Fact]
    public void Folders_are_grouped_biggest_first_with_short_names()
    {
        var f = PhotoBrowse.Folders(Library);
        Assert.Equal(@"C:\Pics\Holiday", f[0].Path); Assert.Equal(2, f[0].Count); Assert.Equal(@"...\Pics\Holiday", f[0].Display);
        Assert.Equal(4, f.Count);
        Assert.Equal(@"...\Holiday\Sub", PhotoBrowse.ShortFolder(@"C:\Pics\Holiday\Sub"));
        Assert.Equal(@"C:\Photos", PhotoBrowse.ShortFolder(@"C:\Photos"));
    }

    [Fact]
    public void Sorting_by_date_name_size_and_relevance_is_stable()
    {
        Assert.Equal(new long[] { 4, 1, 6, 2, 5, 3 }, PhotoBrowse.Sort(Library, PhotoSort.Newest).Select(p => p.Id));
        Assert.Equal(new long[] { 3, 5, 2, 6, 1, 4 }, PhotoBrowse.Sort(Library, PhotoSort.Oldest).Select(p => p.Id));
        Assert.Equal("beach_dog.jpg", Path.GetFileName(PhotoBrowse.Sort(Library, PhotoSort.Name).First().Path));
        Assert.Equal(2, PhotoBrowse.Sort(Library, PhotoSort.Largest).First().Id);
        Assert.Equal(4, PhotoBrowse.Sort(Library, PhotoSort.Smallest).First().Id);
        var rel = new Dictionary<long, float> { [3] = 0.30f, [1] = 0.25f, [6] = 0.28f };
        Assert.Equal(new long[] { 3, 6, 1 }, PhotoBrowse.Sort(Library, PhotoSort.Relevance, rel).Take(3).Select(p => p.Id));
        Assert.Equal(6, PhotoBrowse.Sort(Library, PhotoSort.Relevance, null).Count);                       // no scores: falls back to newest, nothing lost
    }

    [Theory]
    [InlineData(0.95f, SimilarityBand.Very, "Very similar")]
    [InlineData(0.80f, SimilarityBand.Very, "Very similar")]
    [InlineData(0.70f, SimilarityBand.Similar, "Similar")]
    [InlineData(0.65f, SimilarityBand.Similar, "Similar")]
    [InlineData(0.58f, SimilarityBand.Loose, "Loosely similar")]
    public void Look_alike_scores_become_words_never_percentages(float cosine, SimilarityBand band, string words)
    {
        Assert.Equal(band, PhotoBrowse.Similarity(cosine));
        Assert.Equal(words, PhotoBrowse.Words(band));
        Assert.DoesNotContain("%", words); Assert.DoesNotContain("uplicate", words);
    }

    [Fact]
    public void Search_relevance_is_described_relative_to_the_best_guess()
    {
        Assert.Equal(RelevanceBand.Strong, PhotoBrowse.Relevance(0.30f, 0.30f));
        Assert.Equal(RelevanceBand.Strong, PhotoBrowse.Relevance(0.29f, 0.30f));
        Assert.Equal(RelevanceBand.Possible, PhotoBrowse.Relevance(0.27f, 0.30f));
        Assert.Equal(RelevanceBand.Weak, PhotoBrowse.Relevance(0.15f, 0.30f));
        Assert.Equal("Best guess", PhotoBrowse.Words(RelevanceBand.Strong));
        Assert.DoesNotContain("exact", PhotoBrowse.Words(RelevanceBand.Strong).ToLowerInvariant());
    }

    [Fact]
    public void Search_keeps_the_best_guesses_and_cuts_the_long_tail()
    {
        Assert.Equal(0, PhotoBrowse.KeepCount(Array.Empty<float>()));
        // 160 photos, scores like a real query: a few good fits, then a long flat tail
        var scores = Enumerable.Range(0, 160).Select(i => 0.12f - i * 0.0011f).ToList();
        int n = PhotoBrowse.KeepCount(scores);
        Assert.InRange(n, 12, 80); Assert.True(n < 160);
        Assert.Equal(5, PhotoBrowse.KeepCount(new List<float> { 0.1f, 0.09f, 0.08f, 0.07f, 0.06f }));                      // fewer than the minimum: all kept
        Assert.Equal(12, PhotoBrowse.KeepCount(Enumerable.Range(0, 100).Select(i => i == 0 ? 0.2f : 0.01f).ToList()));         // one clear winner: still a dozen so the page is never bare
        var flat = Enumerable.Repeat(0.05f, 50).ToList();
        Assert.Equal(50, PhotoBrowse.KeepCount(flat));                                                                       // nothing stands out: nothing is cut
    }

    [Fact]
    public void Query_text_is_cleaned_and_short_queries_are_not_searched()
    {
        Assert.Equal("a dog on a beach", PhotoBrowse.NormalizeQuery("  a   dog\ton a  beach \n"));
        Assert.Equal("", PhotoBrowse.NormalizeQuery(null));
        Assert.False(PhotoBrowse.IsSearchable(" a ")); Assert.False(PhotoBrowse.IsSearchable("   ")); Assert.True(PhotoBrowse.IsSearchable("dog"));
        Assert.Equal("cafe creme", PhotoBrowse.Fold("  Café   Crème "));
    }

    [Fact]
    public void Label_search_matches_names_of_albums_and_labels()
    {
        var all = new List<CollectionItem>
        {
            new(1, "Holiday 2026", "album", 12), new(2, "Anna", "person", 5), new(3, "Anna's birthday", "album", 30), new(4, "Édouard", "person", 2), new(5, "Beach holiday", "album", 8), new(6, "Rex (dog)", "person", 4),
        };
        Assert.Equal(new long[] { 1, 5 }, PhotoBrowse.MatchCollections(all, "holiday").Select(c => c.Id).OrderBy(i => i));
        Assert.Equal(1, PhotoBrowse.MatchCollections(all, "holiday").First().Id);                                  // names that start with the text come first
        Assert.Equal(new long[] { 2, 3 }, PhotoBrowse.MatchCollections(all, "ANNA").Select(c => c.Id));
        Assert.Equal(new long[] { 3 }, PhotoBrowse.MatchCollections(all, "anna birthday").Select(c => c.Id));
        Assert.Equal(new long[] { 4 }, PhotoBrowse.MatchCollections(all, "edouard").Select(c => c.Id));              // accents ignored
        Assert.Equal(new long[] { 2, 4, 6 }, PhotoBrowse.MatchCollections(all, "", "person").Select(c => c.Id).OrderBy(i => i));
        Assert.Equal(new long[] { 2 }, PhotoBrowse.MatchCollections(all, "anna", "person").Select(c => c.Id));
        Assert.Empty(PhotoBrowse.MatchCollections(all, "zzz"));
        Assert.Equal(6, PhotoBrowse.MatchCollections(all, "  ").Count);
    }

    [Fact]
    public void Grid_arithmetic_fits_tiles_and_chunks_rows()
    {
        Assert.Equal(1, PhotoBrowse.PerRow(0, 150)); Assert.Equal(6, PhotoBrowse.PerRow(960, 150, 8)); Assert.Equal(1, PhotoBrowse.PerRow(100, 150));
        var rows = PhotoBrowse.Chunk(Enumerable.Range(1, 7).ToList(), 3);
        Assert.Equal(3, rows.Count); Assert.Equal(new[] { 7 }, rows[2]); Assert.Empty(PhotoBrowse.Chunk(new List<int>(), 4)); Assert.Single(PhotoBrowse.Chunk(new List<int> { 1 }, 0));
    }

    [Fact]
    public void Wording_comes_from_the_model_catalogue_not_from_old_names()
    {
        var text = PhotoBrowse.ModelFor(ModelRole.TextSearch)!;
        Assert.Equal("SigLIP 2 base", PhotoBrowse.ShortName(text));
        Assert.Equal("about " + Math.Round(text.TotalBytes / 1048576.0) + " MB", PhotoBrowse.SizeText(text));
        Assert.Equal("DINOv2 Small", PhotoBrowse.ShortName(PhotoBrowse.ModelFor(ModelRole.SimilarPhotos)!));
        Assert.Equal("YOLOX-M", PhotoBrowse.ShortName(PhotoBrowse.ModelFor(ModelRole.Objects)!));
        Assert.Equal("YuNet", PhotoBrowse.ShortName(PhotoBrowse.ModelFor(ModelRole.Faces)!));
        Assert.StartsWith("0.", PhotoBrowse.SizeText(PhotoBrowse.ModelFor(ModelRole.Faces)!));
        foreach (var r in new[] { ModelRole.SimilarPhotos, ModelRole.TextSearch, ModelRole.Objects, ModelRole.Faces })
        {
            var hint = PhotoBrowse.InstallHint(r);
            Assert.Contains(PhotoBrowse.ShortName(PhotoBrowse.ModelFor(r)!), hint); Assert.Contains("MB", hint);
            Assert.DoesNotContain("CLIP", hint); Assert.DoesNotContain("150 MB", hint);
        }
    }

    [Fact]
    public void Readiness_explains_the_first_missing_thing()
    {
        Assert.Equal(Readiness.NoFolders, PhotoBrowse.ReadinessFor(0, 0, true, 0));
        Assert.Equal(Readiness.NothingListed, PhotoBrowse.ReadinessFor(2, 0, true, 0));
        Assert.Equal(Readiness.ModelMissing, PhotoBrowse.ReadinessFor(2, 50, false, 0));
        Assert.Equal(Readiness.NotAnalysed, PhotoBrowse.ReadinessFor(2, 50, true, 0));
        Assert.Equal(Readiness.Ready, PhotoBrowse.ReadinessFor(2, 50, true, 12));
    }

    [Fact]
    public void Index_tracker_shows_phases_unknown_listing_and_never_full_before_done()
    {
        var t = new IndexTracker(new[] { "Similar photos", "Search by description" });
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        t.Update(new IndexProgress(IndexTracker.Listing, 0, 0, null), t0);
        Assert.Null(t.Overall); Assert.Equal(StageState.Running, t.StateOf(IndexTracker.Listing)); Assert.Equal(StageState.Waiting, t.StateOf("Similar photos")); Assert.False(t.StageKnown);
        t.Update(new IndexProgress("Similar photos", 0, 200, null, 1, 2), t0);
        Assert.Equal(0.0, t.Overall); Assert.Equal(StageState.Done, t.StateOf(IndexTracker.Listing)); Assert.True(t.StageKnown); Assert.Null(t.Eta);
        t.Update(new IndexProgress("Similar photos", 100, 200, "x.jpg", 1, 2), t0.AddSeconds(10));
        Assert.Equal(0.25, t.Overall!.Value, 3); Assert.Equal(10.0, t.Rate!.Value, 3); Assert.Equal(10.0, t.Eta!.Value.TotalSeconds, 3);
        t.Update(new IndexProgress("Search by description", 200, 200, "y.jpg", 2, 2), t0.AddSeconds(30));
        Assert.True(t.Overall < 1.0); Assert.Equal(0.99, t.Overall!.Value, 3);                                    // all of the last step done, run not finished yet: capped
        Assert.Equal(StageState.Done, t.StateOf("Similar photos"));
        t.Update(new IndexProgress("Done", 200, 200, null, 2, 2), t0.AddSeconds(31));
        Assert.True(t.Finished); Assert.Equal(1.0, t.Overall);
    }
}
