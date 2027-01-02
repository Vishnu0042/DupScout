using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using DupScout.App.Compare;
using DupScout.App.Controls;
using DupScout.App.Controls.Removal;
using DupScout.App.Pages;
using DupScout.App.RefSearch.Logic;
using DupScout.App.Services;
using DupScout.App.Shell;
using DupScout.Core.Models;
using Microsoft.Win32;

namespace DupScout.App.RefSearch;

/// <summary>
/// "Find similar to file": choose one reference file and some locations, then browse matches grouped by how strongly they relate.
/// Read-only apart from the explicit review-folder move (same summary + confirm + undo flow as the library results).
/// Startup aids for QA: App.StartRefFile / App.StartSearchIn (--ref / --search-in) and env DUPSCOUT_WINDOW=WxH.
/// </summary>
public partial class RefSearchPage : UserControl, IPageLifecycle
{
    private readonly RefSearchViewModel _vm = new();
    private bool _subscribed, _started;

    public RefSearchPage()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += (_, _) =>
        {
            if (!_subscribed) { AppState.ResultsChanged += OnResultsChanged; _subscribed = true; }
        };
        Unloaded += (_, _) =>
        {
            if (_subscribed) { AppState.ResultsChanged -= OnResultsChanged; _subscribed = false; }
        };
        if (Environment.GetEnvironmentVariable("DUPSCOUT_EXPAND") == "1") AdvancedExpander.IsExpanded = true;
    }

    private Window? Owner => Window.GetWindow(this);

    private void OnResultsChanged() => Dispatcher.BeginInvoke(new Action(() => _ = _vm.RefreshRecentAsync()));

    public void OnShown()
    {
        _ = _vm.RefreshDrivesAsync();
        _ = _vm.RefreshRecentAsync();
        _vm.RefreshState();
        if (!_started) { _started = true; _ = ApplyStartupAsync(); }
    }

    /// <summary>--page refsearch --ref file --search-in folder: pre-fills the page and starts when both are given (QA automation).</summary>
    private async Task ApplyStartupAsync()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("DUPSCOUT_WINDOW") is { } wh && wh.Split('x') is { Length: 2 } p
                && double.TryParse(p[0], out var w) && double.TryParse(p[1], out var h) && Owner is { } win)
            { win.Width = w; win.Height = h; }
            if (Environment.GetEnvironmentVariable("DUPSCOUT_QA_OPAQUE") == "1" && Owner is { } ow)       // screenshots: Mica is not captured, so paint the window background
                ow.Background = (System.Windows.Media.Brush)FindResource("SolidBackgroundFillColorBaseBrush");
            var file = App.StartRefFile; var folder = App.StartSearchIn;   // several folders may be separated by '|'
            if (int.TryParse(Environment.GetEnvironmentVariable("DUPSCOUT_QA_CANCEL_MS"), out var cancelMs) && cancelMs > 0)     // QA: cancel automatically after N ms
                _ = Task.Delay(cancelMs).ContinueWith(_ => Dispatcher.BeginInvoke(new Action(() => _vm.Cancel())), TaskScheduler.Default);
            if (!string.IsNullOrWhiteSpace(file)) await _vm.SetReferenceAsync(file!);
            if (!string.IsNullOrWhiteSpace(folder))
                foreach (var f in folder!.Split('|', StringSplitOptions.RemoveEmptyEntries)) { var err = _vm.AddRoot(f); if (err != null) Dialogs.Warn("Cannot add this location", err); }
            if (!string.IsNullOrWhiteSpace(file) && !string.IsNullOrWhiteSpace(folder))
            {
                for (int i = 0; i < 60 && _vm.Roots.Any(r => r.State == LocationState.Checking); i++) await Task.Delay(50);
                await _vm.StartAsync();
                if (Environment.GetEnvironmentVariable("DUPSCOUT_QA_TICK") == "1")     // QA: tick every match and open the review dialog (it is never confirmed automatically)
                {
                    for (int i = 0; i < 100 && _vm.IsRunning; i++) await Task.Delay(100);
                    _vm.SetSelected(_vm.Rows.ToList(), true);
                    Move_Click(this, new RoutedEventArgs());
                }
            }
        }
        catch (Exception ex) { AppState.Services.Log.Warn("Startup of the reference search page failed: " + ex.Message); }
    }

    // ---------------- step 1 ----------------
    private void ChooseFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Choose the reference file", CheckFileExists = true, Multiselect = false, Filter = "All files (*.*)|*.*" };
        if (dlg.ShowDialog(Owner) == true) _ = _vm.SetReferenceAsync(dlg.FileName);
    }

    private void RefShow_Click(object sender, RoutedEventArgs e)
    {
        if (!ShellActions.RevealInExplorer(_vm.RefPath)) _vm.ReferenceError = "The reference file is no longer at this location.";
    }

    private void RefClear_Click(object sender, RoutedEventArgs e) => _vm.ClearReference();

    // ---------------- step 2 ----------------
    private static void Report(string? problem) { if (problem != null) Dialogs.Warn("Cannot add this location", problem); }

    private void AddDrive_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is DriveRow d) Report(_vm.AddRoot(d.Path));
    }

    private void AddFolders_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose folders to search in", Multiselect = true };
        if (dlg.ShowDialog(Owner) == true) foreach (var f in dlg.FolderNames) Report(_vm.AddRoot(f));
    }

    private void RefreshDrives_Click(object sender, RoutedEventArgs e) => _ = _vm.RefreshDrivesAsync();

    private void RemoveRoot_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is LocationRow r) _vm.RemoveRoot(r);
    }

    // ---------------- drag and drop ----------------
    private static string[] DroppedPaths(IDataObject d) => d.GetData(DataFormats.FileDrop) as string[] ?? Array.Empty<string>();

    private bool CanDrop => !_vm.IsRunning && !_vm.ShowResultsView;

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (!CanDrop || !e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.None; DragOverlay.Visibility = Visibility.Collapsed; e.Handled = true; return; }
        var paths = DroppedPaths(e.Data);
        bool files = paths.Any(File.Exists), dirs = paths.Any(Directory.Exists);
        DragText.Text = files && dirs ? "Drop to use the file as the reference\nand add the folders as places to search"
            : files ? "Drop to use this file as the reference file" : "Drop to add as a place to search";
        DragOverlay.Visibility = Visibility.Visible;
        e.Effects = DragDropEffects.Copy; e.Handled = true;
    }

    private void Page_DragLeave(object sender, DragEventArgs e) => DragOverlay.Visibility = Visibility.Collapsed;

    private void Page_Drop(object sender, DragEventArgs e)
    {
        DragOverlay.Visibility = Visibility.Collapsed;
        if (!CanDrop) return;
        var paths = DroppedPaths(e.Data);
        var files = paths.Where(File.Exists).ToList();
        foreach (var d in paths.Where(Directory.Exists)) Report(_vm.AddRoot(d));
        if (files.Count > 0)
        {
            _ = _vm.SetReferenceAsync(files[0]);
            if (files.Count > 1)
                Dialogs.Info("One reference file only", "Only one file can be the reference. DupScout used:\n\n" + files[0] + "\n\nThe other files were ignored.");
        }
        e.Handled = true;
    }

    // ---------------- run ----------------
    private void Find_Click(object sender, RoutedEventArgs e) => _ = _vm.StartAsync();
    private void Pause_Click(object sender, RoutedEventArgs e) => _vm.TogglePause();
    private void Cancel_Click(object sender, RoutedEventArgs e) => _vm.Cancel();
    private void NewSearch_Click(object sender, RoutedEventArgs e) { _vm.BackToSetup(); }
    private async void OpenRecent_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is RecentSearch r) await _vm.OpenSearchAsync(r);
    }

    // ---------------- results ----------------
    private void ClearFilters_Click(object sender, RoutedEventArgs e) => _vm.ClearFilters();
    private void ClearSelection_Click(object sender, RoutedEventArgs e) => _vm.ClearSelection();
    private void Toast_Closed(object? sender, EventArgs e) => _vm.DismissToast();
    private void Undo_Click(object sender, RoutedEventArgs e) => _ = _vm.UndoAsync();

    private MatchRowViewModel? RowOf(object sender) =>
        ((sender as FrameworkElement)?.DataContext as MatchRowViewModel) ?? ResultList.SelectedItem as MatchRowViewModel;

    private void RowCompare_Click(object sender, RoutedEventArgs e) { if (RowOf(sender) is { } r) OpenCompare(r); }

    private void RowOpen_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } r) return;
        if (!File.Exists(r.FullPath)) { _vm.ShowToast("That file is no longer at this location.", true); r.Exists = false; return; }
        if (!RefSearchRules.HasCompleteExtension(r.FullPath)) { _vm.ShowToast("DupScout does not open files without a proper extension: Windows could start another program in their place. Use Show in folder instead.", true); return; }
        if (!RefSearchRules.IsSafeToOpen(r.FullPath) &&
            !ConfirmDialog.Ask(this, "Open this file?", $"\"{r.Name}\" is not a picture, video, audio file, document or archive that DupScout knows. Opening it could RUN it on your computer.\n\nOnly continue if you trust it.",
                "Open it anyway", footnote: "DupScout only found it because it matches your reference. It has not been checked for safety."))
            return;
        try { Process.Start(new ProcessStartInfo(r.FullPath) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { _vm.ShowToast("Could not open the file: " + ex.Message, true); }
    }

    private void RowFolder_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } r) return;
        if (!ShellActions.RevealInExplorer(r.FullPath)) _vm.ShowToast("Could not open that location: the folder no longer exists.", true);
    }

    private void RowCopy_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } r) return;
        _vm.ShowToast(ShellActions.CopyText(r.FullPath) ? "Path copied to the clipboard." : "Could not access the clipboard.", false);
    }

    private void OpenCompare(MatchRowViewModel row)
    {
        var refInfo = _vm.Reference; if (refInfo == null) return;
        if (!File.Exists(row.FullPath)) { _vm.ShowToast("That file is no longer at this location, so it cannot be compared.", true); row.Exists = false; return; }
        if (!File.Exists(refInfo.File.Path)) { _vm.ShowToast("The reference file is no longer at its location, so nothing can be compared with it.", true); return; }
        // Reuse the library comparison window: reference first, candidate second.
        var rm = new GroupMember { File = refInfo.File, Relation = "Reference file", Method = "", IsSuggestedKeeper = false };
        var cm = new GroupMember { File = row.File, Score = row.Match.Score, Relation = row.Match.Relation, Method = row.Match.Method, IsSuggestedKeeper = false };
        var group = new DuplicateGroup
        {
            Id = 0, Kind = row.Kind, Category = row.Category, Summary = RefSearchText.ClassChip(row.Class), NeedsReview = row.IsUncertain,
            Members = new List<GroupMember> { rm, cm },
        };
        new CompareWindow(group, rm, cm) { Owner = Owner }.ShowDialog();
    }

    private void ResultList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is not ListBoxItem || ResultList.SelectedItem is not MatchRowViewModel r) return;
        if (e.Key == Key.Space) { r.IsSelected = !r.IsSelected; e.Handled = true; }
        else if (e.Key == Key.Enter) { OpenCompare(r); e.Handled = true; }
    }

    private void ResultList_RightClick(object sender, MouseButtonEventArgs e)
    {
        // right-click selects the row under the pointer so the context menu acts on it
        if (e.OriginalSource is DependencyObject d && FindAncestor<ListBoxItem>(d) is { } item) item.IsSelected = true;
        else e.Handled = true;     // headers / empty space: no menu
    }

    private void ResultList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindAncestor<ButtonBase>(d) == null && ResultList.SelectedItem is MatchRowViewModel r
            && FindAncestor<ListBoxItem>(d) != null && FindAncestor<Border>(d)?.DataContext is MatchRowViewModel)
            OpenCompare(r);
    }

    private static T? FindAncestor<T>(DependencyObject d) where T : DependencyObject
    {
        for (var cur = d; cur != null; cur = System.Windows.Media.VisualTreeHelper.GetParent(cur) ?? (cur as FrameworkContentElement)?.Parent)
            if (cur is T t) return t;
        return null;
    }

    private void TickGroup_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not CollectionViewGroup g) return;
        var rows = g.Items.OfType<MatchRowViewModel>().Where(r => r.Exists).ToList();
        if (rows.Count == 0) return;
        _vm.SetSelected(rows, !rows.All(r => r.IsSelected));
    }

    // ---------------- review folder move (shared safe-removal flow) ----------------
    private async void Move_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Selection.Count == 0) return;
        try
        {
            var plan = await _vm.BuildRemovalPlanAsync();
            if (plan == null) return;
            var d = RemovalPlanDialog.Show(Owner, plan);
            if (d.Result == null) return;                       // cancelled, or nothing could be moved
            _vm.AfterMove();
            AppState.RaiseResultsChanged();
            _vm.ShowToast(d.Summary, d.Failed > 0 || d.Moved == 0, d.Moved > 0 ? d.OperationId : null);
        }
        catch (Exception ex) { _vm.ShowToast("Could not prepare the move: " + ex.Message, true); }
    }

    // ---------------- export ----------------
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var safe = string.Concat(System.IO.Path.GetFileNameWithoutExtension(_vm.RefName).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-'));
        var dlg = new SaveFileDialog
        {
            Title = "Export the results", Filter = "CSV file for Excel (*.csv)|*.csv|JSON file (*.json)|*.json", DefaultExt = ".csv", OverwritePrompt = true,
            FileName = $"dupscout-similar-to-{(safe.Length == 0 ? "file" : safe)}-{DateTime.Now:yyyyMMdd-HHmm}.csv",
        };
        if (dlg.ShowDialog(Owner) != true) return;
        try
        {
            await _vm.ExportAsync(dlg.FileName);
            _vm.ShowToast($"Exported {_vm.Rows.Count:N0} match{(_vm.Rows.Count == 1 ? "" : "es")} to {dlg.FileName}");
        }
        catch (Exception ex) { _vm.ShowToast("Export failed: " + ex.Message, true); }
    }
}
