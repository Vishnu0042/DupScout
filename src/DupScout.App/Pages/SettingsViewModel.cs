using System.Collections.ObjectModel;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Services;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.App.Pages;

public enum ThemeChoice { System, Light, Dark }

public sealed record LicenseInfo(string Name, string License, string Note);

public sealed partial class ScheduleRow : ObservableObject
{
    public ScheduledScan Model { get; }
    private bool _loading = true;

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _everyHoursText = "24";
    [ObservableProperty] private string _lastRunText = "";
    [ObservableProperty] private string _nextText = "";
    [ObservableProperty] private bool _inTaskScheduler;
    [ObservableProperty] private string _taskMessage = "";

    public string Name => Model.Name;
    public string Roots => Fmt.TrimMiddle(string.Join(", ", Model.Options.Roots), 90);

    public ScheduleRow(ScheduledScan m) { Model = m; Refresh(); _loading = false; }

    public void Refresh()
    {
        bool was = _loading; _loading = true;
        Enabled = Model.Enabled;
        EveryHoursText = Model.EveryHours.ToString();
        LastRunText = Model.LastRunUtc is { } l ? "Last run: " + Fmt.When(l) : "Has not run yet";
        var next = ScheduleService.Instance.NextDueUtc(Model);
        NextText = !Model.Enabled ? "Paused" : next is { } n ? (n <= DateTime.UtcNow ? "Due now" : "Next run in " + Fmt.Duration(n - DateTime.UtcNow)) : "Starts counting once the app is open";
        InTaskScheduler = ScheduleService.Instance.IsInTaskScheduler(Model.Name);
        _loading = was;
    }

    partial void OnEnabledChanged(bool value)
    {
        if (_loading) return;
        Model.Enabled = value; ScheduleService.Instance.Save();
    }

    partial void OnEveryHoursTextChanged(string value)
    {
        if (_loading) return;
        if (int.TryParse(value.Trim(), out var h) && h >= 1 && h <= 24 * 365) { Model.EveryHours = h; ScheduleService.Instance.Save(); }
    }
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private bool _loading = true;

    [ObservableProperty] private ThemeChoice _theme = ThemeChoice.System;
    [ObservableProperty] private string _reviewFolder = "";
    [ObservableProperty] private bool _reviewFolderCloudWarning;
    [ObservableProperty] private string _toolsDir = "";
    [ObservableProperty] private string _ffmpegStatus = "";
    [ObservableProperty] private string _ffprobeStatus = "";
    [ObservableProperty] private bool _ffmpegOk;
    [ObservableProperty] private string _modelPath = "";
    [ObservableProperty] private bool _hasModel;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private PerformanceMode _perfMode = PerformanceMode.Balanced;
    [ObservableProperty] private GpuMode _gpuMode = GpuMode.Off;
    [ObservableProperty] private int _gpuAdapterIndex;
    [ObservableProperty] private string _perfText = "";
    public ObservableCollection<string> GpuAdapters { get; } = new();
    public bool IsManualGpu => GpuMode == GpuMode.Manual;
    public string ModelDescription => string.IsNullOrEmpty(ModelPath)
        ? "Not needed for finding copies. Import an ONNX image-embedding model to also list look-alike pictures as possible matches."
        : ModelPath;
    partial void OnModelPathChanged(string value) => OnPropertyChanged(nameof(ModelDescription));

    public ObservableCollection<ScheduleRow> Schedules { get; } = new();
    public bool HasSchedules => Schedules.Count > 0;

    public string DbPath => AppPaths.DbPath;
    public string LogDir => AppPaths.LogDir;
    public string ModelDir => AppPaths.ModelDir;
    public string DataDir => AppPaths.DataDir;
    public string SettingsPath => AppPaths.SettingsPath;

    public string VersionText { get; } = "Version " + (Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "1.0.0");

    public IReadOnlyList<LicenseInfo> Licenses { get; } = new[]
    {
        new LicenseInfo(".NET and Windows Presentation Foundation", "MIT", "Microsoft. The runtime and user interface framework."),
        new LicenseInfo("SQLite", "Public domain", "Stores the scan index on this computer."),
        new LicenseInfo("Microsoft.Data.Sqlite and SQLitePCLRaw", "MIT / Apache-2.0", "Database access for SQLite."),
        new LicenseInfo("PdfPig", "Apache-2.0", "Reads text from PDF files to compare documents."),
        new LicenseInfo("SharpCompress", "MIT", "Looks inside ZIP, 7z, RAR and other archives."),
        new LicenseInfo("CommunityToolkit.Mvvm", "MIT", "Helpers for the user interface code."),
        new LicenseInfo("System.IO.Hashing", "MIT", "Fast fingerprints (XxHash3) used to find identical files."),
        new LicenseInfo("ffmpeg (optional, not included)", "LGPL or GPL, depending on the build you install",
            "A separate program you can provide to compare videos and audio. DupScout only runs it as an external tool."),
    };

    public SettingsViewModel()
    {
        foreach (var g in HardwareInfo.Get().GpuAdapters) GpuAdapters.Add(g);
        Load(); _loading = false;
    }

    public string VersionShort { get; } = (Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "1.0.0");
    public string RuntimeText { get; } = $".NET {Environment.Version.Major}, {(Environment.Is64BitProcess ? "64-bit" : "32-bit")}";

    partial void OnPerfModeChanged(PerformanceMode value) { if (_loading) return; AppState.Services.Settings.LastScan.Performance.Mode = value; Save(); RefreshPerfText(); }
    partial void OnGpuModeChanged(GpuMode value) { OnPropertyChanged(nameof(IsManualGpu)); if (_loading) return; AppState.Services.Settings.LastScan.Performance.Gpu = value; Save(); }
    partial void OnGpuAdapterIndexChanged(int value) { if (_loading) return; AppState.Services.Settings.LastScan.Performance.GpuAdapterIndex = Math.Max(0, value); Save(); }

    private void RefreshPerfText()
    {
        var r = AppState.Services.Settings.LastScan.Performance.Resolve();
        PerfText = PerfMode == PerformanceMode.Custom
            ? $"Custom: {r.Threads} threads, {Fmt.Bytes(r.MemoryLimitMb * 1048576L)} working memory. Change the numbers under Advanced options on the Scan page."
            : $"Uses {r.Threads} worker threads and up to {Fmt.Bytes(r.MemoryLimitMb * 1048576L)} of working memory.";
    }

    public void Load()
    {
        _loading = true;
        var s = AppState.Services.Settings;
        Theme = Enum.TryParse<ThemeChoice>(s.Theme, true, out var t) ? t : ThemeChoice.System;
        ReviewFolder = s.EffectiveQuarantineRoot;
        var perf = s.LastScan.Performance;
        PerfMode = perf.Mode; GpuMode = perf.Gpu; GpuAdapterIndex = Math.Max(0, perf.GpuAdapterIndex);
        RefreshPerfText();
        ToolsDir = s.ToolsDir ?? "";
        ModelPath = s.OnnxModelPath ?? "";
        HasModel = !string.IsNullOrWhiteSpace(s.OnnxModelPath);
        RefreshTools();
        RefreshSchedules();
        _loading = false;
        UpdateCloudWarning();
    }

    partial void OnThemeChanged(ThemeChoice value)
    {
        if (_loading) return;
        AppState.Services.Settings.Theme = value.ToString();
        Save();
        App.ApplyTheme(value.ToString());
    }

    public void SetReviewFolder(string? path)
    {
        var s = AppState.Services.Settings;
        var before = s.EffectiveQuarantineRoot;
        s.QuarantineRoot = string.IsNullOrWhiteSpace(path) ? null : path;
        if (!string.Equals(before, s.EffectiveQuarantineRoot, StringComparison.OrdinalIgnoreCase) && !s.FormerReviewFolders.Contains(before, StringComparer.OrdinalIgnoreCase))
            s.FormerReviewFolders.Add(before);
        Save();
        AppState.Services.ApplySettings();
        ReviewFolder = s.EffectiveQuarantineRoot;
        UpdateCloudWarning();
        Notice = "Review folder updated. Files already moved stay where they are and can still be restored.";
        AppState.RaiseResultsChanged();
    }

    private void UpdateCloudWarning()
    {
        var p = ReviewFolder;
        string[] markers = { "onedrive", "dropbox", "google drive", "googledrive", "icloud", "box sync", "pcloud", "mega.nz" };
        ReviewFolderCloudWarning = markers.Any(m => p.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    public void SetToolsDir(string? path)
    {
        var s = AppState.Services.Settings;
        s.ToolsDir = string.IsNullOrWhiteSpace(path) ? null : path;
        Save();
        AppState.Services.ApplySettings();
        ToolsDir = s.ToolsDir ?? "";
        RefreshTools();
    }

    public void RefreshTools()
    {
        var t = AppState.Services.Tools;
        t.Configure(AppState.Services.Settings.ToolsDir);
        FfmpegOk = t.HasFfmpeg;
        FfmpegStatus = t.Ffmpeg != null ? "Found: " + t.Ffmpeg : "Not found";
        FfprobeStatus = t.Ffprobe != null ? "Found: " + t.Ffprobe : "Not found";
    }

    public void SetModel(string? path)
    {
        var s = AppState.Services.Settings;
        s.OnnxModelPath = string.IsNullOrWhiteSpace(path) ? null : path;
        Save();
        ModelPath = s.OnnxModelPath ?? "";
        HasModel = s.OnnxModelPath != null;
    }

    public void RefreshSchedules()
    {
        Schedules.Clear();
        foreach (var m in AppState.Services.Settings.Schedules) Schedules.Add(new ScheduleRow(m));
        OnPropertyChanged(nameof(HasSchedules));
    }

    public void RefreshScheduleStatus() { foreach (var r in Schedules) r.Refresh(); }

    public void Save()
    {
        try { AppState.Services.Settings.Save(); }
        catch (Exception ex) { Notice = "Could not save settings: " + ex.Message; AppState.Services.Log.Warn("Saving settings failed: " + ex.Message); }
    }
}
