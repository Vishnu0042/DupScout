using System.ComponentModel;
using System.IO;
using System.Windows;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Analysis;
using DupScout.Core.Scanning;

namespace DupScout.App.Controls.Removal;

/// <summary>What the user decided in <see cref="RemovalPlanDialog"/>.</summary>
/// <param name="Plan">The plan that was shown.</param>
/// <param name="Confirmed">True only when the user pressed the explicit "Move N files to the review folder" button.</param>
/// <param name="Result">Set when the move ran (even if some files failed): per-file outcomes are in <c>Result.Files</c>. Null when nothing ran.</param>
public sealed record RemovalDecision(RemovalPlan Plan, bool Confirmed, OpResult? Result)
{
    public int Moved => Result?.Succeeded ?? 0;
    public int Failed => Result?.Failed ?? 0;
    /// <summary>Id of the move in the review folder history: pass it to QuarantineService.Restore to undo.</summary>
    public long? OperationId => Result?.OpId;
    /// <summary>Paths that are now in the review folder.</summary>
    public IEnumerable<string> MovedPaths => Result?.Files.Where(f => f.Kind == OutcomeKind.Moved).Select(f => f.Path) ?? Enumerable.Empty<string>();
    public string Summary => Result == null ? "Nothing was moved."
        : Failed == 0 ? $"Moved {Moved:N0} file{(Moved == 1 ? "" : "s")} to the review folder. Nothing was deleted."
        : Moved == 0 ? $"No file was moved ({Failed:N0} could not be moved). Your files are untouched."
        : $"Moved {Moved:N0} file{(Moved == 1 ? "" : "s")}; {Failed:N0} could not be moved and stayed where they were.";
}

public static class RemovalFormat
{
    public static string Bytes(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" }; double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return (i == 0 ? $"{v:N0}" : v >= 100 ? $"{v:N0}" : $"{v:N1}") + " " + u[i];
    }
    public static string Plural(long n, string one, string many) => n == 1 ? $"{n:N0} {one}" : $"{n:N0} {many}";
}

public sealed record KeptVm(string Path, string Name, FileCategory Category, string Automation, string Note, bool HasNote);
public sealed record MoveVm(string Path, string Name, FileCategory Category, string SizeText, string Reason, string WarningText, bool HasWarning, string Automation);
public sealed record GroupVm(string Title, string Summary, IReadOnlyList<KeptVm> Kept, IReadOnlyList<MoveVm> Items);
public sealed record OutcomeVm(string Path, string Name, string Headline, string Guidance);

/// <summary>
/// The one dialog every removal goes through ("Move N files to the review folder"). Shows what moves, what stays, what is refused and why,
/// the space freed and warnings; Cancel is the default button (Enter and Esc never move anything); the destructive-looking button is
/// never focused. After the explicit click it runs QuarantineService.Execute (each file re-checked, hashed before and after) and reports
/// per-file outcomes with recovery guidance. Usage: <c>var d = RemovalPlanDialog.Show(owner, plan);</c>
/// </summary>
public partial class RemovalPlanDialog : Window
{
    private readonly RemovalPlan _plan;
    private CancellationTokenSource? _cts;
    private bool _running, _confirmed;

    public OpResult? Result { get; private set; }

    public RemovalPlanDialog(RemovalPlan plan)
    {
        InitializeComponent();
        _plan = plan;
        int n = plan.Count;
        if (n == 0)
        {
            HeaderGlyph.Text = "";      // blocked
            TitleText.Text = "Nothing can be moved";
            SubtitleText.Text = plan.Refused.Count > 0 ? "None of the selected files is safe to move. Your files are untouched; the reasons are listed below." : "No file is selected.";
            ReviewArea.Children.Remove(KeepBar); Tiles.Visibility = Visibility.Collapsed;
        }
        else
        {
            TitleText.Text = n == 1 ? "Move 1 file to the review folder?" : $"Move {n:N0} files to the review folder?";
            SubtitleText.Text = "They are moved, not deleted. You can put them back from the Review folder page whenever you like.";
            TileFiles.Value = n.ToString("N0"); TileFiles.Caption = RemovalFormat.Plural(plan.Groups.Count, "group", "groups");
            TileSpace.Value = RemovalFormat.Bytes(plan.TotalBytes); TileSpace.Caption = "leave their current folders";
            TileKept.Value = plan.KeptCount.ToString("N0"); TileKept.Caption = "stay untouched";
        }

        GroupList.ItemsSource = plan.Groups.Select(ToVm).ToList();
        if (plan.Blocker != null) { BlockerBar.Message = plan.Blocker; BlockerBar.Visibility = Visibility.Visible; }
        BuildWarnings();
        if (plan.Refused.Count > 0)
        {
            RefusedHeader.Text = $"{RemovalFormat.Plural(plan.Refused.Count, "file", "files")} will NOT be moved";
            RefusedList.ItemsSource = plan.Refused;
            RefusedExpander.Visibility = Visibility.Visible; RefusedExpander.IsExpanded = n == 0 || plan.Refused.Count <= 3;
        }
        DestText.Text = "Review folder: " + plan.ReviewRoot + "\nMoving does not free disk space by itself. Space comes back when you remove files from the review folder yourself, in Explorer, once you are sure.";
        ConfirmButton.Content = n == 0 ? "Move" : plan.ConfirmText;
        ConfirmButton.IsEnabled = plan.CanExecute;
        if (!plan.CanExecute) ConfirmButton.Visibility = Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(ConfirmButton, plan.ConfirmText);
        Loaded += (_, _) => CancelButton.Focus();       // never the destructive-looking button
        if (Environment.GetEnvironmentVariable("DUPSCOUT_QA_DONE_PREVIEW") == "1" && n > 0)
        {
            // QA screenshot aid only: renders the "done" layout with SYNTHETIC outcomes. No file is touched and nothing is recorded.
            Loaded += (_, _) =>
            {
                var o = new List<FileOutcome> { new(plan.Items[0].Path, plan.Items[0].Move.QuarantinePath, OutcomeKind.Moved, "Moved to the review folder", null) };
                foreach (var it in plan.Items.Skip(1)) o.Add(new FileOutcome(it.Path, null, OutcomeKind.Failed, "The file is in use by another program", "Close the program that has it open (a photo editor, a preview pane, a backup or cloud-sync tool), then try again. The original is still in place."));
                ShowDone(new OpResult(0, 1, o.Count - 1, o.Select(x => x.Headline).ToList(), o), null);
            };
        }
        Closing += OnClosing;
    }

    private static GroupVm ToVm(RemovalGroupSummary g) => new(g.Title,
        $"{RemovalFormat.Plural(g.MovedCount, "copy moves", "copies move")}  ·  {RemovalFormat.Bytes(g.MovedBytes)}",
        g.Kept.Select(k => new KeptVm(k.Path, System.IO.Path.GetFileName(k.Path), FileTypes.Classify(System.IO.Path.GetExtension(k.Path).ToLowerInvariant()),
            $"Stays in place: {k.Path}", k.Note ?? "", k.Note != null)).ToList(),
        g.Items.Select(i => new MoveVm(i.Path, i.Name, FileTypes.Classify(System.IO.Path.GetExtension(i.Path).ToLowerInvariant()), RemovalFormat.Bytes(i.Size), i.Reason,
            string.Join(" ", i.Warnings.Select(w => w.Text)), i.HasWarnings, $"{i.Name}, {RemovalFormat.Bytes(i.Size)}, will move to the review folder")).ToList());

    private void BuildWarnings()
    {
        var notes = new List<string>();
        int ro = _plan.Items.Count(i => i.Warnings.Any(w => w.Kind == WarningKind.ReadOnly));
        int cloud = _plan.Items.Count(i => i.Warnings.Any(w => w.Kind == WarningKind.CloudOnly));
        int inUse = _plan.Items.Count(i => i.Warnings.Any(w => w.Kind == WarningKind.InUse));
        int cross = _plan.Items.Count(i => !i.Move.SameVolume);
        if (cross > 0) notes.Add($"{RemovalFormat.Plural(cross, "file is", "files are")} on a different drive than the review folder. {(cross == 1 ? "It is" : "They are")} copied, verified with SHA-256 and only then removed from the original place. This takes longer.");
        if (ro > 0) notes.Add($"{RemovalFormat.Plural(ro, "file is", "files are")} read-only. {(ro == 1 ? "It is" : "They are")} moved anyway and restored the same way.");
        if (cloud > 0) notes.Add($"{RemovalFormat.Plural(cloud, "file is", "files are")} stored in the cloud. Moving may download {(cloud == 1 ? "it" : "them")} first.");
        if (inUse > 0) notes.Add($"{RemovalFormat.Plural(inUse, "file is", "files are")} in use by another program right now. If a move fails, close that program and try again; the original stays in place.");
        if (notes.Count > 0) { WarnBar.Message = string.Join("\n", notes); WarnBar.Visibility = Visibility.Visible; }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_running) e.Cancel = true;       // never close while files are being moved
    }

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_running || !_plan.CanExecute) return;
        _running = true; _confirmed = true;
        ReviewArea.Visibility = Visibility.Collapsed; RunArea.Visibility = Visibility.Visible;
        ConfirmButton.Visibility = Visibility.Collapsed; CancelButton.Content = "Stop"; CancelButton.IsCancel = false; CancelButton.IsDefault = false;
        HeaderGlyph.Text = ""; TitleText.Text = "Moving files..."; SubtitleText.Text = "Please keep this window open.";
        int total = _plan.Count;
        RunText.Text = $"0 of {total:N0} files";
        var cts = _cts = new CancellationTokenSource();
        var progress = new Progress<(int Done, int Total)>(p =>
        {
            RunBar.Value = p.Total == 0 ? 0 : (double)p.Done / p.Total;
            RunText.Text = $"{p.Done:N0} of {p.Total:N0} files";
        });
        var svc = AppState.Services.Quarantine;
        OpResult? result = null; string? crash = null;
        try { result = await Task.Run(() => svc.Execute(_plan, progress, cts.Token)); }
        catch (Exception ex) { crash = ex.Message; }
        _running = false;
        Result = result;
        ShowDone(result, crash);
    }

    private void ShowDone(OpResult? r, string? crash)
    {
        ReviewArea.Visibility = Visibility.Collapsed; RunArea.Visibility = Visibility.Collapsed; DoneArea.Visibility = Visibility.Visible;
        ConfirmButton.Visibility = Visibility.Collapsed;
        OpenFolderButton.Visibility = Visibility.Visible;
        if (r == null)
        {
            HeaderGlyph.Text = ""; TitleText.Text = "The move stopped with an error";
            SubtitleText.Text = "Files that were already moved are listed on the Review folder page and can be put back.";
            DoneBar.Severity = Severity.Danger; DoneBar.Title = "Something went wrong"; DoneBar.Message = (crash ?? "Unknown error.") + " Your other files were not touched.";
        }
        else
        {
            var decision = new RemovalDecision(_plan, true, r);
            bool bad = r.Failed > 0, none = r.Succeeded == 0;
            HeaderGlyph.Text = bad ? "" : "";
            TitleText.Text = none ? "No file was moved" : bad ? "Moved, with some problems" : "Done. Your files are in the review folder";
            SubtitleText.Text = "Nothing was deleted.";
            DoneBar.Severity = none ? Severity.Caution : bad ? Severity.Caution : Severity.Success;
            DoneBar.Title = decision.Summary;
            DoneBar.Message = bad ? "The files that could not be moved are still exactly where they were. See below what happened to each and what you can do." : "Each file was checked again right before moving and verified afterwards. You can undo this from the Review folder page.";
            var problems = r.Files.Where(f => f.Kind != OutcomeKind.Moved).Select(f => new OutcomeVm(f.Path, System.IO.Path.GetFileName(f.Path), f.Headline, f.Guidance ?? "")).ToList();
            ProblemList.ItemsSource = problems;
            ProblemHeader.Text = problems.Count == 0 ? "" : RemovalFormat.Plural(problems.Count, "file needs your attention", "files need your attention");
            ProblemHeader.Visibility = problems.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            var moved = r.Files.Where(f => f.Kind == OutcomeKind.Moved).Select(f => new OutcomeVm(f.Path, "", "", "")).ToList();
            if (moved.Count > 0)
            {
                MovedHeader.Text = $"{RemovalFormat.Plural(moved.Count, "file was", "files were")} moved";
                MovedList.ItemsSource = moved; MovedExpander.Visibility = Visibility.Visible; MovedExpander.IsExpanded = problems.Count == 0 && moved.Count <= 6;
            }
            UndoHint.Text = none ? "" : "To put files back, open Review folder in the left menu and choose Restore. Nothing is overwritten when restoring.";
        }
        CancelButton.IsEnabled = true; CancelButton.Content = "Close"; CancelButton.IsCancel = true; CancelButton.IsDefault = true; CancelButton.Focus();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => ShellActions.OpenFolder(_plan.ReviewRoot);

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_running) { _cts?.Cancel(); CancelButton.IsEnabled = false; RunText.Text += "  -  stopping after the current file..."; return; }
        DialogResult = Result != null;
    }

    /// <summary>Shows the dialog modally and returns what the user decided. Never throws for "nothing to do": a plan without items shows the reasons.</summary>
    public static RemovalDecision Show(Window? owner, RemovalPlan plan)
    {
        var dlg = new RemovalPlanDialog(plan) { Owner = owner ?? Application.Current?.MainWindow };
        if (dlg.Owner == null) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.ShowDialog();
        return new RemovalDecision(plan, dlg._confirmed, dlg.Result);
    }
}
