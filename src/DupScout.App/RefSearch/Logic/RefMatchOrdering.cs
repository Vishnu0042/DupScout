using DupScout.Core.Search;

namespace DupScout.App.RefSearch.Logic;

public enum RefSortKey { Quality, Size, Name, Location, Type, Modified }

public sealed record RefSortOption(string Label, RefSortKey Key, bool DefaultDescending);

/// <summary>Sorting, grouping and filtering of reference-search matches. Pure (no WPF), unit-tested.</summary>
public static class RefMatchOrdering
{
    public static readonly IReadOnlyList<RefSortOption> SortOptions = new[]
    {
        new RefSortOption("Match quality", RefSortKey.Quality, false),
        new RefSortOption("File size", RefSortKey.Size, true),
        new RefSortOption("File name", RefSortKey.Name, false),
        new RefSortOption("Location (folder)", RefSortKey.Location, false),
        new RefSortOption("File type", RefSortKey.Type, false),
        new RefSortOption("Date modified", RefSortKey.Modified, true),
    };

    public static readonly MatchClass[] AllClasses =
        { MatchClass.ExactBinary, MatchClass.ContentEquivalent, MatchClass.HighlySimilar, MatchClass.PartialContent, MatchClass.NeedsVerification };

    /// <summary>
    /// Groups always stay in class order (strongest first). Inside a class, "descending" flips the natural order of the key:
    /// Quality ascending = best score first; Size ascending = smallest first; Name/Location/Type = A to Z; Modified ascending = oldest first.
    /// </summary>
    public static IComparer<RefMatch> Comparer(RefSortKey key, bool descending) => new MatchComparer(key, descending);

    private sealed class MatchComparer : IComparer<RefMatch>
    {
        private readonly RefSortKey _key; private readonly bool _desc;
        public MatchComparer(RefSortKey key, bool desc) { _key = key; _desc = desc; }

        public int Compare(RefMatch? a, RefMatch? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a is null) return 1;
            if (b is null) return -1;
            int c = ((int)a.Class).CompareTo((int)b.Class);
            if (c != 0) return c;
            c = _key switch
            {
                RefSortKey.Quality => -ScoreOrder(a).CompareTo(ScoreOrder(b)),            // higher score first when "ascending"
                RefSortKey.Size => a.File.Size.CompareTo(b.File.Size),
                RefSortKey.Name => string.Compare(a.File.Name, b.File.Name, StringComparison.CurrentCultureIgnoreCase),
                RefSortKey.Location => string.Compare(a.File.Folder, b.File.Folder, StringComparison.CurrentCultureIgnoreCase),
                RefSortKey.Type => string.Compare(a.File.Extension, b.File.Extension, StringComparison.OrdinalIgnoreCase),
                RefSortKey.Modified => a.File.ModifiedUtc.CompareTo(b.File.ModifiedUtc),
                _ => 0
            };
            if (_desc) c = -c;
            if (c != 0) return c;
            c = string.Compare(a.File.Name, b.File.Name, StringComparison.CurrentCultureIgnoreCase);
            return c != 0 ? c : string.Compare(a.File.Path, b.File.Path, StringComparison.OrdinalIgnoreCase);
        }

        // matches without a score (exact copies) rank as the best of their class
        private static double ScoreOrder(RefMatch m) => m.Score ?? double.MaxValue;
    }

    /// <summary>True when the match passes the class chips and the free-text search (name, folder, format, relation).</summary>
    public static bool Passes(RefMatch m, ISet<MatchClass>? visibleClasses, string? text)
    {
        if (visibleClasses != null && !visibleClasses.Contains(m.Class)) return false;
        if (string.IsNullOrWhiteSpace(text)) return true;
        foreach (var term in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            bool hit = m.File.Path.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                || m.Relation.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                || m.File.Extension.Contains(term.TrimStart('.'), StringComparison.OrdinalIgnoreCase) && term.TrimStart('.').Length > 0
                || (m.File.Meta?.Format?.Contains(term, StringComparison.CurrentCultureIgnoreCase) ?? false);
            if (!hit) return false;
        }
        return true;
    }

    public static Dictionary<MatchClass, int> CountByClass(IEnumerable<RefMatch> matches)
    {
        var d = AllClasses.ToDictionary(c => c, _ => 0);
        foreach (var m in matches) d[m.Class]++;
        return d;
    }

    /// <summary>Filtered, sorted matches under class headers; empty classes are omitted.</summary>
    public static List<(MatchClass Class, List<RefMatch> Items)> Group(IEnumerable<RefMatch> matches, RefSortKey key, bool descending,
        ISet<MatchClass>? visibleClasses = null, string? text = null)
    {
        var cmp = Comparer(key, descending);
        return matches.Where(m => Passes(m, visibleClasses, text)).OrderBy(m => m, cmp).GroupBy(m => m.Class)
            .OrderBy(g => (int)g.Key).Select(g => (g.Key, g.ToList())).ToList();
    }
}
