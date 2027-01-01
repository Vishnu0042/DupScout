using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Services;
using DupScout.App.Shell.Logic;
using DupScout.Core.Models;

namespace DupScout.App.Shell;

public sealed class NavItem
{
    public NavItem(string key, string title, string glyph, string tip = "")
    { Key = key; Title = title; Glyph = glyph; Tip = tip.Length > 0 ? tip : title; }
    public string Key { get; }
    public string Title { get; }
    public string Glyph { get; }
    /// <summary>Tooltip (always the title, plus a shortcut hint when there is one).</summary>
    public string Tip { get; }
}

/// <summary>Implemented by pages that want to refresh their data every time they are shown.</summary>
public interface IPageLifecycle { void OnShown(); }

public sealed partial class ShellViewModel : ObservableObject
{
    public const double ExpandedWidth = 244, CollapsedWidth = 52;

    /// <summary>Main group of the rail.</summary>
    public ObservableCollection<NavItem> Items { get; } = new()
    {
        new("dashboard", "Home", "", "Home (Ctrl+1)"),
        new("newscan", "Scan", "", "Scan: find duplicates (Ctrl+2)"),
        new("results", "Results", "", "Results (Ctrl+3)"),
        new("photos", "Photos", "", "Photos (Ctrl+4)"),
        new("refsearch", "Find copies", "", "Find copies of a file (Ctrl+5)"),
        new("quarantine", "Review folder", "", "Review folder (Ctrl+6)"),
        new("history", "History", "", "Scan history (Ctrl+7)"),
        new("triage", "Sort files", "\uE8CB", "Sort files one by one (Ctrl+T)"),
    };

    /// <summary>Footer group of the rail.</summary>
    public ObservableCollection<NavItem> FooterItems { get; } = new()
    {
        new("models", "AI models", "", "AI models (Ctrl+8)"),
        new("settings", "Settings", "", "Settings (Ctrl+9)"),
    };

    public NavItem? Find(string key) => Items.Concat(FooterItems).FirstOrDefault(i => i.Key == key);

    [ObservableProperty] private NavItem? _selected;
    [ObservableProperty] private bool _isExpanded = true;

    // scan chip (rail) and status bar
    [ObservableProperty] private string _scanStatus = "No scan running";
    [ObservableProperty] private bool _chipVisible;
    [ObservableProperty] private double _chipValue;
    [ObservableProperty] private bool _chipIndeterminate = true;
    [ObservableProperty] private string _chipTitle = "";
    [ObservableProperty] private string _chipPhase = "";
    [ObservableProperty] private string _chipPercent = "";
    [ObservableProperty] private string _chipText = "";
    [ObservableProperty] private string _ffmpegText = "";
    [ObservableProperty] private bool _ffmpegOk;
    [ObservableProperty] private string _aiText = "";
    [ObservableProperty] private bool _aiOn;

    public double NavWidth => IsExpanded ? ExpandedWidth : CollapsedWidth;
    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(NavWidth));

    public void UpdateFromRunner(ScanRunner r)
    {
        var p = r.Latest;
        if (r.IsRunning)
        {
            ChipVisible = true;
            var phase = p == null ? "Getting ready" : p.PhaseTitle.Length > 0 ? p.PhaseTitle : Fmt.StageName(p.Stage);
            ChipTitle = r.CancelRequested ? "Stopping" : r.IsPaused ? "Paused" : "Scanning";
            ChipPhase = phase;
            ChipIndeterminate = p == null || !p.OverallKnown;
            ChipValue = (p?.Overall ?? 0) * 100;
            ChipPercent = p is { OverallKnown: true } ? Math.Min(p.Overall, 0.99).ToString("P0") : "";
            ChipText = ChipPercent.Length > 0 ? $"{phase} - {ChipPercent}" : phase;
            ScanStatus = p != null ? $"Scan running: {Fmt.Number(p.FilesFound)} files found" : "Scan starting";
        }
        else
        {
            ChipVisible = false;
            ScanStatus = r.Summary is { } s
                ? s.Cancelled ? "Last scan stopped early" : $"Last scan finished: {Fmt.Number(s.FilesIndexed)} files"
                : r.FailureMessage != null ? "Last scan did not finish" : "No scan running";
        }
    }

    public void UpdateTools()
    {
        var t = AppState.Services.Tools;
        t.Configure(AppState.Services.Settings.ToolsDir);   // forget the cached lookup so a newly installed ffmpeg is noticed
        FfmpegOk = t.HasFfmpeg;
        FfmpegText = FfmpegOk ? "ffmpeg ready" : "ffmpeg missing";
        try
        {
            var ai = AiStatus.Get();
            AiOn = ai.AnyInstalled;
            AiText = !ai.AnyInstalled ? "AI: off" : ai.DeviceText.StartsWith("GPU") ? "AI: GPU (verified)" : ai.DeviceText.StartsWith("CPU only") ? "AI: CPU only" : ai.DeviceText.StartsWith("CPU") ? "AI: CPU" : ai.DeviceText.StartsWith("Dedicated GPU unavailable") ? "AI: GPU unavailable" : "AI: idle";
        }
        catch { AiOn = false; AiText = "AI: off"; }
    }
}
