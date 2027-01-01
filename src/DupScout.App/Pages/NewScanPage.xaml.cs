using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using DupScout.App.Services;
using DupScout.App.Shell;

namespace DupScout.App.Pages;

public partial class NewScanPage : UserControl, IPageLifecycle
{
    private readonly NewScanViewModel _vm = new();

    public NewScanPage()
    {
        InitializeComponent();
        DataContext = _vm;
        ScanRunner.Instance.Changed += () => { if (_vm.ScanRunning != ScanRunner.Instance.IsRunning) _vm.RefreshEnvironment(); };
        Unloaded += (_, _) => _vm.Persist();
        if (Environment.GetEnvironmentVariable("DUPSCOUT_EXPAND") == "1")
            foreach (var x in new[] { AdvancedExpander, KindsExpander, FiltersExpander, SimilarityExpander, PerformanceExpander, ScheduleExpander, DrivesExpander }) x.IsExpanded = true;
    }

    public void OnShown()
    {
        _vm.SyncPerformanceFromSettings();
        _vm.RefreshEnvironment();
        _ = _vm.RefreshDrivesAsync();
        // folders dropped on the Home page (or the window) arrive here
        foreach (var f in Navigation.TakePendingFolders()) Report(_vm.AddRoot(f));
    }

    private void Report(string? problem)
    {
        if (problem != null) Dialogs.Warn("Cannot add this location", problem);
    }

    private void AddDrive_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is DriveRow d) Report(_vm.AddRoot(d.Path));
    }

    private void AddFolders_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose folders to scan", Multiselect = true };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            foreach (var f in dlg.FolderNames) Report(_vm.AddRoot(f));
    }

    private void QuickPick_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is QuickPick q) Report(_vm.TogglePick(q));
    }

    private void RefreshDrives_Click(object sender, RoutedEventArgs e) => _ = _vm.RefreshDrivesAsync();

    private void RemoveRoot_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is RootRow r) _vm.RemoveRoot(r);
    }

    private void AddExclude_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose folders to skip", Multiselect = true };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            foreach (var f in dlg.FolderNames) _vm.AddExclude(f);
    }

    private void RemoveExclude_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is string s) _vm.ExcludeFolders.Remove(s);
    }

    private void Preset_Click(object sender, RoutedEventArgs e) => _vm.SetExtensionPreset((string)((FrameworkElement)sender).Tag);
    private void ResetSimilarity_Click(object sender, RoutedEventArgs e) => _vm.ResetSimilarity();

    private void SaveSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(_vm.ScheduleHours.Trim(), out var hours) || hours < 1 || hours > 24 * 365)
        { _vm.ScheduleMessage = "Enter a whole number of hours between 1 and 8760."; return; }
        var name = ScheduleService.Instance.Add(_vm.ScheduleName, hours, _vm.BuildOptions());
        _vm.ScheduleMessage = $"Saved \"{name}\": runs every {hours} hour{(hours == 1 ? "" : "s")} while DupScout is open. Manage it in Settings.";
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        _vm.UpdateValidation();
        if (!_vm.CanStart) return;
        var missing = _vm.Roots.Where(r => !Directory.Exists(r.Path)).Select(r => r.Path).ToList();
        if (missing.Count > 0)
        {
            Dialogs.Warn("Some locations are not available", "These locations cannot be reached right now:\n\n" + string.Join("\n", missing) + "\n\nRemove them or reconnect the drive, then try again.");
            return;
        }
        _vm.Persist();
        if (ScanRunner.Instance.Start(_vm.BuildOptions(), "Manual scan")) AppState.Navigate?.Invoke("progress");
    }

    // ---------- drag & drop ----------
    private static bool HasFolders(IDataObject d) => d.GetDataPresent(DataFormats.FileDrop);

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = HasFolders(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void SetDropHighlight(bool on) =>
        DropRect.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, on ? "AccentFillColorDefaultBrush" : "ControlStrongStrokeColorDefaultBrush");
    private void Page_DragEnter(object sender, DragEventArgs e) { if (HasFolders(e.Data)) SetDropHighlight(true); }
    private void Page_DragLeave(object sender, DragEventArgs e) => SetDropHighlight(false);

    private void Page_Drop(object sender, DragEventArgs e)
    {
        SetDropHighlight(false);
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        var skipped = new List<string>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p)) Report(_vm.AddRoot(p));
            else skipped.Add(System.IO.Path.GetFileName(p));
        }
        if (skipped.Count > 0)
            Dialogs.Info("Folders only", "DupScout scans folders and drives, so these files were not added:\n\n" + string.Join("\n", skipped.Take(8)) + "\n\nDrop the folder that contains them instead.");
        e.Handled = true;
    }
}
