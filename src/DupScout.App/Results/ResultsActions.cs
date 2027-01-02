using System.Diagnostics;
using System.IO;
using System.Windows;
using DupScout.App.Results.Logic;

namespace DupScout.App.Results;

/// <summary>Outcome of <see cref="ResultsActions.MoveToReview"/>. <see cref="Cancelled"/> = the user closed the summary without confirming (nothing changed).</summary>
public sealed record MoveOutcome(bool Cancelled, int Succeeded, int Failed, long? OpId, string? Error)
{
    public static MoveOutcome Nothing => new(true, 0, 0, null, null);
}

/// <summary>
/// The ONE place the Results UI changes files. It builds a RemovalPlan (last-copy rule, protected paths, changed-since-scan checks) and shows the RemovalPlanDialog: files are
/// MOVED to the review folder, never deleted, and every move can be undone. No other code in Results/ or Compare/ calls the quarantine service to move files.
/// </summary>
public static class ResultsActions
{
    /// <summary>
    /// Shows the review summary for <paramref name="files"/> and, only after the user confirms inside it, moves them to the review folder.
    /// <paramref name="label"/> is shown in history (for example "Exact duplicates: 12 files").
    /// </summary>
    public static async Task<MoveOutcome> MoveToReview(Window? owner, IReadOnlyList<SelectedFile> files, string label)
    {
        if (files.Count == 0) return MoveOutcome.Nothing;
        var svc = AppState.Services?.Quarantine;
        if (svc == null) return new MoveOutcome(true, 0, 0, null, "The review folder service is not available.");
        try
        {
            var store = AppState.Services.Store;
            // build the plan from the stored groups so the plan knows which copies REMAIN (a group's last copy is never removed) and what changed since the scan
            var groups = await Task.Run(() =>
                files.GroupBy(f => f.GroupId).Select(g =>
                {
                    var dg = g.Key > 0 ? store.LoadGroup(g.Key) : null;
                    var paths = g.Select(f => f.Path).ToList();
                    return dg != null ? DupScout.Core.Quarantine.RemovalGroup.FromGroup(dg, paths)
                                      : new DupScout.Core.Quarantine.RemovalGroup(System.IO.Path.GetFileName(paths[0]),
                                            paths.Select(pa => DupScout.Core.Quarantine.RemovalMember.From(new DupScout.Core.Models.FileRecord { Path = pa, Size = g.First(x => x.Path == pa).Size }, true, g.First().Kind)).ToList());
                }).ToList());
            var scanId = AppState.CurrentScanId;
            var roots = scanId > 0 ? store.LoadScanOptions(scanId)?.Roots : null;
            var plan = await Task.Run(() => DupScout.Core.Quarantine.RemovalPlan.Build(AppState.Services.Quarantine, label, groups,
                new DupScout.Core.Quarantine.RemovalPlanOptions { ScannedRoots = roots }));
            var decision = DupScout.App.Controls.Removal.RemovalPlanDialog.Show(owner, plan);
            if (!decision.Confirmed || decision.Result == null) return MoveOutcome.Nothing;
            return new MoveOutcome(false, decision.Moved, decision.Failed, decision.OperationId, null);
        }
        catch (Exception ex) { return new MoveOutcome(true, 0, 0, null, "Could not prepare the move: " + ex.Message); }
    }

    /// <summary>Puts the files of a previous move back where they were.</summary>
    public static async Task<(int Succeeded, int Failed, string? Message)> Undo(long opId)
    {
        var svc = AppState.Services?.Quarantine;
        if (svc == null) return (0, 0, "The review folder service is not available.");
        try
        {
            var r = await DupScout.App.Services.Dialogs.RestoreAsking(svc, opId);
            return (r.Succeeded, r.Failed, r.Messages.FirstOrDefault());
        }
        catch (Exception ex) { return (0, 0, ex.Message); }
    }

    /// <summary>Opens a file with its default program (explicit user click, for kinds DupScout cannot preview itself).</summary>
    public static bool OpenExternally(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (!DupScout.App.RefSearch.Logic.RefSearchRules.IsSafeToOpen(path)) return false;      // opening a program or script with the shell would RUN it; only known harmless types are handed over
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch { return false; }
    }
}
