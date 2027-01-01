using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DupScout.App.Controls;
using DupScout.App.Photos.Logic;
using DupScout.App.Services;
using DupScout.Core.Ai;
using Microsoft.Win32;

namespace DupScout.App.Photos;

public sealed record PhaseVm(string Title, string Glyph, Brush Brush, FontWeight Weight, string Detail);

/// <summary>Library: photo folders, what to look for (each tied to the model it needs, named from the catalogue), the analysis with its phases, and what is already indexed.</summary>
public partial class PhotosPage
{
    private readonly DispatcherTimer _pump = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool _pumpHooked;

    // ---------- folders ----------
    private void AddFolders_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose folders with your photos", Multiselect = true };
        if (dlg.ShowDialog() != true) return;
        foreach (var f in dlg.FolderNames) if (!Roots.Contains(f, StringComparer.OrdinalIgnoreCase)) Svc.Settings.PhotoFolders.Add(f);
        Svc.Settings.Save(); RefreshSetup(); _ = ReloadAsync();
    }
    private void ClearFolders_Click(object s, RoutedEventArgs e) { Svc.Settings.PhotoFolders.Clear(); Svc.Settings.Save(); RefreshSetup(); _ = ReloadAsync(); }
    private void RemoveFolder_Click(object s, RoutedEventArgs e)
    {
        if (((FrameworkElement)s).Tag is string f) { Svc.Settings.PhotoFolders.RemoveAll(x => string.Equals(x, f, StringComparison.OrdinalIgnoreCase)); Svc.Settings.Save(); RefreshSetup(); _ = ReloadAsync(); }
    }

    // ---------- what to look for ----------
    private void SetRow(SettingRow row, CheckBox chk, Badge badge, ModelRole role, string title)
    {
        var m = PhotoBrowse.ModelFor(role)!; bool has = Svc.Photos.Has(role);
        row.Title = title;
        row.Description = $"{PhotoBrowse.ShortName(m)} ({PhotoBrowse.SizeText(m)}): {PhotoBrowse.FeatureOf(role)}.";
        badge.Kind = has ? Severity.Success : Severity.Caution; badge.Glyph = has ? "" : ""; badge.Content = has ? "Model installed" : "Model not installed";
        chk.IsEnabled = has && !PhotoIndexJob.IsRunning;
        if (!has) chk.IsChecked = false; else if (chk.Tag == null) { chk.IsChecked = true; chk.Tag = "set"; }
    }

    private void RefreshSetup()
    {
        FolderList.ItemsSource = Roots.ToList(); NoFolders.Visibility = Roots.Count == 0 ? Visibility.Visible : Visibility.Collapsed; ClearFoldersBtn.Visibility = Roots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SetRow(RowSimilar, ChkSimilar, BadgeSimilar, ModelRole.SimilarPhotos, "Photos that look alike");
        SetRow(RowText, ChkText, BadgeText, ModelRole.TextSearch, "Search by description and kind");
        SetRow(RowObjects, ChkObjects, BadgeObjects, ModelRole.Objects, "People, pets and things");
        var missing = new[] { ModelRole.SimilarPhotos, ModelRole.TextSearch, ModelRole.Objects }.Where(r => !Svc.Photos.Has(r)).ToList();
        ModelsHint.Text = missing.Count == 0 ? "" : string.Join(" ", missing.Select(PhotoBrowse.InstallHint)) + " Each model switches on one feature; the rest keeps working without it.";
        ModelsHint.Visibility = OpenModelsBtn.Visibility = missing.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        StatGrid.Children.Clear();
        void Tile(string label, int n, string caption, bool accent = false) => StatGrid.Children.Add(new StatTile { Label = label, Value = n.ToString("N0"), Caption = caption, IsAccent = accent, Margin = new Thickness(6) });
        Tile("Photos found", _stats.Photos, Roots.Count == 0 ? "choose folders first" : "in your folders", true);
        Tile("Look alike", _stats.Similar, _stats.Photos == 0 ? "" : $"of {_stats.Photos:N0} photos");
        Tile("Search and kinds", _stats.Text, _stats.Photos == 0 ? "" : $"of {_stats.Photos:N0} photos");
        Tile("People, pets, things", _stats.Objects, _stats.Photos == 0 ? "" : $"of {_stats.Photos:N0} photos");
        StatGrid.Columns = 4;
        UpdateIndexUi();
    }

    // ---------- start / stop ----------
    private void IndexToggle_Click(object s, RoutedEventArgs e)
    {
        if (PhotoIndexJob.IsRunning) { PhotoIndexJob.Cancel(); UpdateIndexUi(); return; }
        if (Roots.Count == 0) { SetSection(Section.Library); Dialogs.Info("Choose folders first", "Add the folders that hold your photos, then press Analyse photos."); return; }
        if (!_inited) return;
        _ = RunIndex(new IndexOptions(ChkSimilar.IsChecked == true && ChkSimilar.IsEnabled, ChkText.IsChecked == true && ChkText.IsEnabled, ChkObjects.IsChecked == true && ChkObjects.IsEnabled, Svc.Settings.PeopleFeaturesEnabled && (Svc.Photos.Has(ModelRole.FaceRecognition) || Svc.Photos.Has(ModelRole.Faces)), Quality: true));
    }

    private void StripDetails_Click(object s, RoutedEventArgs e) => SetSection(Section.Library);

    private Task RunIndex(IndexOptions what)
    {
        if (!what.Similar && !what.Text && !what.Objects && !what.Faces && !what.Quality)
        {
            SetSection(Section.Library); Dialogs.Info("Nothing to analyse", "Switch on at least one thing to look for. Each one needs its model: " + string.Join(" ", new[] { ModelRole.SimilarPhotos, ModelRole.TextSearch, ModelRole.Objects }.Where(r => !Svc.Photos.Has(r)).Select(PhotoBrowse.InstallHint)));
            return Task.CompletedTask;
        }
        if (!PhotoIndexJob.Start(what, Roots)) { Dialogs.Info("Cannot start", "Choose folders first, and make sure the model for what you ticked is installed (AI models)."); return Task.CompletedTask; }
        UpdateIndexUi();
        return Task.CompletedTask;
    }

    private void OnIndexFinished()
    {
        UpdateIndexUi();
        _ = ReloadAsync();
        if (_section == Section.People && _pplFilter == "who") _who.Refresh(regroup: PhotoIndexJob.Options?.Faces == true && PhotoIndexJob.Summary != null);
    }

    // ---------- progress ----------
    private void EnsurePump()
    {
        if (!_pumpHooked) { _pump.Tick += (_, _) => { PhotoIndexJob.Pump(); UpdateIndexUi(); }; _pumpHooked = true; }
        if (PhotoIndexJob.IsRunning && !_pump.IsEnabled) _pump.Start();
        if (!PhotoIndexJob.IsRunning && _pump.IsEnabled) _pump.Stop();
    }

    private Brush Res(string key) => (Brush)(TryFindResource(key) ?? Brushes.Gray);

    private static string Eta(TimeSpan t) => t.TotalSeconds < 45 ? "less than a minute left" : t.TotalMinutes < 90 ? $"about {Math.Max(1, (int)Math.Round(t.TotalMinutes))} min left" : $"about {t.TotalHours:0.#} h left";

    /// <summary>Header button, strip (all sections) and the analysis card (Library) from the one job.</summary>
    private void UpdateIndexUi()
    {
        EnsurePump();
        bool run = PhotoIndexJob.IsRunning; var t = PhotoIndexJob.Tracker;
        bool analysedBefore = _stats.Similar + _stats.Text + _stats.Objects > 0;
        string idle = analysedBefore ? "Update analysis" : "Analyse photos";
        HeaderIndexText.Text = run ? (PhotoIndexJob.IsStopping ? "Stopping..." : "Stop analysing") : idle;
        HeaderIndexGlyph.Text = run ? "" : ""; HeaderIndexBtn.IsEnabled = !PhotoIndexJob.IsStopping;
        SetupIndexBtn.Content = run ? (PhotoIndexJob.IsStopping ? "Stopping..." : "Stop") : idle; SetupIndexBtn.IsEnabled = !PhotoIndexJob.IsStopping;
        AutomationProperties.SetName(HeaderIndexBtn, HeaderIndexText.Text); AutomationProperties.SetName(SetupIndexBtn, SetupIndexBtn.Content.ToString());
        SetupIndexBtn.Style = (Style)FindResource(run ? "SecondaryButton" : "PrimaryButton"); HeaderIndexBtn.Style = (Style)FindResource(run ? "SecondaryButton" : "PrimaryButton");
        foreach (var c in new[] { ChkSimilar, ChkText, ChkObjects }) if (run) c.IsEnabled = false;
        StripStop.IsEnabled = !PhotoIndexJob.IsStopping;

        IndexStrip.Visibility = run ? Visibility.Visible : Visibility.Collapsed;
        PhaseList.Visibility = CurrentFile.Visibility = SetupBar.Visibility = run ? Visibility.Visible : Visibility.Collapsed;
        if (run && t != null)
        {
            var stepNo = Math.Max(1, t.StepIndex); int steps = Math.Max(1, t.Plan.Count - 1);
            string stage = t.Stage == IndexTracker.Listing ? "Listing the pictures in your folders" : t.Stage;
            string counts = t.StageKnown ? $"{t.Done:N0} of {t.Total:N0}" : "";
            string rate = t.Rate is { } r && r > 0 ? (r >= 10 ? $"{r:0} photos/s" : $"{r:0.0} photos/s") : "";
            string eta = t.Eta is { } e ? Eta(e) : "";
            string full = PhotoIndexJob.Engines.Count > 0 ? string.Join("   |   ", PhotoIndexJob.Engines) : ""; string dev = PhotoBrowse.DeviceSummary(PhotoIndexJob.Engines); string device = dev.Length > 0 ? "using the " + dev : "";
            StripText.Text = PhotoIndexJob.IsStopping ? "Stopping... what is finished is kept" : t.Stage == IndexTracker.Listing ? "Analysing photos: " + stage + "..." : $"Analysing photos: step {stepNo} of {steps}, {stage}";
            StripSub.Text = string.Join("  -  ", new[] { counts, rate, eta, device }.Where(x => x.Length > 0));
            var overall = t.Overall; StripBar.IsIndeterminate = overall == null; SetupBar.IsIndeterminate = overall == null;
            if (overall != null) { StripBar.Maximum = SetupBar.Maximum = 100; StripBar.Value = SetupBar.Value = overall.Value * 100; }
            SetupStatus.Text = StripText.Text; SetupSub.Text = "You can stop at any time. Finished photos are kept and the next run continues with the rest. The window stays usable while this runs.";
            PhaseList.ItemsSource = t.Plan.Select(p =>
            {
                var st = t.StateOf(p);
                string title = p == IndexTracker.Listing ? "Listing the pictures" : p;
                string detail = st == StageState.Done ? "Done" : st == StageState.Waiting ? "Waiting" : p == IndexTracker.Listing ? "Counting..." : t.StageKnown ? counts + (rate.Length > 0 ? "  -  " + rate : "") + (eta.Length > 0 ? "  -  " + eta : "") : "Getting ready...";
                return new PhaseVm(title, st == StageState.Done ? "" : st == StageState.Running ? "" : "", Res(st == StageState.Done ? "SystemFillColorSuccessBrush" : st == StageState.Running ? "AccentFillColorDefaultBrush" : "TextFillColorTertiaryBrush"),
                    st == StageState.Running ? FontWeights.SemiBold : FontWeights.Normal, detail);
            }).ToList();
            CurrentFile.Text = t.Current != null ? System.IO.Path.GetFileName(t.Current) : "";
            DeviceText.Text = full.Length > 0 ? "Running on: " + full : "Choosing the processor or graphics card for each model...";
            NotesText.Text = ""; DeviceText.Visibility = Visibility.Visible; NotesText.Visibility = Visibility.Collapsed;
            return;
        }
        // idle
        var sum = PhotoIndexJob.Summary; var err = PhotoIndexJob.Error;
        if (err != null) { SetupStatus.Text = "The analysis could not finish"; SetupSub.Text = err + " Your photos were not changed."; DeviceText.Text = ""; NotesText.Text = ""; }
        else if (PhotoIndexJob.WasStopped) { SetupStatus.Text = "Stopped"; SetupSub.Text = "What was finished is kept. Press Update analysis to continue with the rest."; DeviceText.Text = ""; NotesText.Text = ""; }
        else if (sum != null)
        {
            SetupStatus.Text = $"Done: {sum.Photos:N0} photos";
            SetupSub.Text = $"{sum.NewlyAnalysed:N0} new analyses, {sum.FromCache:N0} already known" + (sum.Failed > 0 ? $", {sum.Failed:N0} could not be read" : "") + ".";
            DeviceText.Text = sum.Engines.Count > 0 ? "Ran on: " + string.Join("  |  ", sum.Engines) : "";
            NotesText.Text = string.Join("\n", sum.Notes);
        }
        else
        {
            bool none = _stats.Photos == 0;
            SetupStatus.Text = Roots.Count == 0 ? "Choose your photo folders to begin" : analysedBefore ? "Your photos are analysed" : none ? "Not analysed yet" : "Not analysed yet";
            SetupSub.Text = Roots.Count == 0 ? "Then press Analyse photos. Nothing runs until you do." : analysedBefore ? "New or changed photos are picked up the next time you press Update analysis." : "Analysing reads each picture once and saves small summaries on this computer. Nothing runs until you press the button.";
            DeviceText.Text = ""; NotesText.Text = "";
        }
        DeviceText.Visibility = DeviceText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        NotesText.Visibility = NotesText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
