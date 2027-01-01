using System.Windows;
using System.Windows.Controls;
using DupScout.App.Services;
using DupScout.App.Shell;

namespace DupScout.App.Pages;

public partial class ScanProgressPage : UserControl, IPageLifecycle
{
    private readonly ScanProgressViewModel _vm = new();
    private long _shownErrors = -1;

    public ScanProgressPage()
    {
        InitializeComponent();
        DataContext = _vm;
        ScanRunner.Instance.Changed += OnChanged;
        SystemMonitor.Instance.Sampled += OnSampled;
    }

    public void OnShown() { _vm.Refresh(); _vm.UpdateLoad(); RefreshErrors(true); }

    private void OnChanged()
    {
        if (!IsLoaded) return;
        _vm.Refresh();
        RefreshErrors(false);
    }

    private void OnSampled() { if (IsLoaded) _vm.UpdateLoad(); }

    private void RefreshErrors(bool force)
    {
        if (!ErrorsExpander.IsExpanded && !force) return;
        var errs = AppState.Services.Engine.RecentErrors;
        if (!force && errs.Count == _shownErrors) return;
        _shownErrors = errs.Count;
        var list = errs.Reverse().Take(200).ToList();
        ErrorList.ItemsSource = list;
        NoErrorsText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ErrorList.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Errors_Expanded(object sender, RoutedEventArgs e) => RefreshErrors(true);
    private void Pause_Click(object sender, RoutedEventArgs e) => ScanRunner.Instance.Pause();
    private void Resume_Click(object sender, RoutedEventArgs e) => ScanRunner.Instance.Resume();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (Dialogs.Confirm("Stop this scan?",
                "Do you want to stop scanning?\n\nNothing is lost: the work finished so far is saved, so the next scan of the same locations picks up where this one left off. " +
                "Your files are never changed by scanning."))
            ScanRunner.Instance.Cancel();
    }

    private void ViewResults_Click(object sender, RoutedEventArgs e) { AppState.Navigate?.Invoke("results"); }
    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string key) Navigation.OpenResults(key);
    }

    private void Another_Click(object sender, RoutedEventArgs e)
    {
        ScanRunner.Instance.Dismiss();
        AppState.Navigate?.Invoke("newscan");
    }
}
