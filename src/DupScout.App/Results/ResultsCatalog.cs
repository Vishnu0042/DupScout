using DupScout.App.Results.Logic;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.App.Results;

/// <summary>
/// All lightweight group summaries of one scan, loaded once (about 100 bytes per group, so 20,000 groups are a few MB) and filtered in memory.
/// The detail of a group (its files) is only read when a row needs it.
/// </summary>
public sealed class ResultsCatalog
{
    public long ScanId { get; }
    public IReadOnlyList<GroupSummary> All { get; }
    public IReadOnlyList<CategoryStat> Stats { get; }
    public ScanRow? Scan { get; }
    public ScanReport? Report { get; }

    public ResultsCatalog(long scanId, IReadOnlyList<GroupSummary> all, ScanRow? scan, ScanReport? report)
    {
        ScanId = scanId; All = all; Scan = scan; Report = report;
        Stats = ResultCategories.Summarise(all);
    }

    public CategoryStat Stat(ResultCategory c) => Stats[(int)c];
    public long TotalReclaim => Stats.Sum(s => s.ReclaimBytes);
    public int TotalGroups => Stats.Sum(s => s.Groups);
    public int TotalFiles => Stats.Sum(s => s.Files);

    public static async Task<ResultsCatalog> LoadAsync(long scanId, CancellationToken ct)
    {
        var svc = AppState.Services ?? throw new InvalidOperationException("The app is not ready.");
        return await Task.Run(() =>
        {
            var list = new List<GroupSummary>();
            var q = new GroupQuery { ScanId = scanId, Take = 5000, Sort = GroupSort.Reclaimable, Descending = true };
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = svc.Store.QueryGroups(q);
                list.AddRange(page);
                if (page.Count < q.Take) break;
                q.Skip += page.Count;
            }
            var scan = svc.Store.ListScans().FirstOrDefault(s => s.Id == scanId);
            ScanReport? rep = null;
            try { rep = svc.Store.GetScanReport(scanId); } catch { }
            return new ResultsCatalog(scanId, list, scan, rep);
        }, ct);
    }

    /// <summary>Ids of groups that have a member whose path contains <paramref name="text"/> (answered by the database; paged so it stays cheap).</summary>
    public static Task<HashSet<long>> PathMatchesAsync(long scanId, string text, CancellationToken ct) =>
        Task.Run(() =>
        {
            var svc = AppState.Services; var ids = new HashSet<long>();
            var q = new GroupQuery { ScanId = scanId, Take = 5000, Search = text, Sort = GroupSort.Reclaimable };
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = svc.Store.QueryGroups(q);
                foreach (var g in page) ids.Add(g.Id);
                if (page.Count < q.Take) break;
                q.Skip += page.Count;
            }
            return ids;
        }, ct);
}
