using DupScout.App.Quarantine.Logic;
using DupScout.App.RefSearch.Logic;
using DupScout.Core.Models;

namespace DupScout.Tests.Engine;

/// <summary>Pure rules of the Review folder page and of the Find-copies selection.</summary>
public class QuarantinePageLogicTests
{
    private static ReviewEntry E(string name, long size, int minutesAgo, ReviewState state, long batch = 1, string folder = @"C:\Pics") =>
        new(name, Path.Combine(folder, name), size, new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(-minutesAgo), state, batch);

    [Theory]
    [InlineData("Moved", true, ReviewState.InFolder)]
    [InlineData("Moved", false, ReviewState.Missing)]
    [InlineData("Restored", true, ReviewState.Restored)]
    [InlineData("Restored", false, ReviewState.Restored)]
    [InlineData("Failed", true, ReviewState.NotMoved)]
    [InlineData("Pending", false, ReviewState.NotMoved)]
    public void Journal_state_maps_to_what_the_user_sees(string journal, bool exists, ReviewState expected) =>
        Assert.Equal(expected, ReviewLogic.StateOf(journal, exists));

    [Fact]
    public void Filters_and_search_combine()
    {
        var a = E("holiday.jpg", 10, 1, ReviewState.InFolder); var b = E("report.docx", 5, 2, ReviewState.Restored); var c = E("gone.jpg", 7, 3, ReviewState.Missing);
        Assert.True(ReviewLogic.Passes(a, ReviewFilter.InFolder, null));
        Assert.False(ReviewLogic.Passes(b, ReviewFilter.InFolder, null));
        Assert.True(ReviewLogic.Passes(b, ReviewFilter.Restored, ""));
        Assert.True(ReviewLogic.Passes(c, ReviewFilter.Problems, null));
        Assert.False(ReviewLogic.Passes(a, ReviewFilter.Problems, null));
        Assert.All(new[] { a, b, c }, x => Assert.True(ReviewLogic.Passes(x, ReviewFilter.All, null)));
        Assert.True(ReviewLogic.Passes(a, ReviewFilter.All, "HOLIDAY"));
        Assert.True(ReviewLogic.Passes(a, ReviewFilter.All, "pics jpg"));       // every term must match the name or the folder
        Assert.False(ReviewLogic.Passes(a, ReviewFilter.All, "pics docx"));
    }

    [Fact]
    public void Sort_orders_are_stable_and_deterministic()
    {
        var items = new[] { E("b.jpg", 5, 10, ReviewState.InFolder), E("a.jpg", 50, 5, ReviewState.InFolder), E("c.jpg", 20, 1, ReviewState.InFolder) };
        Assert.Equal(new[] { "c.jpg", "a.jpg", "b.jpg" }, items.OrderBy(x => x, ReviewLogic.Comparer(ReviewSort.Newest)).Select(x => x.Name));
        Assert.Equal(new[] { "b.jpg", "a.jpg", "c.jpg" }, items.OrderBy(x => x, ReviewLogic.Comparer(ReviewSort.Oldest)).Select(x => x.Name));
        Assert.Equal(new[] { "a.jpg", "c.jpg", "b.jpg" }, items.OrderBy(x => x, ReviewLogic.Comparer(ReviewSort.Largest)).Select(x => x.Name));
        Assert.Equal(new[] { "a.jpg", "b.jpg", "c.jpg" }, items.OrderBy(x => x, ReviewLogic.Comparer(ReviewSort.Name)).Select(x => x.Name));
    }

    [Fact]
    public void Wording_never_suggests_deleting()
    {
        foreach (var s in Enum.GetValues<ReviewState>()) Assert.DoesNotContain("delet", ReviewLogic.StateText(s), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Move #7", ReviewLogic.BatchTitle(null, 7));
        Assert.True(ReviewLogic.BatchTitle(new string('x', 300), 1).Length <= 90);
    }

    [Fact]
    public void Ref_selection_tracks_count_and_bytes_and_starts_empty()
    {
        var s = new RefSelection(); int changed = 0; s.Changed += () => changed++;
        Assert.Equal(0, s.Count);
        Assert.True(s.Add(new RefSelected(@"C:\a.jpg", GroupKind.Exact, 100)));
        Assert.False(s.Add(new RefSelected(@"C:\A.JPG", GroupKind.Exact, 100)));      // same path, any case
        s.Add(new RefSelected(@"C:\b.jpg", GroupKind.SimilarImage, 50));
        Assert.Equal(150, s.TotalBytes); Assert.Equal(2, s.Count);
        s.Remove(@"C:\a.jpg"); Assert.Equal(50, s.TotalBytes);
        s.RemoveRange(new[] { @"C:\b.jpg", @"C:\none.jpg" }); Assert.Equal(0, s.Count); Assert.Equal(0, s.TotalBytes);
        Assert.True(changed >= 3);
    }
}
