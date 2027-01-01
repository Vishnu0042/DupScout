using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Services;
using DupScout.App.Shell;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.App.Pages;

public sealed class CategoryRow
{
    public string Name { get; init; } = "";
    public Brush Color { get; init; } = Brushes.Gray;
    public string FilesText { get; init; } = "";
    public string BytesText { get; init; } = "";
    public string ShareText { get; init; } = "";
    public double Fraction { get; init; }
    public GridLength FillLen => new(Math.Max(0.0001, Fraction), GridUnitType.Star);
    public GridLength RestLen => new(Math.Max(0.0001, 1 - Fraction), GridUnitType.Star);
    public string Automation => $"{Name}: {FilesText}, {BytesText}, {ShareText} of scanned storage";
}

public static class CategoryPalette
{
    public static Color For(FileCategory c) => c switch
    {
        FileCategory.Image => System.Windows.Media.Color.FromRgb(0x4C, 0x8D, 0xF6),
        FileCategory.Video => System.Windows.Media.Color.FromRgb(0xA0, 0x6B, 0xEA),
        FileCategory.Audio => System.Windows.Media.Color.FromRgb(0xF2, 0x9D, 0x3D),
        FileCategory.Document => System.Windows.Media.Color.FromRgb(0x34, 0xB2, 0x7B),
        FileCategory.Archive => System.Windows.Media.Color.FromRgb(0xD9, 0x65, 0x8B),
        _ => System.Windows.Media.Color.FromRgb(0x8A, 0x94, 0xA6),
    };
    public static Brush BrushFor(FileCategory c) { var b = new SolidColorBrush(For(c)); b.Freeze(); return b; }
}

/// <summary>One line of "Recent scans" on Home.</summary>
public sealed class RecentScanRow
{
    public long Id { get; init; }
    public string When { get; init; } = "";
    public string Roots { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Reclaim { get; init; } = "";
    public string Outcome { get; init; } = "";
    public bool CanOpen { get; init; }
    public string Automation => $"Scan {When}: {Roots}. {Outcome}. {Summary}. Open results.";
}

public sealed partial class DashboardViewModel : ObservableObject
{
    [ObservableProperty] private bool _hasScan;
    [ObservableProperty] private bool _showEmpty;
    [ObservableProperty] private string _filesText = "-";
    [ObservableProperty] private string _bytesText = "-";
    [ObservableProperty] private string _exactText = "-";
    [ObservableProperty] private string _similarText = "-";
    [ObservableProperty] private string _reclaimText = "-";
    [ObservableProperty] private string _lastScanTitle = "No scan yet";
    [ObservableProperty] private string _lastScanDetail = "Start a scan to see what is taking up space.";
    [ObservableProperty] private string _lastScanWhen = "";
    [ObservableProperty] private string _lastScanRoots = "";
    [ObservableProperty] private string _scheduleSummary = "";
    [ObservableProperty] private bool _scanRunning;
    [ObservableProperty] private string _runTitle = "";
    [ObservableProperty] private string _runDetail = "";
    [ObservableProperty] private string _runPercent = "";
    [ObservableProperty] private double _runValue;
    [ObservableProperty] private bool _runIndeterminate = true;
    [ObservableProperty] private bool _canOpenLast;
    [ObservableProperty] private bool _tilesLoading;
    public bool ShowTileSkeleton => TilesLoading && Tiles.Count == 0;
    partial void OnTilesLoadingChanged(bool value) => OnPropertyChanged(nameof(ShowTileSkeleton));
    [ObservableProperty] private bool _hasRecent;

    // AI / hardware card (read only)
    [ObservableProperty] private string _aiHeadline = "";
    [ObservableProperty] private string _aiDetail = "";
    [ObservableProperty] private string _aiDevice = "";
    [ObservableProperty] private string _hwLine = "";
    [ObservableProperty] private bool _aiOn;

    public ObservableCollection<CategoryRow> Categories { get; } = new();
    public ObservableCollection<CategoryTile> Tiles { get; } = new();
    public ObservableCollection<RecentScanRow> Recent { get; } = new();
    public long LastScanId { get; private set; }
    private int _gen;

    public void Reload()
    {
        var svc = AppState.Services;
        DashboardStats d;
        try { d = svc.Store.GetDashboard(); }
        catch (Exception ex) { svc.Log.Error("Dashboard load failed", ex); return; }

        HasScan = d.LastScan != null;
        ShowEmpty = !HasScan && !ScanRunner.Instance.IsRunning;
        LastScanId = d.LastScan?.Id ?? 0;
        CanOpenLast = d.LastScan != null;
        FilesText = d.LastScan == null ? "-" : Fmt.Number(d.TotalFiles);
        BytesText = d.LastScan == null ? "-" : Fmt.Bytes(d.TotalBytes);
        ExactText = d.LastScan == null ? "-" : Fmt.Number(d.ExactGroups);
        SimilarText = d.LastScan == null ? "-" : Fmt.Number(d.SimilarGroups);
        ReclaimText = d.LastScan == null ? "-" : Fmt.Bytes(d.ReclaimableBytes);

        if (d.LastScan is { } s)
        {
            var dur = s.FinishedUtc is { } f ? Fmt.Duration(f - s.StartedUtc) : "not finished";
            LastScanTitle = Fmt.When(s.StartedUtc);
            LastScanWhen = Fmt.When(s.StartedUtc);
            LastScanRoots = Fmt.TrimMiddle(Fmt.ScanRoots(s.Roots), 70);
            LastScanDetail = $"{Fmt.FriendlyStatus(s.Status)} - took {dur}\n{LastScanRoots}";
        }
        else { LastScanTitle = "No scan yet"; LastScanWhen = ""; LastScanRoots = ""; LastScanDetail = "Start a scan to see what is taking up space."; }

        Categories.Clear();
        long total = d.ByCategory.Sum(k => k.Value.Bytes);
        foreach (var kv in d.ByCategory.OrderByDescending(k => k.Value.Bytes))
        {
            double frac = total > 0 ? (double)kv.Value.Bytes / total : 0;
            Categories.Add(new CategoryRow
            {
                Name = Fmt.CategoryName(kv.Key), Color = CategoryPalette.BrushFor(kv.Key),
                FilesText = $"{Fmt.Number(kv.Value.Files)} files", BytesText = Fmt.Bytes(kv.Value.Bytes),
                ShareText = frac.ToString("P0"), Fraction = frac,
            });
        }
        LoadRecent();
        UpdateSchedules();
        UpdateRun();
        UpdateAi();
        _ = LoadTilesAsync(LastScanId);
    }

    private void LoadRecent()
    {
        Recent.Clear();
        try
        {
            bool running = ScanRunner.Instance.IsRunning;
            int i = 0;
            foreach (var s in AppState.Services.Store.ListScans().Take(4))
            {
                bool interrupted = s.Status == "Running";
                Recent.Add(new RecentScanRow
                {
                    Id = s.Id, When = Fmt.When(s.StartedUtc), Roots = Fmt.TrimMiddle(Fmt.ScanRoots(s.Roots), 56),
                    Outcome = interrupted ? (running && i == 0 ? "Running now" : "Interrupted") : Fmt.FriendlyStatus(s.Status),
                    Summary = s.Status == "Completed" ? $"{s.ExactGroups} exact, {s.SimilarGroups} similar" : "No results",
                    Reclaim = s.Status == "Completed" ? Fmt.Bytes(s.Reclaimable) : "",
                    CanOpen = s.Status == "Completed",
                });
                i++;
            }
        }
        catch (Exception ex) { AppState.Services.Log.Error("Recent scans failed", ex); }
        HasRecent = Recent.Count > 0;
    }

    private async Task LoadTilesAsync(long scanId)
    {
        int gen = ++_gen;
        if (scanId <= 0) { Tiles.Clear(); TilesLoading = false; return; }
        TilesLoading = true;
        try
        {
            var tiles = await Task.Run(() => ResultsBreakdown.Load(scanId));
            if (gen != _gen) return;
            Tiles.Clear();
            foreach (var t in tiles) Tiles.Add(t);
            OnPropertyChanged(nameof(ShowTileSkeleton));
        }
        catch (Exception ex) { AppState.Services.Log.Error("Home categories failed", ex); }
        finally { if (gen == _gen) TilesLoading = false; }
    }

    public void UpdateAi()
    {
        try
        {
            var ai = AiStatus.Get();
            AiHeadline = ai.Headline; AiDetail = ai.Detail; AiDevice = ai.DeviceText; AiOn = ai.AnyInstalled;
            var h = HardwareInfo.Get();
            var ram = h.TotalRamBytes > 0 ? $", {Fmt.Bytes(h.TotalRamBytes)} memory" : "";
            HwLine = $"{h.LogicalCores} threads{ram}" + (ai.VramBytes > 0 ? $", {Fmt.Bytes(ai.VramBytes)} video memory" : "");
        }
        catch (Exception ex) { AppState.Services.Log.Warn("AI status failed: " + ex.Message); }
    }

    public void UpdateSchedules()
    {
        var all = AppState.Services.Settings.Schedules;
        var active = all.Where(x => x.Enabled).ToList();
        if (all.Count == 0) { ScheduleSummary = "No scheduled scans. You can save any scan setup as a schedule from the Scan page."; return; }
        var next = active.Select(a => (a, due: ScheduleService.Instance.NextDueUtc(a))).Where(x => x.due != null).OrderBy(x => x.due).FirstOrDefault();
        string nextText = next.a == null ? "" : next.due <= DateTime.UtcNow ? $" Next: {next.a.Name} (due now)." : $" Next: {next.a.Name} in {Fmt.Duration(next.due!.Value - DateTime.UtcNow)}.";
        ScheduleSummary = $"{active.Count} of {all.Count} scheduled scan{(all.Count == 1 ? "" : "s")} active.{nextText}";
    }

    public void UpdateRun()
    {
        var r = ScanRunner.Instance;
        ScanRunning = r.IsRunning;
        ShowEmpty = !HasScan && !r.IsRunning;
        if (!r.IsRunning) return;
        var p = r.Latest;
        RunTitle = r.CancelRequested ? "Stopping the scan..." : r.IsPaused ? "Scan paused" : "Scan in progress";
        RunIndeterminate = p == null || !p.OverallKnown;
        RunValue = (p?.Overall ?? 0) * 100;
        RunPercent = p is { OverallKnown: true } ? Math.Min(p.Overall, 0.99).ToString("P0") : "";
        RunDetail = p == null ? "Getting ready..." : $"{(p.PhaseTitle.Length > 0 ? p.PhaseTitle : Fmt.StageName(p.Stage))} - {Fmt.Number(p.FilesFound)} files found so far";
    }
}
