using DupScout.App.Results.Logic;
using DupScout.App.Services;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.App.Shell;

/// <summary>One kind of result of a scan, as shown on Home and on the finished-scan page. <see cref="Key"/> goes to <see cref="Navigation.OpenResults"/>.</summary>
public sealed record CategoryTile(string Key, string Title, string Glyph, string Description, int Groups, int Files, long ReclaimBytes)
{
    public string CountText => Groups.ToString("N0");
    public string Detail => Groups == 0 ? "Nothing to review" : $"{Fmt.Bytes(ReclaimBytes)} to recover";
    public string FilesText => Groups == 0 ? "" : $"{Files:N0} files in {Groups:N0} group{(Groups == 1 ? "" : "s")}";
    public string AutomationName => Groups == 0 ? $"{Title}: nothing found." : $"{Title}: {Groups} groups, {Fmt.Bytes(ReclaimBytes)} to recover. Open.";
}

/// <summary>Counts result groups of a scan per friendly category (one pass over the lightweight group summaries; never loads members).</summary>
public static class ResultsBreakdown
{
    public static List<CategoryTile> Load(long scanId)
    {
        var list = new List<GroupSummary>();
        if (scanId <= 0) return Tiles(list);
        var svc = AppState.Services;
        var q = new GroupQuery { ScanId = scanId, Take = 5000, Sort = GroupSort.Reclaimable, Descending = true };
        while (true)
        {
            var page = svc.Store.QueryGroups(q);
            list.AddRange(page);
            if (page.Count < q.Take) break;
            q.Skip += page.Count;
        }
        return Tiles(list);
    }

    /// <summary>Precedence: a group that needs a human judgement is a "possible match" whatever its kind; the rest go by kind.</summary>
    public static List<CategoryTile> Tiles(IReadOnlyList<GroupSummary> all)
    {
        CategoryTile T(string key, string title, string glyph, string desc, Func<GroupSummary, bool> pick)
        {
            var s = all.Where(pick).ToList();
            return new CategoryTile(key, title, glyph, desc, s.Count, s.Sum(g => g.MemberCount), s.Sum(g => g.ReclaimableBytes));
        }
        return new List<CategoryTile>
        {
            T("exact", "Exact duplicates", "", "Identical files, confirmed byte for byte", g => ResultCategories.Primary(g) == ResultCategory.Exact),
            T("modified", "Modified copies", "", "Photos that were resized, edited or re-saved", g => ResultCategories.Primary(g) == ResultCategory.Modified),
            T("possible", "Possible matches", "", "Look-alikes that need your judgement", g => ResultCategories.Primary(g) == ResultCategory.Possible),
            T("documents", "Similar documents", "", "Documents with largely the same text", g => ResultCategories.Primary(g) == ResultCategory.Documents),
            T("videos", "Similar videos", "", "Same footage, different files", g => ResultCategories.Primary(g) == ResultCategory.Videos),
            T("audio", "Similar music", "", "Recordings that sound alike", g => ResultCategories.Primary(g) == ResultCategory.Audio),
            T("allfiles", "Other files", ResultCategories.Glyph(ResultCategory.Other), "Exact copies of archives and other file types", g => ResultCategories.Primary(g) == ResultCategory.Other),
        };
    }
}
