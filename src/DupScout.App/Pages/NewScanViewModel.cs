using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Pages.Logic;
using DupScout.App.Services;
using DupScout.Core.Models;
using DupScout.Core.Scanning;

namespace DupScout.App.Pages;

public sealed class DriveRow
{
    public string Path { get; init; } = "";
    public string Title { get; init; } = "";
    public string Kind { get; init; } = "";
    public string SpaceText { get; init; } = "";
    public double UsedPercent { get; init; }
    public string Glyph { get; init; } = "";
}

public sealed class RootRow
{
    public string Path { get; init; } = "";
    public string Note { get; init; } = "";
    public bool HasNote => Note.Length > 0;
    public bool IsDrive { get; init; }
    public string Glyph => IsDrive ? "\uEDA2" : "\uE8B7";
}

/// <summary>A one-click starting point (Pictures, Downloads, ...). <see cref="IsAdded"/> flips when the folder is in the scan list.</summary>
public sealed partial class QuickPick : ObservableObject
{
    public string Title { get; init; } = "";
    public string Path { get; init; } = "";
    public string Glyph { get; init; } = "\uE8B7";
    [ObservableProperty] private bool _isAdded;
    public string Automation => IsAdded ? $"{Title} folder, added. Click to take it out of the scan." : $"{Title} folder. Click to add it to the scan.";
    partial void OnIsAddedChanged(bool value) => OnPropertyChanged(nameof(Automation));
}

public sealed partial class NewScanViewModel : ObservableObject
{
    public ObservableCollection<DriveRow> Drives { get; } = new();
    public ObservableCollection<RootRow> Roots { get; } = new();
    public ObservableCollection<string> ExcludeFolders { get; } = new();
    public ObservableCollection<string> GpuAdapters { get; } = new();

    // filters
    [ObservableProperty] private string _excludePatternsText = "";
    [ObservableProperty] private string _includeExtensionsText = "";
    [ObservableProperty] private string _minSizeKb = "1";
    [ObservableProperty] private string _maxSizeMb = "0";
    [ObservableProperty] private bool _includeHidden;
    [ObservableProperty] private bool _excludeSystemFolders = true;
    [ObservableProperty] private bool _followReparsePoints;

    // what to find: three friendly presets over the five switches below
    private bool _syncingPreset;
    [ObservableProperty] private ScanPreset _preset = ScanPreset.Everything;

    // categories
    [ObservableProperty] private bool _analyzeImages = true;
    [ObservableProperty] private bool _analyzeVideos = true;
    [ObservableProperty] private bool _analyzeAudio = true;
    [ObservableProperty] private bool _analyzeDocuments = true;
    [ObservableProperty] private bool _analyzeArchives = true;

    // similarity
    [ObservableProperty] private double _imageHamming = 8;
    [ObservableProperty] private bool _detectCrops = true;
    [ObservableProperty] private bool _detectRotations = true;
    [ObservableProperty] private double _videoPercent = 85;
    [ObservableProperty] private double _audioPercent = 80;
    [ObservableProperty] private double _documentPercent = 80;

    // performance
    [ObservableProperty] private PerformanceMode _mode = PerformanceMode.Balanced;
    [ObservableProperty] private double _threads = 4;
    [ObservableProperty] private double _memoryMb = 2048;
    [ObservableProperty] private double _concurrentFiles = 4;
    [ObservableProperty] private double _externalProcesses = 1;
    [ObservableProperty] private GpuMode _gpu = GpuMode.Off;
    [ObservableProperty] private int _gpuAdapterIndex;
    [ObservableProperty] private string _resolvedText = "";
    /// <summary>5.1.3: hard-disk friendly reading (one file at a time). Ticked automatically, visibly, when a chosen folder is on a hard disk, unless the user changed it.</summary>
    [ObservableProperty] private bool _hddFriendly;
    [ObservableProperty] private string _hddNote = "";
    private bool _hddSetByCode, _hddUserChoice;

    // schedule
    [ObservableProperty] private string _scheduleName = "Scheduled scan";
    [ObservableProperty] private string _scheduleHours = "24";
    [ObservableProperty] private string _scheduleMessage = "";

    // validation / environment
    [ObservableProperty] private string _startDisabledReason = "";
    [ObservableProperty] private bool _hasFfmpeg;
    [ObservableProperty] private bool _scanRunning;

    public ObservableCollection<QuickPick> QuickPicks { get; } = new();
    public int CoreCount { get; } = Environment.ProcessorCount;
    public FindFlags Flags => new(AnalyzeImages, AnalyzeVideos, AnalyzeAudio, AnalyzeDocuments, AnalyzeArchives);
    public string PresetTitle => Preset == ScanPreset.Custom ? "Custom" : ScanPresets.Title(Preset);
    public string PresetDescription => ScanPresets.Description(Preset);
    public string SummaryLocations => Roots.Count switch { 0 => "No folders chosen yet", 1 => Fmt.TrimMiddle(Roots[0].Path, 60), _ => $"{Roots.Count} locations: " + Fmt.TrimMiddle(string.Join(", ", Roots.Take(2).Select(r => System.IO.Path.GetFileName(r.Path.TrimEnd('\\')) is { Length: > 0 } n ? n : r.Path)) + (Roots.Count > 2 ? $" +{Roots.Count - 2} more" : ""), 60) };
    public string SummaryFinding => "Finding: " + ScanPresets.Summary(Flags);
    public string SummarySpeed => (Mode switch { PerformanceMode.PowerSaver => "Power saver", PerformanceMode.HighPerformance => "High performance", PerformanceMode.Custom => "Custom speed", _ => "Balanced speed" })
                                  + (HddFriendly ? ", hard-disk friendly (one file at a time)" : "");
    public bool IsCustomPreset => Preset == ScanPreset.Custom;
    public bool HasWholeDrive => Roots.Any(r => r.IsDrive);
    public bool HasRoots => Roots.Count > 0;
    public long TotalRamMb { get; } = Math.Max(1024, HardwareInfo.Get().TotalRamBytes / 1048576);
    public bool CanStart => StartDisabledReason.Length == 0;
    public bool HasNoRoots => Roots.Count == 0;
    public bool IsCustomMode => Mode == PerformanceMode.Custom;
    public bool IsManualGpu => Gpu == GpuMode.Manual;

    public string ImageStrictnessLabel => ImageHamming switch
    {
        <= 4 => "Very strict: only near-identical pictures (same photo, re-saved or resized)",
        <= 7 => "Strict: same photo with small edits",
        <= 10 => "Balanced (recommended): same photo, resized, re-compressed or lightly edited",
        <= 13 => "Loose: finds more, but expect some look-alikes to review by hand",
        _ => "Very loose: many look-alikes. Use only if you plan to review carefully",
    };
    public string VideoLabel => $"A video is a match when about {VideoPercent:0}% of its sampled frames match. Higher = stricter.";
    public string AudioLabel => $"Audio is a match when about {AudioPercent:0}% of its sound fingerprint matches. Higher = stricter.";
    public string DocumentLabel => $"A document is a match when about {DocumentPercent:0}% of its text is the same. Higher = stricter.";
    public string HammingValueText => $"{ImageHamming:0}";

    public NewScanViewModel()
    {
        foreach (var g in HardwareInfo.Get().GpuAdapters) GpuAdapters.Add(g);
        Roots.CollectionChanged += (_, _) => { UpdateValidation(); RefreshQuickPicks(); OnPropertyChanged(nameof(SummaryLocations)); OnPropertyChanged(nameof(HasWholeDrive)); OnPropertyChanged(nameof(HasRoots)); };
        BuildQuickPicks();
        LoadFrom(AppState.Services.Settings.LastScan);
        RefreshEnvironment();
    }

    public void RefreshEnvironment()
    {
        HasFfmpeg = AppState.Services.Tools.HasFfmpeg;
        ScanRunning = ScanRunner.Instance.IsRunning;
        UpdateValidation();
    }

    // ---------- property hooks ----------
    partial void OnModeChanged(PerformanceMode value)
    {
        if (value == PerformanceMode.Custom) SeedCustomFromResolved();
        OnPropertyChanged(nameof(IsCustomMode)); OnPropertyChanged(nameof(SummarySpeed)); RefreshResolved();
    }
    partial void OnPresetChanged(ScanPreset value)
    {
        if (!_syncingPreset && value != ScanPreset.Custom)
        {
            _syncingPreset = true;
            var f = ScanPresets.Flags(value);
            AnalyzeImages = f.Images; AnalyzeVideos = f.Videos; AnalyzeAudio = f.Audio; AnalyzeDocuments = f.Documents; AnalyzeArchives = f.Archives;
            _syncingPreset = false;
        }
        OnPropertyChanged(nameof(PresetTitle)); OnPropertyChanged(nameof(PresetDescription)); OnPropertyChanged(nameof(SummaryFinding)); OnPropertyChanged(nameof(IsCustomPreset));
    }
    private void FlagsChanged()
    {
        if (!_syncingPreset)
        {
            _syncingPreset = true;
            Preset = ScanPresets.Detect(Flags);
            _syncingPreset = false;
        }
        OnPropertyChanged(nameof(SummaryFinding)); OnPropertyChanged(nameof(PresetTitle)); OnPropertyChanged(nameof(PresetDescription));
    }
    partial void OnAnalyzeImagesChanged(bool value) => FlagsChanged();
    partial void OnAnalyzeVideosChanged(bool value) => FlagsChanged();
    partial void OnAnalyzeAudioChanged(bool value) => FlagsChanged();
    partial void OnAnalyzeDocumentsChanged(bool value) => FlagsChanged();
    partial void OnAnalyzeArchivesChanged(bool value) => FlagsChanged();
    partial void OnGpuChanged(GpuMode value) => OnPropertyChanged(nameof(IsManualGpu));
    partial void OnThreadsChanged(double value) => RefreshResolved();
    partial void OnHddFriendlyChanged(bool value) { if (!_hddSetByCode) _hddUserChoice = true; OnPropertyChanged(nameof(SummarySpeed)); RefreshResolved(); }
    private void SetHdd(bool on) { _hddSetByCode = true; try { HddFriendly = on; } finally { _hddSetByCode = false; } }
    partial void OnMemoryMbChanged(double value) => RefreshResolved();
    partial void OnConcurrentFilesChanged(double value) => RefreshResolved();
    partial void OnExternalProcessesChanged(double value) => RefreshResolved();
    partial void OnImageHammingChanged(double value) { OnPropertyChanged(nameof(ImageStrictnessLabel)); OnPropertyChanged(nameof(HammingValueText)); }
    partial void OnVideoPercentChanged(double value) => OnPropertyChanged(nameof(VideoLabel));
    partial void OnAudioPercentChanged(double value) => OnPropertyChanged(nameof(AudioLabel));
    partial void OnDocumentPercentChanged(double value) => OnPropertyChanged(nameof(DocumentLabel));
    partial void OnMinSizeKbChanged(string value) => UpdateValidation();
    partial void OnMaxSizeMbChanged(string value) => UpdateValidation();
    partial void OnScanRunningChanged(bool value) => UpdateValidation();

    private void SeedCustomFromResolved()
    {
        var r = new PerformanceSettings { Mode = PerformanceMode.Balanced }.Resolve();
        if (Threads <= 0) Threads = r.Threads;
        if (MemoryMb <= 0) MemoryMb = r.MemoryLimitMb;
        if (ConcurrentFiles <= 0) ConcurrentFiles = r.MaxConcurrentFiles;
        if (ExternalProcesses <= 0) ExternalProcesses = r.MaxExternalProcesses;
    }

    private PerformanceSettings BuildPerformance() => new()
    {
        Mode = Mode,
        Threads = Mode == PerformanceMode.Custom ? (int)Threads : 0,
        MemoryLimitMb = Mode == PerformanceMode.Custom ? (int)MemoryMb : 0,
        MaxConcurrentFiles = Mode == PerformanceMode.Custom ? (int)ConcurrentFiles : 0,
        MaxExternalProcesses = Mode == PerformanceMode.Custom ? (int)ExternalProcesses : 0,
        HddFriendly = HddFriendly,
        Gpu = Gpu,
        GpuAdapterIndex = Math.Max(0, GpuAdapterIndex),
    };

    private void RefreshResolved()
    {
        var r = BuildPerformance().Resolve();
        ResolvedText = $"This mode will use {r.Threads} worker threads, up to {Fmt.Bytes(r.MemoryLimitMb * 1048576L)} of working memory, " +
                       $"{r.MaxConcurrentFiles} files at a time and {r.MaxExternalProcesses} ffmpeg process{(r.MaxExternalProcesses == 1 ? "" : "es")} at once.";
    }

    // ---------- validation ----------
    public void UpdateValidation()
    {
        string reason = "";
        if (ScanRunner.Instance.IsRunning) reason = "A scan is already running. Open its progress view to pause or stop it.";
        else if (Roots.Count == 0) reason = "Add at least one folder or drive to scan.";
        else if (ParseDouble(MaxSizeMb) is { } mx && mx > 0 && ParseDouble(MinSizeKb) is { } mn && mx * 1024 < mn)
            reason = "The largest file size is smaller than the smallest file size. Adjust the size filters.";
        StartDisabledReason = reason;
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(HasNoRoots));
    }

    private static double? ParseDouble(string s) =>
        double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out var d) && d >= 0 ? d : null;

    // ---------- roots ----------
    public string? AddRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string full;
        try { full = System.IO.Path.GetFullPath(path); } catch { return "That path is not valid."; }
        if (!Directory.Exists(full)) return $"The folder \"{full}\" does not exist or cannot be reached.";
        if (Roots.Any(r => string.Equals(r.Path.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            return null;
        string note = "";
        bool isDrive = string.Equals(System.IO.Path.GetPathRoot(full)?.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        if (ProtectedPath(full))
            note = ExcludeSystemFolders ? "Windows system location: it will be skipped while 'Skip Windows and system folders' is on."
                                        : "Windows system location. Be careful: system files are best left alone.";
        else if (isDrive)
            note = "Whole drive: this can take a long time. Windows and program folders are skipped by default.";
        if (DupScout.Core.Hardware.DriveKind.IsHardDisk(full) == true)
        {
            var drive = System.IO.Path.GetPathRoot(full)?.TrimEnd('\\');
            note = (note.Length > 0 ? note + " " : "") + "On a hard disk (HDD).";
            if (!_hddUserChoice) SetHdd(true);
            HddNote = $"{drive} is a hard disk (HDD), so hard-disk friendly reading was switched on. You can switch it off.";
        }
        Roots.Add(new RootRow { Path = full, Note = note, IsDrive = isDrive });
        return null;
    }

    private static bool ProtectedPath(string full) => ProtectedPaths.IsProtected(full);

    public void RemoveRoot(RootRow r) => Roots.Remove(r);

    /// <summary>Adds a quick pick when it is not in the list, removes it when it is.</summary>
    public string? TogglePick(QuickPick q)
    {
        var existing = Roots.FirstOrDefault(r => string.Equals(r.Path.TrimEnd('\\'), q.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        if (existing != null) { Roots.Remove(existing); return null; }
        return AddRoot(q.Path);
    }

    private void BuildQuickPicks()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var picks = new (string Title, string Path, string Glyph)[]
        {
            ("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "\uE91B"),
            ("Downloads", System.IO.Path.Combine(home, "Downloads"), "\uE896"),
            ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "\uE8A5"),
            ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "\uE7F4"),
            ("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "\uE714"),
            ("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "\uE8D6"),
        };
        foreach (var (title, path, glyph) in picks)
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path)) QuickPicks.Add(new QuickPick { Title = title, Path = path, Glyph = glyph });
        RefreshQuickPicks();
    }

    private void RefreshQuickPicks()
    {
        foreach (var q in QuickPicks)
            q.IsAdded = Roots.Any(r => string.Equals(r.Path.TrimEnd('\\'), q.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Settings may have changed the default speed / GPU choice while this page was away.</summary>
    public void SyncPerformanceFromSettings()
    {
        var p = AppState.Services.Settings.LastScan.Performance;
        Mode = p.Mode; Gpu = p.Gpu; GpuAdapterIndex = p.GpuAdapterIndex;
    }
    public void AddExclude(string path) { if (!string.IsNullOrWhiteSpace(path) && !ExcludeFolders.Contains(path, StringComparer.OrdinalIgnoreCase)) ExcludeFolders.Add(path); }

    public async Task RefreshDrivesAsync()
    {
        var rows = await Task.Run(() =>
        {
            var l = new List<DriveRow>();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    long total = d.TotalSize, free = d.AvailableFreeSpace;
                    string kind = d.DriveType switch
                    {
                        DriveType.Fixed => "Internal drive", DriveType.Removable => "Removable drive", DriveType.Network => "Network drive",
                        DriveType.CDRom => "Disc drive", DriveType.Ram => "RAM disk", _ => "Drive",
                    };
                    string glyph = d.DriveType switch { DriveType.Removable => "", DriveType.Network => "", DriveType.CDRom => "", _ => "" };
                    string label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel;
                    l.Add(new DriveRow
                    {
                        Path = d.RootDirectory.FullName, Title = $"{label} ({d.Name.TrimEnd('\\')})", Kind = kind, Glyph = glyph,
                        SpaceText = $"{Fmt.Bytes(free)} free of {Fmt.Bytes(total)}",
                        UsedPercent = total > 0 ? (double)(total - free) / total * 100 : 0,
                    });
                }
                catch { /* drive vanished while reading */ }
            }
            return l;
        });
        Drives.Clear();
        foreach (var r in rows) Drives.Add(r);
    }

    // ---------- reset ----------
    public void ResetSimilarity()
    {
        var s = new SimilaritySettings();
        ImageHamming = s.ImageMaxHamming; DetectCrops = s.DetectCrops; DetectRotations = s.DetectRotationsAndMirrors;
        VideoPercent = s.VideoMinSimilarity * 100; AudioPercent = s.AudioMinSimilarity * 100; DocumentPercent = s.DocumentMinSimilarity * 100;
    }

    // ---------- options <-> view model ----------
    public ScanOptions BuildOptions() => new()
    {
        Roots = Roots.Select(r => r.Path).ToList(),
        ExcludeFolders = ExcludeFolders.ToList(),
        ExcludePatterns = SplitList(ExcludePatternsText),
        IncludeExtensions = SplitList(IncludeExtensionsText).Select(NormalizeExt).Where(x => x.Length > 1).Distinct().ToList(),
        MinSizeBytes = Math.Max(1, (long)((ParseDouble(MinSizeKb) ?? 1) * 1024)),
        MaxSizeBytes = (long)((ParseDouble(MaxSizeMb) ?? 0) * 1048576),
        IncludeHidden = IncludeHidden, ExcludeSystemFolders = ExcludeSystemFolders, FollowReparsePoints = FollowReparsePoints,
        AnalyzeImages = AnalyzeImages, AnalyzeVideos = AnalyzeVideos, AnalyzeAudio = AnalyzeAudio,
        AnalyzeDocuments = AnalyzeDocuments, AnalyzeArchives = AnalyzeArchives,
        Similarity = new SimilaritySettings
        {
            ImageMaxHamming = (int)ImageHamming, DetectCrops = DetectCrops, DetectRotationsAndMirrors = DetectRotations,
            VideoMinSimilarity = VideoPercent / 100.0, AudioMinSimilarity = AudioPercent / 100.0, DocumentMinSimilarity = DocumentPercent / 100.0,
        },
        Performance = BuildPerformance(),
    };

    public void LoadFrom(ScanOptions o)
    {
        Roots.Clear();
        foreach (var r in o.Roots) { try { AddRoot(r); } catch { } }
        ExcludeFolders.Clear(); foreach (var f in o.ExcludeFolders) ExcludeFolders.Add(f);
        ExcludePatternsText = string.Join(", ", o.ExcludePatterns);
        IncludeExtensionsText = string.Join(", ", o.IncludeExtensions);
        MinSizeKb = (o.MinSizeBytes / 1024.0).ToString("0.##", CultureInfo.CurrentCulture);
        MaxSizeMb = (o.MaxSizeBytes / 1048576.0).ToString("0.##", CultureInfo.CurrentCulture);
        IncludeHidden = o.IncludeHidden; ExcludeSystemFolders = o.ExcludeSystemFolders; FollowReparsePoints = o.FollowReparsePoints;
        AnalyzeImages = o.AnalyzeImages; AnalyzeVideos = o.AnalyzeVideos; AnalyzeAudio = o.AnalyzeAudio;
        AnalyzeDocuments = o.AnalyzeDocuments; AnalyzeArchives = o.AnalyzeArchives;
        FlagsChanged();
        ImageHamming = Math.Clamp(o.Similarity.ImageMaxHamming, 2, 16);
        DetectCrops = o.Similarity.DetectCrops; DetectRotations = o.Similarity.DetectRotationsAndMirrors;
        VideoPercent = Math.Clamp(o.Similarity.VideoMinSimilarity * 100, 60, 98);
        AudioPercent = Math.Clamp(o.Similarity.AudioMinSimilarity * 100, 60, 98);
        DocumentPercent = Math.Clamp(o.Similarity.DocumentMinSimilarity * 100, 50, 98);
        var p = o.Performance;
        Threads = p.Threads > 0 ? p.Threads : Math.Max(2, CoreCount / 2);
        MemoryMb = p.MemoryLimitMb > 0 ? p.MemoryLimitMb : 2048;
        ConcurrentFiles = p.MaxConcurrentFiles > 0 ? p.MaxConcurrentFiles : Threads;
        ExternalProcesses = p.MaxExternalProcesses > 0 ? p.MaxExternalProcesses : Math.Max(1, (int)Threads / 3);
        Mode = p.Mode; Gpu = p.Gpu; GpuAdapterIndex = p.GpuAdapterIndex;
        if (p.HddFriendly) SetHdd(true);
        RefreshResolved();
        UpdateValidation();
    }

    public void Persist()
    {
        try
        {
            AppState.Services.Settings.LastScan = BuildOptions();
            AppState.Services.Settings.Save();
        }
        catch (Exception ex) { AppState.Services.Log.Warn("Could not save scan settings: " + ex.Message); }
    }

    private static List<string> SplitList(string text) =>
        text.Split(new[] { ',', ';', '\n', '\r', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(x => x.Length > 0).ToList();

    private static string NormalizeExt(string e)
    {
        e = e.Trim().TrimStart('*').ToLowerInvariant();
        if (e.Length == 0) return e;
        return e.StartsWith('.') ? e : "." + e;
    }

    public void SetExtensionPreset(string preset)
    {
        IncludeExtensionsText = preset switch
        {
            "photos" => ".jpg, .jpeg, .png, .gif, .bmp, .tif, .tiff, .webp, .heic",
            "videos" => ".mp4, .mkv, .avi, .mov, .wmv, .m4v, .webm",
            "music" => ".mp3, .flac, .wav, .m4a, .aac, .ogg, .wma",
            "documents" => ".pdf, .doc, .docx, .xls, .xlsx, .ppt, .pptx, .txt, .rtf, .odt, .md",
            _ => "",
        };
    }
}
