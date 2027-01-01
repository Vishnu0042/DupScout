using System.Windows;
using System.Windows.Controls;
using DupScout.App.Controls;
using DupScout.App.Services;
using DupScout.App.Shell;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.App.Pages;

public sealed class HistoryRow
{
    public ScanRow Scan { get; init; } = null!;
    public long Id => Scan.Id;
    public string Started => Fmt.Absolute(Scan.StartedUtc);
    public string Roots { get; init; } = "";
    public string FullRoots => Scan.Roots.Replace("|", Environment.NewLine);
    public string Status { get; init; } = "";
    public Severity OutcomeKind => Scan.Status switch { "Completed" => Severity.Success, "Cancelled" => Severity.Neutral, "Failed" => Severity.Caution, _ => Status == "Running now" ? Severity.Info : Severity.Caution };
    public string Glyph => Scan.Status == "Completed" ? "" : Scan.Status == "Running" && Status == "Running now" ? "" : "";
    public string Subline => Fmt.Absolute(Scan.StartedUtc) + (Scan.FinishedUtc != null ? $"  -  took {Duration}" : "") + (Scan.Files > 0 ? $"  -  {Files} files ({Fmt.Bytes(Scan.Bytes)})" : "");
    public string Automation => $"Scan of {Roots}, {Started}. {Status}. {Groups}. {Reclaimable} recoverable.";
    public string Files => Fmt.Number(Scan.Files);
    public string Groups => Scan.Status == "Completed" ? $"{Scan.ExactGroups} exact, {Scan.SimilarGroups} similar" : "-";
    public string Reclaimable => Scan.Status == "Completed" ? Fmt.Bytes(Scan.Reclaimable) : "-";
    public string Duration => Scan.FinishedUtc is { } f ? Fmt.Duration(f - Scan.StartedUtc) : "-";
}

public partial class HistoryPage : UserControl, IPageLifecycle
{
    private List<ScanRow> _scans = new();
    private List<HistoryRow> _rows = new();

    public HistoryPage() { InitializeComponent(); ScanRunner.Instance.Finished += _ => { if (IsLoaded) Reload(); }; }

    public void OnShown()
    {
        Reload();
        // QA aid for screenshots: DUPSCOUT_QA_ROOTS=1 opens the "Rescan some folders" dialog (never confirmed automatically)
        if (Environment.GetEnvironmentVariable("DUPSCOUT_QA_ROOTS") == "1")
            Dispatcher.BeginInvoke(new Action(() => RescanSome_Click(this, new RoutedEventArgs())), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private HistoryRow? Selected => Grid.SelectedItem as HistoryRow;

    private void Reload()
    {
        long keep = Selected?.Id ?? 0;
        try { _scans = AppState.Services.Store.ListScans(); }
        catch (Exception ex) { AppState.Services.Log.Error("History load failed", ex); _scans = new(); }
        bool running = ScanRunner.Instance.IsRunning;
        var rows = _scans.Select((s, i) => new HistoryRow
        {
            Scan = s,
            Roots = Fmt.TrimMiddle(Fmt.ScanRoots(s.Roots), 80),
            Status = s.Status == "Running" ? (running && i == 0 ? "Running now" : "Interrupted") : Fmt.FriendlyStatus(s.Status),
        }).ToList();
        _rows = rows;
        ApplyFilter(keep);
        ComparePanel.Visibility = Visibility.Collapsed;
        Message.Text = "";
    }

    private void ApplyFilter(long keep = 0)
    {
        if (keep == 0) keep = Selected?.Id ?? 0;
        var q = FilterBox.Text.Trim();
        var shown = q.Length == 0 ? _rows : _rows.Where(r => r.Scan.Roots.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        Grid.ItemsSource = shown;
        bool none = _rows.Count == 0;
        EmptyHint.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
        NoMatchHint.Visibility = !none && shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Grid.Visibility = Captions.Visibility = shown.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Toolbar.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
        FilterBox.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
        Grid.SelectedItem = shown.FirstOrDefault(r => r.Id == keep) ?? shown.FirstOrDefault();
        UpdateButtons();
    }

    private void Filter_TextChanged(object sender, TextChangedEventArgs e) { if (IsLoaded) ApplyFilter(); }
    private void NewScan_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("newscan");

    private void UpdateButtons()
    {
        var s = Selected?.Scan;
        bool has = s != null;
        bool done = has && s!.Status != "Running";
        OpenBtn.IsEnabled = done;
        RescanBtn.IsEnabled = has && !ScanRunner.Instance.IsRunning;
        RescanSomeBtn.IsEnabled = has && !ScanRunner.Instance.IsRunning && s!.Roots.Contains('|');
        CompareBtn.IsEnabled = has && _scans.Any(x => x.Id < s!.Id && x.Status == "Completed") && s!.Status == "Completed";
        RemoveBtn.IsEnabled = has && !(ScanRunner.Instance.IsRunning && s!.Status == "Running");
    }

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e) { UpdateButtons(); ComparePanel.Visibility = Visibility.Collapsed; }
    private void Grid_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) { if (OpenBtn.IsEnabled && Selected != null) Open_Click(sender, e); }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Selected == null) return;
        AppState.CurrentScanId = Selected.Id;
        AppState.RaiseResultsChanged();
        AppState.Navigate?.Invoke("results");
    }

    private static ScanOptions? Load(long id) => AppState.Services.Store.LoadScanOptions(id);

    private bool StartRescan(ScanOptions? o, string label)
    {
        if (o == null) { Dialogs.Warn("Cannot rescan", "The settings of this scan were not saved, so it cannot be repeated automatically. Start a new scan instead."); return false; }
        var gone = o.Roots.Where(r => !Directory.Exists(r)).ToList();
        if (gone.Count == o.Roots.Count)
        { Dialogs.Warn("Locations not available", "None of this scan's locations can be reached right now:\n\n" + string.Join("\n", gone) + "\n\nReconnect the drive and try again."); return false; }
        if (gone.Count > 0)
        {
            if (!Dialogs.Confirm("Some locations are not available", "These locations cannot be reached and will be skipped:\n\n" + string.Join("\n", gone) + "\n\nContinue with the others?")) return false;
            o.Roots = o.Roots.Where(r => !gone.Contains(r)).ToList();
        }
        if (!ScanRunner.Instance.Start(o, label)) { Dialogs.Info("A scan is already running", "Wait for the running scan to finish, then try again."); return false; }
        AppState.Navigate?.Invoke("progress");
        return true;
    }

    private void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (Selected == null) return;
        StartRescan(Load(Selected.Id), "Rescan");
    }

    private void RescanSome_Click(object sender, RoutedEventArgs e)
    {
        if (Selected == null) return;
        var o = Load(Selected.Id);
        if (o == null || o.Roots.Count == 0) { Dialogs.Warn("Cannot rescan", "The settings of this scan were not saved."); return; }
        var dlg = new HistoryRootsDialog(o.Roots) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        o.Roots = dlg.SelectedRoots;
        StartRescan(o, "Rescan of selected folders");
    }

    private async void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (Selected == null) return;
        var cur = Selected.Scan;
        var prev = _scans.Where(x => x.Id < cur.Id && x.Status == "Completed").OrderByDescending(x => x.Id).FirstOrDefault();
        if (prev == null) return;
        Message.Text = "Comparing...";
        (List<string> Added, List<string> Removed, List<string> Changed) r;
        try { r = await Task.Run(() => AppState.Services.Store.CompareScans(prev.Id, cur.Id)); }
        catch (Exception ex) { Message.Text = ""; Dialogs.Warn("Comparison failed", ex.Message); return; }
        Message.Text = "";
        CompareTitle.Text = $"Scan of {Fmt.Absolute(cur.StartedUtc)} compared with {Fmt.Absolute(prev.StartedUtc)}";
        CompareSubtitle.Text = "Looks at which files are part of a duplicate or similar-file group in each scan.";
        AddedHeader.Text = $"Newly in a group ({r.Added.Count})";
        RemovedHeader.Text = $"No longer in a group ({r.Removed.Count})";
        AddedList.ItemsSource = r.Added.Take(500).ToList();
        RemovedList.ItemsSource = r.Removed.Take(500).ToList();
        ComparePanel.Visibility = Visibility.Visible;
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Selected == null) return;
        var s = Selected.Scan;
        if (!Dialogs.Confirm("Remove this scan from history?",
                $"This removes the saved results of the scan from {Fmt.Absolute(s.StartedUtc)}.\n\nYour files are not touched, and files you already moved to the review folder stay there and can still be restored."))
            return;
        try
        {
            AppState.Services.Store.DeleteScan(s.Id);
            if (AppState.CurrentScanId == s.Id) { AppState.CurrentScanId = 0; }
            AppState.RaiseResultsChanged();
        }
        catch (Exception ex) { Dialogs.Warn("Could not remove the scan", ex.Message); }
        Reload();
        Message.Text = "Removed from history.";
    }
}
