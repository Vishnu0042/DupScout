using DupScout.App.Photos.Logic;
using DupScout.Core.Ai;

namespace DupScout.Tests.Ui;

/// <summary>The Photos page's technical-quality filter: only photos that were measured and carry the chosen flag match; unmeasured photos never match a quality filter.</summary>
public class PhotoQualityBrowseTests
{
    static PhotoInfo P(long id, params string[]? tech) => new(id, $@"C:\Pics\{id}.jpg", 1000, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 640, 480, Array.Empty<string>(), 0, 0, 0, tech);
    static readonly DateTime Now = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_quality_filter_matches_only_measured_photos_with_that_flag()
    {
        var all = new[] { P(1, "Blurry"), P(2), P(3, "Too dark", "Blurry"), P(4, (string[]?)null), P(5, "Over-exposed") };
        Assert.Equal(new long[] { 1, 3 }, PhotoBrowse.Apply(all, new BrowseFilter(Technical: "Blurry"), Now).Select(p => p.Id));
        Assert.Equal(new long[] { 3 }, PhotoBrowse.Apply(all, new BrowseFilter(Technical: "too dark"), Now).Select(p => p.Id));      // case-insensitive
        Assert.Equal(new long[] { 5 }, PhotoBrowse.Apply(all, new BrowseFilter(Technical: "Over-exposed"), Now).Select(p => p.Id));
        Assert.Equal(5, PhotoBrowse.Apply(all, new BrowseFilter(), Now).Count);                                                      // no filter: everything, measured or not
        Assert.False(new BrowseFilter(Technical: "Blurry").IsEmpty);
        Assert.Empty(PhotoBrowse.Apply(new[] { P(4, (string[]?)null) }, new BrowseFilter(Technical: "Blurry"), Now));              // never measured: never listed as blurry
    }
}
