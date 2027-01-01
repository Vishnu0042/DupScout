using System.ComponentModel;
using System.Windows;
using DupScout.App.Results.Logic;
using DupScout.Core.Quarantine;

namespace DupScout.App.Results;

public sealed record PlannedRow(string Original, string Review, string SizeText, bool CrossVolume, string? Warning);

/// <summary>
/// The review summary every move goes through: lists exactly what will happen, then (only after the user confirms)
/// runs QuarantineService.Execute on a background thread with progress and cancel.
/// </summary>
public partial class ReviewDialog : Window
{
    private readonly QuarantinePlan _plan;
    private CancellationTokenSource? _cts;
    private bool _running;

    /// <summary>Set when Execute ran (even if some items failed). Null when the user cancelled before confirming.</summary>
    public OpResult? Result { get; private set; }

    public ReviewDialog(QuarantinePlan plan, int fullySelectedGroups = 0)
    {
        InitializeComponent();
        _plan = plan;
        int n = plan.Moves.Count;
        TitleText.Text = n == 0 ? "Nothing can be moved" : $"Review before moving {n:N0} file{(n == 1 ? "" : "s")}";
        TotalsText.Text = $"{n:N0} file{(n == 1 ? "" : "s")} · {UiFormat.Bytes(plan.TotalBytes)}";
        DestText.Text = "Destination (review folder): " + plan.Root;
        BucketChips.ItemsSource = plan.Moves.GroupBy(m => m.GroupLabel).OrderByDescending(g => g.Count())
            .Select(g => $"{BucketName(g.Key)}: {g.Count():N0}").ToList();
        MovesList.ItemsSource = plan.Moves.Select(m => new PlannedRow(m.OriginalPath, m.QuarantinePath, UiFormat.Bytes(m.Size), !m.SameVolume, m.Warning)).ToList();

        if (plan.HasCrossVolume)
        {
            int cv = plan.Moves.Count(m => !m.SameVolume);
            var warn = plan.Moves.Select(m => m.Warning).FirstOrDefault(w => !string.IsNullOrEmpty(w)) ?? "";
            CrossVolumeText.Text = $"{cv:N0} file{(cv == 1 ? "" : "s")} {(cv == 1 ? "is" : "are")} on a different drive than the review folder. {warn} This takes longer, and the original is only moved away after the copy is verified.";
            CrossVolumeBar.Visibility = Visibility.Visible;
        }
        if (fullySelectedGroups > 0)
        {
            AllSelectedText.Text = $"In {fullySelectedGroups} group{(fullySelectedGroups == 1 ? "" : "s")} every file is selected, so no copy would stay in its original place. You can still go on, and everything can be restored.";
            AllSelectedBar.Visibility = Visibility.Visible;
        }
        if (plan.Refused.Count > 0)
        {
            RefusedHeader.Text = $"{plan.Refused.Count:N0} item{(plan.Refused.Count == 1 ? "" : "s")} will NOT be moved";
            RefusedList.ItemsSource = plan.Refused;
            RefusedExpander.Visibility = Visibility.Visible;
            RefusedExpander.IsExpanded = n == 0;
        }
        ConfirmButton.IsEnabled = n > 0;
        Loaded += (_, _) => CancelButton.Focus();
        Closing += OnClosing;
    }

    private static string BucketName(string folder) => folder switch
    {
        "ExactDuplicates" => "Exact duplicates", "SimilarImages" => "Similar images", "SimilarVideos" => "Similar videos",
        "SimilarDocuments" => "Similar documents", "SimilarAudio" => "Similar audio", _ => "Other duplicates"
    };

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_running) e.Cancel = true;       // never close while files are being moved
    }

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _plan.Moves.Count == 0) return;
        _running = true;
        SummaryPanel.Visibility = Visibility.Collapsed; ReviewArea.Visibility = Visibility.Collapsed; RunArea.Visibility = Visibility.Visible;
        ConfirmButton.Visibility = Visibility.Collapsed; CancelButton.Content = "Cancel"; CancelButton.IsCancel = false; CancelButton.IsDefault = false;
        int total = _plan.Moves.Count;
        RunText.Text = $"0 of {total:N0} files";
        var cts = _cts = new CancellationTokenSource();
        var progress = new Progress<(int Done, int Total)>(p =>
        {
            Progress.Value = p.Total == 0 ? 0 : (double)p.Done / p.Total;
            RunText.Text = $"{p.Done:N0} of {p.Total:N0} files (each file is hashed before and after the move)";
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
        RunArea.Visibility = Visibility.Collapsed; DoneArea.Visibility = Visibility.Visible;
        TitleText.Text = "Move finished";
        if (r == null)
        {
            DoneBar.Style = (Style)FindResource("RWarnBar");
            DoneTitle.Text = "The move stopped with an error";
            DoneText.Text = crash ?? "Unknown error.";
            MessagesList.ItemsSource = new[] { "Files that were already moved are listed on the Quarantine page and can be restored." };
        }
        else
        {
            bool bad = r.Failed > 0;
            DoneBar.Style = (Style)FindResource(bad ? "RWarnBar" : "RSuccessBar");
            DoneTitle.Text = bad ? $"{r.Succeeded:N0} moved, {r.Failed:N0} failed" : $"{r.Succeeded:N0} file{(r.Succeeded == 1 ? "" : "s")} moved to the review folder";
            DoneText.Text = "Your files were moved, not erased. Use the Undo button on the results page, or the Quarantine page, to put files back.";
            MessagesList.ItemsSource = r.Messages.ToList();
            MessagesHost.Visibility = r.Messages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        CancelButton.IsEnabled = true; CancelButton.Content = "Close"; CancelButton.IsCancel = true; CancelButton.IsDefault = true;
        CancelButton.Visibility = Visibility.Visible; CancelButton.Focus();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_running) { _cts?.Cancel(); (sender as System.Windows.Controls.Button)!.IsEnabled = false; RunText.Text += " - cancelling..."; return; }
        DialogResult = Result != null;
    }
}
