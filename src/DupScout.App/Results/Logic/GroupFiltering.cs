using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.App.Results.Logic;

public enum GroupSortKey { Recoverable, FileCount, Name, BestScore }

/// <summary>Everything the toolbar of a category page can restrict or reorder. Pure data: <see cref="GroupFiltering.Apply"/> does the work.</summary>
public sealed class GroupFilterState
{
    public string Search { get; set; } = "";
    public string Folder { get; set; } = "";
    public FileCategory? FileType { get; set; }
    public RelationClass? Relation { get; set; }
    public long MinRecoverableBytes { get; set; }
    public GroupSortKey Sort { get; set; } = GroupSortKey.Recoverable;
    public bool Descending { get; set; } = true;

    public bool NeedsPathLookup => !string.IsNullOrWhiteSpace(Search) || !string.IsNullOrWhiteSpace(Folder);
    public bool HasFilters => NeedsPathLookup || FileType != null || Relation != null || MinRecoverableBytes > 0;

    public GroupFilterState Clone() => (GroupFilterState)MemberwiseClone();

    public static bool DefaultDescending(GroupSortKey k) => k != GroupSortKey.Name;

    public static string SortLabel(GroupSortKey k) => k switch
    {
        GroupSortKey.Recoverable => "Recoverable size", GroupSortKey.FileCount => "Number of files",
        GroupSortKey.Name => "Name", _ => "Best match score",
    };
}

/// <summary>Pure filtering and sorting over the lightweight group summaries (works on 20,000+ groups in a few milliseconds).</summary>
public static class GroupFiltering
{
    /// <summary>
    /// <paramref name="pathMatches"/>: ids of groups with a member whose path contains the search/folder text (the database answers that;
    /// null = no path filter active). Search also matches the group title (keeper name) without the database.
    /// </summary>
    public static List<GroupSummary> Apply(IEnumerable<GroupSummary> source, ResultCategory category, GroupFilterState f,
        HashSet<long>? pathMatches = null)
    {
        var search = f.Search.Trim();
        var seq = source.Where(g => ResultCategories.Includes(category, g));
        if (f.MinRecoverableBytes > 0) seq = seq.Where(g => g.ReclaimableBytes >= f.MinRecoverableBytes);
        if (f.FileType != null) seq = seq.Where(g => g.Category == f.FileType);
        if (f.Relation != null)
        {
            var rel = f.Relation.Value;
            seq = seq.Where(g => RelationInfo.SummaryMatches(g.Summary, rel));
        }
        if (search.Length > 0)
            seq = seq.Where(g => g.Title.Contains(search, StringComparison.OrdinalIgnoreCase) || (pathMatches?.Contains(g.Id) ?? false));
        if (!string.IsNullOrWhiteSpace(f.Folder))
            seq = seq.Where(g => pathMatches?.Contains(g.Id) ?? false);
        return Sort(seq, f.Sort, f.Descending);
    }

    public static List<GroupSummary> Sort(IEnumerable<GroupSummary> seq, GroupSortKey key, bool descending)
    {
        IOrderedEnumerable<GroupSummary> o = key switch
        {
            GroupSortKey.FileCount => descending ? seq.OrderByDescending(g => g.MemberCount) : seq.OrderBy(g => g.MemberCount),
            GroupSortKey.Name => descending ? seq.OrderByDescending(g => g.Title, StringComparer.OrdinalIgnoreCase) : seq.OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase),
            GroupSortKey.BestScore => descending ? seq.OrderByDescending(g => g.BestScore ?? -1) : seq.OrderBy(g => g.BestScore ?? double.MaxValue),
            _ => descending ? seq.OrderByDescending(g => g.ReclaimableBytes) : seq.OrderBy(g => g.ReclaimableBytes),
        };
        return o.ThenBy(g => g.Id).ToList();
    }

    public static readonly (string Label, long Bytes)[] SizeSteps =
    {
        ("Any size", 0), ("1 MB or more", 1L << 20), ("10 MB or more", 10L << 20), ("100 MB or more", 100L << 20), ("1 GB or more", 1L << 30),
    };
}
