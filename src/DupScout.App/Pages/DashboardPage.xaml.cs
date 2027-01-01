using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DupScout.App.Services;
using DupScout.App.Shell;

namespace DupScout.App.Pages;

public partial class DashboardPage : UserControl, IPageLifecycle
{
    private readonly DashboardViewModel _vm = new();

    public DashboardPage()
    {
        InitializeComponent();
        DataContext = _vm;
        _vm.Categories.CollectionChanged += (_, _) => RebuildStackedBar();
        StackedBarHost.SizeChanged += (_, e) => StackedBarHost.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 6, 6);
        AppState.ResultsChanged += OnResultsChanged;
        ScanRunner.Instance.Changed += OnRunnerChanged;
        ScheduleService.Instance.Changed += OnScheduleChanged;
    }

    public void OnShown() => _vm.Reload();

    private void OnResultsChanged() { if (IsLoaded) _vm.Reload(); }
    private void OnRunnerChanged() { if (IsLoaded) { _vm.UpdateRun(); } }
    private void OnScheduleChanged() { if (IsLoaded) _vm.UpdateSchedules(); }

    private void RebuildStackedBar()
    {
        StackedBar.Children.Clear();
        StackedBar.ColumnDefinitions.Clear();
        int i = 0;
        foreach (var c in _vm.Categories)
        {
            StackedBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, c.Fraction), GridUnitType.Star) });
            var seg = new Border { Background = c.Color, Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0), ToolTip = $"{c.Name}: {c.BytesText} ({c.ShareText})" };
            Grid.SetColumn(seg, i++);
            StackedBar.Children.Add(seg);
        }
    }

    // ---- drop feedback (the window itself handles the drop and starts the scan flow) ----
    private static bool HasFiles(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop);
    private void Page_DragEnter(object sender, DragEventArgs e) { if (HasFiles(e)) DropOverlay.Visibility = Visibility.Visible; }
    private void Page_DragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;
    private void Page_PreviewDrop(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    private void History_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("history");
    private void NewScan_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("newscan");
    private void ViewProgress_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("progress");
    private void ManageSchedules_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("settings");
    private void Models_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("models");
    private void AllResults_Click(object sender, RoutedEventArgs e) => OpenScan(_vm.LastScanId, "results");
    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.LastScanId <= 0 || (sender as FrameworkElement)?.Tag is not string key) return;
        OpenScan(_vm.LastScanId, key);
    }

    private void Recent_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is long id && id > 0) OpenScan(id, "results");
    }

    private void OpenLast_Click(object sender, RoutedEventArgs e) => OpenScan(_vm.LastScanId, "results");

    private static void OpenScan(long id, string category)
    {
        if (id <= 0) return;
        if (AppState.CurrentScanId != id) { AppState.CurrentScanId = id; AppState.RaiseResultsChanged(); }
        Navigation.OpenResults(category);
    }
}
