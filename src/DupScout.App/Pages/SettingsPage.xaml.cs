using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using DupScout.App.Services;
using DupScout.App.Shell;
using DupScout.Core.Infrastructure;

namespace DupScout.App.Pages;

public partial class SettingsPage : UserControl, IPageLifecycle
{
    private readonly SettingsViewModel _vm = new();

    public SettingsPage()
    {
        InitializeComponent();
        DataContext = _vm;
        ScheduleService.Instance.Changed += () => { if (IsLoaded) _vm.RefreshScheduleStatus(); };
    }

    public void OnShown()
    {
        _vm.Notice = "";
        _vm.Load();
        _ = ScheduleService.Instance.RefreshRegisteredAsync();
    }

    private void Notice_Closed(object? sender, EventArgs e) => _vm.Notice = "";

    private Window? Owner => Window.GetWindow(this);
    private static ScheduleRow? Row(object sender) => (sender as FrameworkElement)?.DataContext as ScheduleRow;

    // ---- review folder ----
    private void ChooseReview_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose the review folder", InitialDirectory = Directory.Exists(_vm.ReviewFolder) ? _vm.ReviewFolder : null };
        if (dlg.ShowDialog(Owner) == true) _vm.SetReviewFolder(dlg.FolderName);
    }
    private void DefaultReview_Click(object sender, RoutedEventArgs e) => _vm.SetReviewFolder(null);
    private void OpenReview_Click(object sender, RoutedEventArgs e) => Dialogs.OpenFolder(_vm.ReviewFolder);

    // ---- tools ----
    private void ChooseTools_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose the folder that contains ffmpeg.exe and ffprobe.exe" };
        if (dlg.ShowDialog(Owner) == true) _vm.SetToolsDir(dlg.FolderName);
    }
    private void ClearTools_Click(object sender, RoutedEventArgs e) => _vm.SetToolsDir(null);
    private void CheckTools_Click(object sender, RoutedEventArgs e) => _vm.RefreshTools();

    // ---- schedules ----
    private async void RegisterTask_Click(object sender, RoutedEventArgs e)
    {
        if (Row(sender) is not { } row) return;
        row.TaskMessage = "Working...";
        var (ok, msg) = await ScheduleService.Instance.RegisterTaskAsync(row.Model);
        row.TaskMessage = ok ? msg : "Could not register: " + msg;
        row.Refresh();
    }

    private async void UnregisterTask_Click(object sender, RoutedEventArgs e)
    {
        if (Row(sender) is not { } row) return;
        var (ok, msg) = await ScheduleService.Instance.UnregisterTaskAsync(row.Model.Name);
        row.TaskMessage = ok ? msg : "Could not remove: " + msg;
        row.Refresh();
    }

    private async void RemoveSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (Row(sender) is not { } row) return;
        if (!Dialogs.Confirm("Remove this schedule?", $"\"{row.Name}\" will no longer run automatically. Past scan results are kept.")) return;
        await ScheduleService.Instance.RemoveAsync(row.Model);
        _vm.RefreshSchedules();
    }

    // ---- AI model ----
    private void AiModels_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("models");
    private void Performance_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("performance");

    private void ImportModel_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Choose an ONNX model", Filter = "ONNX model (*.onnx)|*.onnx", CheckFileExists = true };
        if (dlg.ShowDialog(Owner) != true) return;
        try
        {
            var dest = System.IO.Path.Combine(AppPaths.ModelDir, System.IO.Path.GetFileName(dlg.FileName));
            if (!string.Equals(System.IO.Path.GetFullPath(dlg.FileName), System.IO.Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                File.Copy(dlg.FileName, dest, overwrite: true);
            _vm.SetModel(dest);
            _vm.Notice = "Model imported (copied into DupScout's own models folder).";
        }
        catch (Exception ex) { Dialogs.Warn("Could not import the model", ex.Message); }
    }

    private void RemoveModel_Click(object sender, RoutedEventArgs e)
    {
        _vm.SetModel(null);   // un-select only; the app never deletes files (the copy stays in the models folder)
        _vm.Notice = "Model no longer used. Its copy remains in the models folder; remove it in File Explorer if you wish.";
    }

    // ---- index ----
    private void ClearIndex_Click(object sender, RoutedEventArgs e)
    {
        if (ScanRunner.Instance.IsRunning) { Dialogs.Info("A scan is running", "Stop the running scan before clearing the index."); return; }
        if (!Dialogs.Confirm("Clear the scan index and cache?",
                "This forgets all scan results, history and cached fingerprints on this computer, and deletes the older copies of DupScout's database (made before updates, or set aside when it was found damaged), with anything only they hold. The next scan will take longer because it starts from scratch.\n\n" +
                "Your original files are not touched. Files you moved to the review folder stay there and can still be restored. Albums, people names and your corrections are kept, including which photos they refer to.\n\nClear it now?")) return;
        try
        {
            bool wiped = AppState.Services.Store.ClearIndex();
            AppState.CurrentScanId = 0;
            AppState.RaiseResultsChanged();
            _vm.Notice = "The index and cache were cleared.";
            if (!wiped) Dialogs.Warn("The index was cleared, but not completely wiped", "Some of the cleared data may still be readable in files on disk. Close other DupScout windows and programs that use its data folder, make sure the disk is not full, and clear the index again.");
        }
        catch (Exception ex) { Dialogs.Warn("Could not clear the index", ex.Message); }
    }

    // ---- folders ----
    private void OpenPath_Click(object sender, RoutedEventArgs e)
    {
        switch ((sender as FrameworkElement)?.Tag as string)
        {
            case "data": Dialogs.OpenFolder(_vm.DataDir); break;
            case "logs": Dialogs.OpenFolder(_vm.LogDir); break;
            case "models": Dialogs.OpenFolder(_vm.ModelDir); break;
            case "db": Dialogs.RevealFile(_vm.DbPath); break;
        }
    }
}
