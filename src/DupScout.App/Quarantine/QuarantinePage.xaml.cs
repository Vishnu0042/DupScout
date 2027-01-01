using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using DupScout.App.Controls;
using DupScout.Core.Quarantine;

namespace DupScout.App.Quarantine;

/// <summary>
/// Review folder: everything the user moved out of the way, grouped by move. The only file changes made here go through
/// QuarantineService.Restore (verified, never overwrites). There is deliberately no delete button: to free the space the user opens the
/// folder in Explorer and removes files there, on their own.
/// </summary>
public partial class QuarantinePage : UserControl
{
    private readonly QuarantineViewModel _vm = new();
    private bool _subscribed;

    public QuarantinePage()
    {
        DataContext = _vm;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (!_subscribed) { AppState.ResultsChanged += OnResultsChanged; _subscribed = true; }
            _ = ApplyQaAsync();
        };
        Unloaded += (_, _) =>
        {
            if (_subscribed) { AppState.ResultsChanged -= OnResultsChanged; _subscribed = false; }
        };
    }

    public QuarantineViewModel ViewModel => _vm;
    private Window? Owner => Window.GetWindow(this);

    /// <summary>QA aids for screenshots: DUPSCOUT_QA_FILTER=all|problems|restored, DUPSCOUT_QA_RESTORE=1 (opens the put-back dialog for every file in the folder).</summary>
    private async Task ApplyQaAsync()
    {
        await _vm.ReloadAsync();
        switch (Environment.GetEnvironmentVariable("DUPSCOUT_QA_FILTER")?.ToLowerInvariant())
        {
            case "all": _vm.Filter = Logic.ReviewFilter.All; break;
            case "problems": _vm.Filter = Logic.ReviewFilter.Problems; break;
            case "restored": _vm.Filter = Logic.ReviewFilter.Restored; break;
        }
        if (Environment.GetEnvironmentVariable("DUPSCOUT_QA_RESTORE") == "1")
        {
            await Task.Delay(300);
            await RestoreAsync(_vm.Items.Where(r => r.Restorable).ToList());
        }
    }

    private void OnResultsChanged() => Dispatcher.BeginInvoke(new Action(() => { if (!_vm.IsBusy) _ = _vm.ReloadAsync(); }));

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = _vm.ReloadAsync();
    private void Status_Closed(object? sender, EventArgs e) => _vm.DismissStatus();
    private void NewScan_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("newscan");

    private IReadOnlyList<ItemRow> Selected => List.SelectedItems.OfType<ItemRow>().ToList();

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e) => _vm.SelectedCount = Selected.Count(i => i.Restorable);

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!ShellActions.OpenFolder(AppState.Services.Quarantine.Root))
            _vm.SetStatus("The review folder does not exist yet: nothing has been moved.", Severity.Info, "Nothing to show");
    }

    private void ShowSelected_Click(object sender, RoutedEventArgs e)
    {
        var row = Selected.FirstOrDefault(r => r.Restorable) ?? Selected.FirstOrDefault();
        if (row == null) { _vm.SetStatus("Select a file in the list first.", Severity.Info); return; }
        ShowRow(row);
    }

    private void ShowRow(ItemRow row)
    {
        foreach (var p in new[] { row.Restorable ? row.ReviewPath : "", row.RestoredPath, row.OriginalPath })
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) { ShellActions.RevealInExplorer(p); return; }
        if (!ShellActions.RevealInExplorer(row.OriginalPath))
            _vm.SetStatus("Neither the file nor its original folder could be found.", Severity.Caution, "Not found");
    }

    private void List_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) == null && List.SelectedItem is ItemRow row) ShowRow(row);
    }

    private static T? FindAncestor<T>(DependencyObject d) where T : DependencyObject
    {
        for (var cur = d; cur != null; cur = System.Windows.Media.VisualTreeHelper.GetParent(cur) ?? (cur as FrameworkContentElement)?.Parent)
            if (cur is T t) return t;
        return null;
    }

    private async void Reimport_Click(object sender, RoutedEventArgs e)
    {
        bool ok = ConfirmDialog.Ask(this, "Rebuild the history of moves?",
            "Every move writes a small record file next to the moved files. This reads those records and adds any move that is missing from the list (for example after the app's database was lost).\n\nIt only reads records and adds list entries; no file is moved.",
            "Rebuild");
        if (ok) await _vm.ReimportAsync();
    }

    private async void RestoreSelected_Click(object sender, RoutedEventArgs e) => await RestoreAsync(Selected.Where(r => r.Restorable).ToList());

    private async void RestoreBatch_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CollectionViewGroup { Name: BatchRow b })
            await RestoreAsync(_vm.Items.Where(r => r.Batch == b && r.Restorable).ToList());
    }

    private async Task RestoreAsync(IReadOnlyList<ItemRow> rows)
    {
        if (rows.Count == 0) { _vm.SetStatus("Select files that are still in the review folder first.", Severity.Info); return; }
        var ask = RestoreDialog.Ask(Owner, AppState.Services.Quarantine, rows.Select(r => r.Item).ToList());
        if (ask is not { } a || a.Items.Count == 0) return;
        await _vm.RestoreAsync(a.Items, a.Folder);
    }
}
