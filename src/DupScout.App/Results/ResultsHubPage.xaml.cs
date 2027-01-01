using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using DupScout.App.Controls;
using DupScout.App.Results.Logic;
using Microsoft.Win32;

namespace DupScout.App.Results;

public sealed class SortGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? "" : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// The Results hub: category navigation, overview, category pages (filters, sort, comfortable / detailed list) and the group decision view.
/// All state lives in <see cref="ResultsHubViewModel"/>; this class only owns dialogs, focus and keyboard.
/// </summary>
public partial class ResultsHubPage : UserControl
{
    private readonly ResultsHubViewModel _vm = new();
    private bool _subscribed;

    public ResultsHubPage()
    {
        DataContext = _vm;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (!_subscribed) { AppState.ResultsChanged += OnResultsChanged; _subscribed = true; }
            if (_vm.Catalog == null || _vm.Catalog.ScanId != AppState.CurrentScanId) _ = LoadAsync();
        };
        Unloaded += (_, _) => { if (_subscribed) { AppState.ResultsChanged -= OnResultsChanged; _subscribed = false; } };
        SizeChanged += (_, e) => _vm.IsCompact = e.NewSize.Height < 640;
        GroupList.AddHandler(UIElement.MouseLeftButtonUpEvent, new MouseButtonEventHandler(GroupList_MouseUp), true);
        DetailView.Host = this;
    }

    private static bool _qaDone;

    private async Task LoadAsync()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await _vm.ReloadAsync();
        if (Environment.GetEnvironmentVariable("DUPSCOUT_QA_PERF") != null && !_qaDone && _vm.Category != null) { _qaDone = true; await ResultsPerfProbe.RunAsync(_vm, GroupList, sw.Elapsed.TotalMilliseconds); return; }
        if (_qaDone || App.QaGroup == null || _vm.Catalog == null) return;      // --group id|first (QA switch)
        _qaDone = true;
        var q = App.QaGroup;
        if (long.TryParse(q, out var id))
        {
            var s = _vm.Catalog.All.FirstOrDefault(g => g.Id == id);
            if (s == null) return;
            var cat = ResultCategories.Primary(s);
            _vm.SelectedTab = _vm.Tabs.First(t => t.Category == cat);
            await _vm.ApplyFiltersAsync();
            var row = _vm.Rows.FirstOrDefault(r => r.Id == id);
            if (row != null) await OpenAsync(row);
        }
        else if (_vm.Rows.Count > 0) await OpenAsync(_vm.Rows[0]);
    }

    public ResultsHubViewModel ViewModel => _vm;
    internal Window? OwnerWindow => Window.GetWindow(this);

    /// <summary>Shows the overview or a category (keys: results, exact, modified, possible, documents, videos, audio, allfiles, and the old images / review).</summary>
    public void Select(string key) => _vm.Select(key);

    private void OnResultsChanged() => Dispatcher.BeginInvoke(new Action(() => _ = _vm.OnResultsChangedAsync()));

    // ---------------- buttons ----------------
    private void NewScan_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("newscan");
    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = _vm.OnResultsChangedAsync();
    private void DismissToast_Click(object? sender, EventArgs e) => _vm.DismissToast();
    private void OpenPhotos_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("photos");
    private void SortDir_Click(object sender, RoutedEventArgs e) => _vm.SortDescending = !_vm.SortDescending;
    private void ClearFilters_Click(object sender, RoutedEventArgs e) => _vm.ClearFilters();

    private void Card_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is OverviewCard c) _vm.SelectedTab = c.Tab;
    }

    private async void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.UndoOpId is not long op) return;
        _vm.IsBusy = true; _vm.BusyText = "Restoring files...";
        try
        {
            var (ok, failed, msg) = await ResultsActions.Undo(op);
            _vm.ShowToast(failed == 0 ? $"Restored {ok} file{(ok == 1 ? "" : "s")} to their original locations."
                : $"Restored {ok}, could not restore {failed}: {msg}", failed > 0);
            AppState.RaiseResultsChanged();
        }
        finally { _vm.IsBusy = false; _vm.BusyText = ""; RescueFocus(); }
    }

    /// <summary>The Undo button of the toast or the Move button of a reloaded view is gone after the action: put focus on the group view (or the list) instead of the bare window.</summary>
    private void RescueFocus() => DupScout.App.Services.FocusRescue.After(this, () =>
    {
        if (_vm.IsDetailOpen) { DetailView.FocusRoot(); return null; }
        GroupList.UpdateLayout();
        return GroupList.IsVisible && GroupList.Items.Count > 0 ? GroupList.ItemContainerGenerator.ContainerFromIndex(Math.Max(0, GroupList.SelectedIndex)) as IInputElement : null;
    });

    // ---------------- list: open a group ----------------
    private void GroupList_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var item = ItemsControl.ContainerFromElement(GroupList, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (item?.DataContext is GroupRowViewModel row) _ = OpenAsync(row);
    }

    private void GroupList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && _vm.SelectedRow is { } row) { _ = OpenAsync(row); e.Handled = true; }
    }

    internal async Task OpenAsync(GroupRowViewModel row)
    {
        await _vm.OpenGroupAsync(row);
        DetailView.FocusRoot();
    }

    /// <summary>Back from the decision view to the list, putting focus on the group that was open.</summary>
    internal void CloseDetail()
    {
        var row = _vm.SelectedRow;
        _vm.CloseDetail();
        if (row == null) return;
        GroupList.UpdateLayout();
        GroupList.ScrollIntoView(row);
        Dispatcher.BeginInvoke(new Action(() => (GroupList.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Focus()), System.Windows.Threading.DispatcherPriority.Background);
    }

    // ---------------- bulk select (explicit and confirmed) ----------------
    private async void SelectOthersAll_Click(object sender, RoutedEventArgs e)
    {
        int n = _vm.Rows.Count;
        if (n == 0) return;
        bool ok = ConfirmDialog.Ask(this, "Select the others in every group?",
            $"This ticks the checkbox of every copy except the keeper in all {n:N0} group{(n == 1 ? "" : "s")} of this list, including groups you have not scrolled to.\n\n" +
            "The keeper is the copy you chose, or else DupScout's first suggestion. It only fills in checkboxes: nothing is moved or changed. " +
            "You can still untick anything, and moving files always needs a separate confirmation.",
            "Tick the checkboxes",
            footnote: "Tip: open a group first if you want DupScout's quality check and your own choice of keeper.");
        if (!ok) return;
        try
        {
            var (files, groups) = await _vm.SelectOthersInAllAsync();
            _vm.ShowToast($"Ticked {files:N0} file{(files == 1 ? "" : "s")} in {groups:N0} group{(groups == 1 ? "" : "s")}. Nothing has been moved.");
        }
        catch (Exception ex) { _vm.ShowToast("Could not select files: " + ex.Message, true); }
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e) => _vm.ClearSelection();

    // ---------------- move to the review folder (one entry point: ResultsActions.MoveToReview) ----------------
    internal async void Move_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Selection.Count == 0) return;
        var files = _vm.Selection.Items.ToList();
        var label = $"{_vm.PageTitle}: {files.Count} file{(files.Count == 1 ? "" : "s")}";
        var r = await ResultsActions.MoveToReview(OwnerWindow, files, label);
        RescueFocus();
        if (r.Error != null) { _vm.ShowToast(r.Error, true); return; }
        if (r.Cancelled) return;
        _vm.Selection.Clear();
        AppState.RaiseResultsChanged();
        if (r.Succeeded > 0)
            _vm.ShowToast($"Moved {r.Succeeded:N0} file{(r.Succeeded == 1 ? "" : "s")} to the review folder" + (r.Failed > 0 ? $" ({r.Failed:N0} failed)" : "") + ". Your files were moved, not erased.", r.Failed > 0, r.OpId);
        else
            _vm.ShowToast(r.Failed > 0 ? $"No file was moved ({r.Failed:N0} failed). Your files are untouched." : "Nothing was moved.", true);
    }

    // ---------------- CSV ----------------
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export this view to CSV", Filter = "CSV file (*.csv)|*.csv", DefaultExt = ".csv",
            FileName = $"dupscout-{_vm.PageTitle.ToLowerInvariant().Replace(' ', '-')}-{DateTime.Now:yyyyMMdd-HHmm}.csv", OverwritePrompt = true
        };
        if (dlg.ShowDialog(OwnerWindow) != true) return;
        try
        {
            int rows = await _vm.ExportCsvAsync(dlg.FileName);
            _vm.ShowToast($"Exported {rows:N0} row{(rows == 1 ? "" : "s")} to {dlg.FileName}");
        }
        catch (Exception ex) { _vm.ShowToast("Export failed: " + ex.Message, true); }
    }
}
