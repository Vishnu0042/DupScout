namespace DupScout.App.Quarantine.Logic;

public enum ReviewState { InFolder, Restored, Missing, NotMoved }
public enum ReviewFilter { InFolder, Restored, Problems, All }
public enum ReviewSort { Newest, Oldest, Largest, Name }

/// <summary>The plain data the Review folder list sorts and filters on (no WPF, no file system).</summary>
public sealed record ReviewEntry(string Name, string OriginalPath, long Size, DateTime MovedUtc, ReviewState State, long BatchId);

/// <summary>Pure rules of the Review folder page: how a journal row becomes a state, what a filter shows, how the list is ordered.</summary>
public static class ReviewLogic
{
    /// <summary>Journal state + whether the file is still in the review folder, as the user should see it.</summary>
    public static ReviewState StateOf(string journalState, bool reviewFileExists) => journalState switch
    {
        "Moved" => reviewFileExists ? ReviewState.InFolder : ReviewState.Missing,
        "Restored" => ReviewState.Restored,
        _ => ReviewState.NotMoved,     // Failed, Pending, RestoreFailed...: the file never left (or the move did not finish)
    };

    public static string StateText(ReviewState s) => s switch
    {
        ReviewState.InFolder => "In the review folder",
        ReviewState.Restored => "Put back",
        ReviewState.Missing => "Removed from the folder",
        _ => "Not moved",
    };

    public static bool Passes(ReviewEntry e, ReviewFilter filter, string? query)
    {
        bool stateOk = filter switch
        {
            ReviewFilter.InFolder => e.State is ReviewState.InFolder,
            ReviewFilter.Restored => e.State is ReviewState.Restored,
            ReviewFilter.Problems => e.State is ReviewState.Missing or ReviewState.NotMoved,
            _ => true,
        };
        if (!stateOk) return false;
        if (string.IsNullOrWhiteSpace(query)) return true;
        foreach (var term in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!e.Name.Contains(term, StringComparison.OrdinalIgnoreCase) && !e.OriginalPath.Contains(term, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>Order within a batch. Batches themselves are always newest first.</summary>
    public static IComparer<ReviewEntry> Comparer(ReviewSort sort) => Comparer<ReviewEntry>.Create((a, b) =>
    {
        int c = sort switch
        {
            ReviewSort.Oldest => a.MovedUtc.CompareTo(b.MovedUtc),
            ReviewSort.Largest => b.Size.CompareTo(a.Size),
            ReviewSort.Name => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase),
            _ => b.MovedUtc.CompareTo(a.MovedUtc),
        };
        return c != 0 ? c : string.Compare(a.OriginalPath, b.OriginalPath, StringComparison.OrdinalIgnoreCase);
    });

    public static string BatchTitle(string? label, long id)
    {
        if (string.IsNullOrWhiteSpace(label)) return $"Move #{id}";
        var t = label.Trim();
        return t.Length > 90 ? t[..87] + "..." : t;
    }

    public static string Plural(long n, string one, string many) => n == 1 ? $"{n:N0} {one}" : $"{n:N0} {many}";
}
