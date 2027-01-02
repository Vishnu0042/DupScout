using System.Collections;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Pages;
using DupScout.App.RefSearch.Logic;
using DupScout.App.Results;
using DupScout.App.Controls;
using DupScout.App.Results.Logic;
using DupScout.App.Services;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;
using DupScout.Core.Search;

namespace DupScout.App.RefSearch;

public enum LocationState { Checking, Ok, Unavailable }

public sealed partial class LocationRow : ObservableObject
{
    public string Path { get; init; } = "";
    public string Title { get; init; } = "";
    public string Glyph { get; init; } = "";
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private LocationState _state = LocationState.Checking;
    public bool HasNote => Note.Length > 0;
    public bool IsUnavailable => State == LocationState.Unavailable;
    partial void OnNoteChanged(string value) => OnPropertyChanged(nameof(HasNote));
    partial void OnStateChanged(LocationState value) => OnPropertyChanged(nameof(IsUnavailable));
}

public sealed partial class ClassChip : ObservableObject
{
    public MatchClass Class { get; init; }
    public string Label { get; init; } = "";
    public string Tooltip { get; init; } = "";
    [ObservableProperty] private int _count;
    [ObservableProperty] private bool _isShown = true;
    public string Text => $"{Label} ({Count:N0})";
    partial void OnCountChanged(int value) => OnPropertyChanged(nameof(Text));
}

public sealed partial class StepItem : ObservableObject
{
    public int Number { get; init; }
    public string Title { get; init; } = "";
    [ObservableProperty] private bool _isDone;
    [ObservableProperty] private bool _isActive;
    public void Touch() => OnPropertyChanged(nameof(Automation));
    public string Automation => $"Step {Number}: {Title}" + (IsDone ? ", done" : IsActive ? ", current" : "");
}

public sealed record RecentSearch(long Id, string Title, string Detail, string RefPath, bool Cancelled, string Roots);

internal sealed class RowComparer : IComparer
{
    private readonly IComparer<RefMatch> _inner;
    public RowComparer(RefSortKey key, bool desc) { _inner = RefMatchOrdering.Comparer(key, desc); }
    public int Compare(object? x, object? y) => _inner.Compare((x as MatchRowViewModel)?.Match, (y as MatchRowViewModel)?.Match);
}

/// <summary>State and logic of the "Find similar to file" page. Never touches a file except for reading (by the engine) and the explicit move flow.</summary>
public sealed partial class RefSearchViewModel : ObservableObject
{
    private static ReferenceSearchService Svc => AppState.Services.ReferenceSearch;

    // ---------------- step 1: reference ----------------
    [ObservableProperty] private ReferenceInfo? _reference;
    [ObservableProperty] private bool _isDescribing;
    [ObservableProperty] private string? _referenceError;
    private int _refGen;

    public bool HasReference => Reference != null && !RefSearchText.IsUnavailable(Reference.AnalysisSupport);
    public bool NoReference => !HasReference;
    public bool HasReferenceError => !string.IsNullOrEmpty(ReferenceError);
    public string RefName => Reference?.File.Name ?? "";
    public string RefPath => Reference?.File.Path ?? "";
    public string RefType => Reference?.TypeName ?? "";
    public string RefSupport => Reference?.AnalysisSupport ?? "";
    public bool RefExactOnly => HasReference && RefSearchText.IsExactOnly(Reference!.AnalysisSupport);
    public FileCategory RefCategory => Reference?.Category ?? FileCategory.Other;
    public long? RefDurationMs => Reference?.File.Meta?.DurationMs;
    public IReadOnlyList<Fact> RefFacts => Reference == null ? Array.Empty<Fact>() : RefSearchText.ReferenceFacts(Reference.File).Select(x => new Fact(x.Label, x.Value)).ToList();
    public string RefOneLine => Reference == null ? "" : $"{Reference.TypeName}  ·  {UiFormat.Bytes(Reference.File.Size)}";

    public IReadOnlyList<string> RefWarnings
    {
        get
        {
            if (Reference == null) return Array.Empty<string>();
            var l = Reference.Warnings.Where(w => !w.Contains("only byte-identical", StringComparison.OrdinalIgnoreCase) || !RefExactOnly).ToList();
            bool media = Reference.Category is FileCategory.Video or FileCategory.Audio;
            if (media && !AppState.Services.Tools.HasFfmpeg && !l.Any(w => w.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase)))
                l.Add("ffmpeg was not found, so similar video/audio files cannot be detected. Identical copies are still found. You can set the ffmpeg folder in Settings.");
            return l;
        }
    }
    public bool HasRefWarnings => RefWarnings.Count > 0;

    partial void OnReferenceChanged(ReferenceInfo? value)
    {
        foreach (var n in new[] { nameof(HasReference), nameof(NoReference), nameof(RefName), nameof(RefPath), nameof(RefType), nameof(RefSupport), nameof(RefExactOnly),
                     nameof(RefCategory), nameof(RefDurationMs), nameof(RefFacts), nameof(RefOneLine), nameof(RefWarnings), nameof(HasRefWarnings), nameof(ShowStrictness) })
            OnPropertyChanged(n);
        RefreshState();
    }
    partial void OnReferenceErrorChanged(string? value) { OnPropertyChanged(nameof(HasReferenceError)); RefreshState(); }
    partial void OnIsDescribingChanged(bool value) => RefreshState();

    public async Task SetReferenceAsync(string path)
    {
        if (IsRunning) return;
        int gen = ++_refGen;
        ReferenceError = null;
        string full;
        try { full = System.IO.Path.GetFullPath(path); } catch { ReferenceError = "That is not a valid file path."; return; }
        if (Directory.Exists(full)) { ReferenceError = "That is a folder. Choose one file as the reference. To search inside a folder, add it in step 2."; return; }
        if (!File.Exists(full)) { ReferenceError = $"The file was not found: {full}. It may have been moved or renamed, or its drive is not connected."; return; }
        IsDescribing = true;
        try
        {
            var info = await Svc.DescribeAsync(full);
            if (gen != _refGen) return;
            Reference = info;
            if (RefSearchText.IsUnavailable(info.AnalysisSupport))
                ReferenceError = info.Warnings.FirstOrDefault() ?? "This file cannot be read.";
        }
        catch (Exception ex)
        {
            if (gen != _refGen) return;
            Reference = null; ReferenceError = "This file could not be read: " + ex.Message;
        }
        finally { if (gen == _refGen) IsDescribing = false; }
    }

    public void ClearReference() { _refGen++; Reference = null; ReferenceError = null; IsDescribing = false; }

    // ---------------- step 2: locations ----------------
    public ObservableCollection<DriveRow> Drives { get; } = new();
    public ObservableCollection<LocationRow> Roots { get; } = new();
    public bool HasNoRoots => Roots.Count == 0;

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
                        SpaceText = $"{Fmt.Bytes(free)} free of {Fmt.Bytes(total)}", UsedPercent = total > 0 ? (double)(total - free) / total * 100 : 0,
                    });
                }
                catch { /* drive vanished while reading */ }
            }
            return l;
        });
        Drives.Clear();
        foreach (var r in rows) Drives.Add(r);
    }

    /// <summary>Adds a folder or drive. Returns an error text for the user, or null when added (or already there).</summary>
    public string? AddRoot(string path)
    {
        if (IsRunning || string.IsNullOrWhiteSpace(path)) return null;
        string full;
        try { full = System.IO.Path.GetFullPath(path); } catch { return "That path is not valid."; }
        if (!Directory.Exists(full)) return $"The folder \"{full}\" does not exist or cannot be reached.";
        if (Roots.Any(r => string.Equals(r.Path.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) return null;
        bool isDrive = string.Equals(System.IO.Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase);
        var row = new LocationRow { Path = full, Title = full, Glyph = isDrive ? "" : "" };
        Roots.Add(row);
        OnPropertyChanged(nameof(HasNoRoots));
        _ = ProbeAsync(row);
        RefreshState();
        return null;
    }

    private async Task ProbeAsync(LocationRow row)
    {
        string? problem = await Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(row.Path)) return "This location cannot be reached right now. Check that the drive is connected, or remove it.";
                using var e = Directory.EnumerateFileSystemEntries(row.Path).GetEnumerator(); e.MoveNext();
                return (string?)null;
            }
            catch (UnauthorizedAccessException) { return "DupScout is not allowed to read this location. It will be skipped."; }
            catch (Exception ex) { return "This location cannot be read: " + ex.Message; }
        });
        if (!Roots.Contains(row)) return;
        if (problem != null) { row.Note = problem; row.State = LocationState.Unavailable; }
        else
        {
            row.State = LocationState.Ok;
            try { if (ProtectedPaths.IsProtected(row.Path)) row.Note = ExcludeSystemFolders ? "Windows system location: skipped while 'Skip Windows and system folders' is on." : "Windows system location."; }
            catch { }
        }
        RefreshState();
    }

    public void RemoveRoot(LocationRow r) { if (IsRunning) return; Roots.Remove(r); OnPropertyChanged(nameof(HasNoRoots)); RefreshState(); }

    // ---------------- step 3: options ----------------
    [ObservableProperty] private bool _recursive = true;
    [ObservableProperty] private bool _includeHidden;
    [ObservableProperty] private bool _excludeSystemFolders = true;
    [ObservableProperty] private string _includeExtensionsText = "";
    [ObservableProperty] private string _excludeExtensionsText = "";
    [ObservableProperty] private SearchMode _mode = SearchMode.ExactAndSimilar;
    [ObservableProperty] private double _strictnessStep = 1;
    [ObservableProperty] private PerformanceMode _perfMode = PerformanceMode.Balanced;
    [ObservableProperty] private double _threads = Math.Max(2, Environment.ProcessorCount / 2);
    [ObservableProperty] private GpuMode _gpu = GpuMode.Off;
    [ObservableProperty] private int _gpuAdapterIndex;
    public ObservableCollection<string> GpuAdapters { get; } = new();
    public int CoreCount { get; } = Environment.ProcessorCount;

    public Strictness StrictnessValue => (Strictness)Math.Clamp((int)Math.Round(StrictnessStep), 0, 2);
    public string StrictnessLabel => RefSearchText.StrictnessName(StrictnessValue);
    public string StrictnessExplain => RefSearchText.StrictnessExplain(StrictnessValue);
    public bool ShowStrictness => Mode == SearchMode.ExactAndSimilar && !RefExactOnly;
    public bool IsCustomPerf => PerfMode == PerformanceMode.Custom;
    public bool IsManualGpu => Gpu == GpuMode.Manual;
    public IReadOnlyList<string> IncludeChips => RefSearchRules.ParseExtensions(IncludeExtensionsText);
    public IReadOnlyList<string> ExcludeChips => RefSearchRules.ParseExtensions(ExcludeExtensionsText);
    public string OptionsSummaryLine
    {
        get
        {
            var parts = new List<string> { Recursive ? "includes subfolders" : "top folder only", Mode == SearchMode.ExactOnly ? "exact duplicates only" : "exact + similar" };
            if (ShowStrictness) parts.Add(StrictnessLabel.ToLowerInvariant() + " strictness");
            parts.Add(PerfMode switch { PerformanceMode.PowerSaver => "power saver", PerformanceMode.HighPerformance => "high performance", PerformanceMode.Custom => "custom speed", _ => "balanced speed" });
            if (IncludeChips.Count > 0) parts.Add("only " + string.Join(" ", IncludeChips));
            return "Current choices: " + string.Join(", ", parts) + ".";
        }
    }

    partial void OnModeChanged(SearchMode value) { OnPropertyChanged(nameof(ShowStrictness)); OnOptionChanged(); }
    partial void OnStrictnessStepChanged(double value) { OnPropertyChanged(nameof(StrictnessValue)); OnPropertyChanged(nameof(StrictnessLabel)); OnPropertyChanged(nameof(StrictnessExplain)); OnOptionChanged(); }
    partial void OnPerfModeChanged(PerformanceMode value) { OnPropertyChanged(nameof(IsCustomPerf)); OnOptionChanged(); }
    partial void OnGpuChanged(GpuMode value) => OnPropertyChanged(nameof(IsManualGpu));
    partial void OnRecursiveChanged(bool value) => OnOptionChanged();
    partial void OnIncludeExtensionsTextChanged(string value) { OnPropertyChanged(nameof(IncludeChips)); OnOptionChanged(); }
    partial void OnExcludeExtensionsTextChanged(string value) { OnPropertyChanged(nameof(ExcludeChips)); OnOptionChanged(); }
    partial void OnThreadsChanged(double value) => OnOptionChanged();
    private void OnOptionChanged() => OnPropertyChanged(nameof(OptionsSummaryLine));

    public ReferenceSearchOptions BuildOptions() => new()
    {
        ReferencePath = Reference?.File.Path ?? "",
        Roots = Roots.Where(r => r.State != LocationState.Unavailable).Select(r => r.Path).ToList(),
        Recursive = Recursive, IncludeHidden = IncludeHidden, ExcludeSystemFolders = ExcludeSystemFolders, FollowReparsePoints = false,
        IncludeExtensions = RefSearchRules.ParseExtensions(IncludeExtensionsText),
        ExcludeExtensions = RefSearchRules.ParseExtensions(ExcludeExtensionsText),
        Mode = Mode,
        Similarity = RefSearchRules.Similarity(StrictnessValue),
        Performance = new PerformanceSettings
        {
            Mode = PerfMode, Threads = PerfMode == PerformanceMode.Custom ? (int)Threads : 0,
            Gpu = Gpu, GpuAdapterIndex = Math.Max(0, GpuAdapterIndex),
        },
    };

    // ---------------- step 4: start validation + stepper ----------------
    [ObservableProperty] private string _startDisabledReason = "";
    public bool CanStart => StartDisabledReason.Length == 0;
    public ObservableCollection<StepItem> Steps { get; } = new()
    {
        new() { Number = 1, Title = "Reference file" }, new() { Number = 2, Title = "Where to look" }, new() { Number = 3, Title = "Options" },
        new() { Number = 4, Title = "Find matches" }, new() { Number = 5, Title = "Results" },
    };

    public void RefreshState()
    {
        string reason = "";
        int okRoots = Roots.Count(r => r.State == LocationState.Ok);
        if (IsRunning) reason = "A search is already running.";
        else if (IsDescribing) reason = "Reading the reference file...";
        else if (!HasReference) reason = HasReferenceError ? "Fix the reference file first (step 1)." : "Choose the reference file first (step 1).";
        else if (Roots.Count == 0) reason = "Add at least one folder or drive to search in (step 2).";
        else if (Roots.Any(r => r.State == LocationState.Checking)) reason = "Checking the chosen locations...";
        else if (okRoots == 0) reason = "None of the chosen locations can be read. Remove them or reconnect the drive (step 2).";
        StartDisabledReason = reason;
        OnPropertyChanged(nameof(CanStart));
        int cur = ShowResultsView ? 5 : !HasReference ? 1 : okRoots == 0 ? 2 : 4;
        foreach (var s in Steps)
        {
            s.IsDone = s.Number < cur || (s.Number == 3 && cur >= 4) || (cur == 5 && s.Number == 5 && !IsRunning);
            s.IsActive = s.Number == cur && !s.IsDone;
            if (s.Number == 3) s.IsActive = false;
            s.Touch();
        }
    }

    // ---------------- running ----------------
    private sealed class Sink : IProgress<RefSearchProgress>
    {
        public volatile RefSearchProgress? Latest;
        public readonly ConcurrentQueue<RefMatch> Pending = new();
        public void Report(RefSearchProgress p) { Latest = p; foreach (var m in p.NewMatches) Pending.Enqueue(m); }
    }

    private ScanControl? _control;
    private CancellationTokenSource? _cts;
    private Sink? _sink;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Stopwatch _clock = new();
    private ReferenceSearchResult? _result;
    private List<string> _optionsSummary = new();
    private List<string> _searchedRoots = new();
    private DateTime _searchedUtc = DateTime.UtcNow;

    [ObservableProperty] private bool _showResultsView;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _cancelRequested;
    [ObservableProperty] private bool _cancelled;
    [ObservableProperty] private string? _failureTitle;
    [ObservableProperty] private string? _failureText;
    [ObservableProperty] private bool _fromHistory;
    [ObservableProperty] private string _stageText = "";
    [ObservableProperty] private string _stageDetail = "";
    [ObservableProperty] private string _filesFoundText = "0";
    [ObservableProperty] private string _filesCheckedText = "-";
    [ObservableProperty] private string _matchesText = "0";
    [ObservableProperty] private string _errorsText = "0";
    [ObservableProperty] private string _elapsedText = "0:00";
    [ObservableProperty] private string _currentPath = "";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _progressIndeterminate = true;
    [ObservableProperty] private long _errorCount;
    [ObservableProperty] private string _summaryText = "";

    public ObservableCollection<string> WarningList { get; } = new();
    public bool HasFailure => !string.IsNullOrEmpty(FailureText);
    public bool IsFinished => ShowResultsView && !IsRunning;
    public bool ShowNotes => WarningList.Count > 0;
    public string NotesHeader => ErrorCount > 0
        ? $"{ErrorCount:N0} file{(ErrorCount == 1 ? "" : "s")} could not be read. Show details"
        : $"{WarningList.Count:N0} note{(WarningList.Count == 1 ? "" : "s")} about this search. Show details";
    public string PauseText => IsPaused ? "Resume" : "Pause";
    public string PauseGlyph => IsPaused ? "" : "";
    public string ReferenceLine => Reference == null ? "" : $"{Reference.TypeName}  ·  {UiFormat.Bytes(Reference.File.Size)}";
    public bool ShowCancelledBanner => IsFinished && Cancelled;
    public bool NoMatches => IsFinished && Rows.Count == 0 && !HasFailure;
    public string NoMatchTitle => Cancelled ? "The search was cancelled before any match was found." : "No matches found in the selected locations.";
    public string NoMatchNote => _result == null ? "" : RefSearchText.NoMatchNote(_result.Stats, _result.Category, Mode == SearchMode.ExactOnly || RefExactOnly);
    public bool FilteredEmpty => Rows.Count > 0 && ShownCount == 0;
    public bool HasRows => Rows.Count > 0;
    public bool CanExport => IsFinished && Rows.Count > 0;
    public bool ShowFromHistory => IsFinished && FromHistory;
    public string HistoryNote => $"This is a saved search from {Fmt.Absolute(_searchedUtc)}. Files may have changed since then.";

    partial void OnShowResultsViewChanged(bool value) { RaiseResultState(); RefreshState(); }
    partial void OnIsRunningChanged(bool value) { RaiseResultState(); RefreshState(); }
    partial void OnIsPausedChanged(bool value) { OnPropertyChanged(nameof(PauseText)); OnPropertyChanged(nameof(PauseGlyph)); }
    partial void OnCancelledChanged(bool value) => RaiseResultState();
    partial void OnFailureTextChanged(string? value) => RaiseResultState();
    partial void OnFromHistoryChanged(bool value) => RaiseResultState();
    partial void OnErrorCountChanged(long value) => OnPropertyChanged(nameof(NotesHeader));

    private void RaiseResultState()
    {
        foreach (var n in new[] { nameof(HasFailure), nameof(IsFinished), nameof(ShowCancelledBanner), nameof(NoMatches), nameof(NoMatchTitle), nameof(NoMatchNote), nameof(HasRows),
                     nameof(CanExport), nameof(ShowFromHistory), nameof(HistoryNote), nameof(FilteredEmpty), nameof(ShowNotes), nameof(NotesHeader), nameof(ReferenceLine) })
            OnPropertyChanged(n);
    }

    public async Task StartAsync()
    {
        RefreshState();
        if (!CanStart) return;
        if (Reference == null || !File.Exists(Reference.File.Path))
        {
            ReferenceError = "The reference file was not found any more. It may have been moved or renamed. Choose it again."; Reference = null; return;
        }
        var opts = BuildOptions();
        if (opts.Roots.Count == 0) { RefreshState(); return; }
        _searchedRoots = opts.Roots.ToList(); _optionsSummary = RefSearchText.OptionsSummary(opts); _searchedUtc = DateTime.UtcNow;

        ResetResults();
        ShowResultsView = true; IsRunning = true; IsPaused = false; CancelRequested = false; Cancelled = false; FromHistory = false;
        FailureTitle = FailureText = null; _result = null;
        StageText = RefSearchText.StageText(RefSearchStage.Preparing); StageDetail = ""; CurrentPath = "";
        FilesFoundText = "0"; FilesCheckedText = "-"; MatchesText = "0"; ErrorsText = "0"; ElapsedText = "0:00"; ProgressValue = 0; ProgressIndeterminate = true;
        _control = new ScanControl(); _cts = new CancellationTokenSource(); _sink = new Sink();
        var control = _control; var ct = _cts.Token; var sink = _sink;
        _clock.Restart();
        _timer.Tick -= OnTick; _timer.Tick += OnTick; _timer.Start();
        AppState.Services.Log.Info($"Reference search started: {opts.ReferencePath} in {string.Join(" | ", opts.Roots)}");

        ReferenceSearchResult? result = null; Exception? failure = null;
        try { result = await Task.Run(() => Svc.RunAsync(opts, sink, control, ct)); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { failure = ex; AppState.Services.Log.Error("Reference search failed", ex); }
        _timer.Stop(); _clock.Stop();
        Drain(int.MaxValue);
        FinishRun(result, failure, sink.Latest);
    }

    private void FinishRun(ReferenceSearchResult? result, Exception? failure, RefSearchProgress? last)
    {
        IsRunning = false; IsPaused = false;
        _cts?.Dispose(); _cts = null;
        if (result != null)
        {
            ApplyResult(result);
            Cancelled = result.Cancelled || CancelRequested;
            ElapsedText = RefSearchText.ElapsedText(result.Stats.Elapsed);
            AppState.Services.Log.Info($"Reference search {(Cancelled ? "cancelled" : "finished")}: {result.Matches.Count} matches");
        }
        else
        {
            Cancelled = CancelRequested && failure == null;
            if (failure != null) ShowFailure(failure);
            if (last != null) { ErrorCount = last.Errors; }
        }
        StageText = RefSearchText.StageText(failure != null ? RefSearchStage.Failed : Cancelled ? RefSearchStage.Cancelled : RefSearchStage.Done);
        StageDetail = "";
        BuildSummary();
        UpdateCounts(); ApplyFilter();
        RaiseResultState();
        _ = RefreshRecentAsync();
    }

    private void ShowFailure(Exception ex)
    {
        switch (ex)
        {
            case FileNotFoundException:
                FailureTitle = "The reference file was not found";
                FailureText = "It may have been moved or renamed while you were setting up. Go back, choose the file again and start a new search."; break;
            case DirectoryNotFoundException:
                FailureTitle = "The search locations cannot be read";
                FailureText = "None of the chosen folders or drives could be opened. Check that the drive is connected and that you are allowed to read the folder, then try again. " + ex.Message; break;
            case ArgumentException:
                FailureTitle = "Nothing to search in"; FailureText = "Choose at least one folder or drive to search in."; break;
            default:
                FailureTitle = "The search could not finish";
                FailureText = "Something went wrong. Your files were not changed. Matches found before the problem (if any) are shown below. Details: " + ex.Message; break;
        }
    }

    private void BuildSummary()
    {
        if (_result == null) { SummaryText = Rows.Count > 0 ? $"{Rows.Count:N0} match{(Rows.Count == 1 ? "" : "es")} found before the search stopped." : ""; return; }
        var s = _result.Stats;
        SummaryText = Cancelled
            ? $"Stopped after {Fmt.Duration(s.Elapsed)}: {Rows.Count:N0} match{(Rows.Count == 1 ? "" : "es")} found so far, {s.FilesEnumerated:N0} file{(s.FilesEnumerated == 1 ? "" : "s")} looked at."
            : $"{Rows.Count:N0} match{(Rows.Count == 1 ? "" : "es")} found among {s.FilesEnumerated:N0} file{(s.FilesEnumerated == 1 ? "" : "s")} looked at, in {Fmt.Duration(s.Elapsed)}.";
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var p = _sink?.Latest;
        if (p != null)
        {
            StageText = RefSearchText.StageText(p.Stage);
            StageDetail = p.Message ?? "";
            FilesFoundText = Fmt.Number(p.FilesFound);
            FilesCheckedText = p.FilesTotal > 0 ? $"{Fmt.Number(p.FilesDone)} of {Fmt.Number(p.FilesTotal)}" : "-";
            MatchesText = Fmt.Number(Math.Max(p.MatchesSoFar, Rows.Count));
            ErrorsText = Fmt.Number(p.Errors); ErrorCount = p.Errors;
            CurrentPath = p.CurrentPath ?? "";
            ProgressIndeterminate = p.FilesTotal <= 0 || IsPaused;
            ProgressValue = p.Fraction * 100;
        }
        ElapsedText = RefSearchText.ElapsedText(_clock.Elapsed);
        Drain(1500);
    }

    public void Pause() { if (!IsRunning || IsPaused) return; _control?.Pause(); _clock.Stop(); IsPaused = true; ProgressIndeterminate = true; StageDetail = "Paused. Press Resume to continue."; }
    public void Resume() { if (!IsRunning || !IsPaused) return; _control?.Resume(); _clock.Start(); IsPaused = false; }
    public void TogglePause() { if (IsPaused) Resume(); else Pause(); }

    public void Cancel()
    {
        if (!IsRunning || CancelRequested) return;
        CancelRequested = true; StageDetail = "Stopping... matches found so far are kept.";
        _control?.Resume();
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    // ---------------- results list ----------------
    public ObservableCollection<MatchRowViewModel> Rows { get; } = new();
    public ListCollectionView View { get; }
    public RefSelection Selection { get; } = new();
    public IReadOnlyList<ClassChip> Chips { get; }
    public IReadOnlyList<RefSortOption> SortOptions => RefMatchOrdering.SortOptions;
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };

    [ObservableProperty] private RefSortOption _selectedSort = RefMatchOrdering.SortOptions[0];
    [ObservableProperty] private bool _sortDescending;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private int _shownCount;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private string _selectedBytesText = "";

    public bool HasSelection => SelectedCount > 0;
    public string SelectionText => $"{SelectedCount:N0} file{(SelectedCount == 1 ? "" : "s")} ticked  ·  {SelectedBytesText}";
    public string ShownText => ShownCount == Rows.Count ? $"{Rows.Count:N0} match{(Rows.Count == 1 ? "" : "es")}" : $"Showing {ShownCount:N0} of {Rows.Count:N0}";
    public bool HasActiveFilters => !string.IsNullOrWhiteSpace(SearchText) || Chips.Any(c => !c.IsShown);

    partial void OnSelectedSortChanged(RefSortOption value) { SortDescending = value.DefaultDescending; ApplySort(); }
    partial void OnSortDescendingChanged(bool value) => ApplySort();
    partial void OnSearchTextChanged(string value) { _searchTimer.Stop(); _searchTimer.Start(); OnPropertyChanged(nameof(HasActiveFilters)); }
    partial void OnSelectedCountChanged(int value) { OnPropertyChanged(nameof(HasSelection)); OnPropertyChanged(nameof(SelectionText)); }
    partial void OnSelectedBytesTextChanged(string value) => OnPropertyChanged(nameof(SelectionText));
    partial void OnShownCountChanged(int value) { OnPropertyChanged(nameof(ShownText)); OnPropertyChanged(nameof(FilteredEmpty)); }

    public RefSearchViewModel()
    {
        Chips = RefMatchOrdering.AllClasses.Select(c => new ClassChip { Class = c, Label = RefSearchText.ClassChip(c), Tooltip = RefSearchText.ClassExplain(c) }).ToList();
        foreach (var c in Chips) c.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ClassChip.IsShown)) { OnPropertyChanged(nameof(HasActiveFilters)); ApplyFilter(); } };
        View = new ListCollectionView(Rows) { CustomSort = new RowComparer(RefSortKey.Quality, false), Filter = FilterRow };
        View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(MatchRowViewModel.Class)));
        Selection.Changed += UpdateSelectionBar;
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); ApplyFilter(); };
        try { foreach (var g in HardwareInfo.Get().GpuAdapters) GpuAdapters.Add(g); } catch { }
        try
        {
            var p = AppState.Services.Settings.LastScan.Performance;
            PerfMode = p.Mode; Gpu = p.Gpu; GpuAdapterIndex = p.GpuAdapterIndex;
            if (p.Threads > 0) Threads = Math.Clamp(p.Threads, 1, CoreCount);
        }
        catch { }
        RefreshState();
    }

    private bool FilterRow(object o) => o is MatchRowViewModel r && RefMatchOrdering.Passes(r.Match, VisibleClasses(), SearchText);

    private HashSet<MatchClass>? VisibleClasses() => Chips.All(c => c.IsShown) ? null : Chips.Where(c => c.IsShown).Select(c => c.Class).ToHashSet();

    private void ApplySort() => View.CustomSort = new RowComparer(SelectedSort.Key, SortDescending);

    public void ApplyFilter()
    {
        View.Refresh();
        UpdateShownCount();
    }

    private void UpdateShownCount()
    {
        var vis = VisibleClasses(); int n = 0;
        foreach (var r in Rows) if (RefMatchOrdering.Passes(r.Match, vis, SearchText)) n++;
        ShownCount = n;
        OnPropertyChanged(nameof(ShownText)); OnPropertyChanged(nameof(HasRows)); OnPropertyChanged(nameof(FilteredEmpty));
    }

    public void ClearFilters() { foreach (var c in Chips) c.IsShown = true; SearchText = ""; ApplyFilter(); }

    private void UpdateCounts()
    {
        var d = RefMatchOrdering.CountByClass(Rows.Select(r => r.Match));
        foreach (var c in Chips) c.Count = d[c.Class];
    }

    private void ResetResults()
    {
        using (View.DeferRefresh()) { Rows.Clear(); }
        _paths.Clear(); Selection.Clear(); WarningList.Clear(); ErrorCount = 0; SummaryText = "";
        UpdateCounts(); UpdateShownCount(); RaiseResultState();
    }

    private MatchRowViewModel NewRow(RefMatch m) => new(m, OnRowChecked);

    private void Drain(int max)
    {
        var sink = _sink; if (sink == null || sink.Pending.IsEmpty) return;
        var reference = Reference?.File.Path;
        var batch = new List<MatchRowViewModel>();
        while (batch.Count < max && sink.Pending.TryDequeue(out var m))
        {
            if (string.Equals(m.File.Path, reference, StringComparison.OrdinalIgnoreCase)) continue;
            if (_paths.Add(m.File.Path)) batch.Add(NewRow(m));
        }
        if (batch.Count == 0) return;
        if (batch.Count > 40) { using (View.DeferRefresh()) foreach (var r in batch) Rows.Add(r); }
        else foreach (var r in batch) Rows.Add(r);
        UpdateCounts(); UpdateShownCount();
        OnPropertyChanged(nameof(HasRows)); OnPropertyChanged(nameof(CanExport));
    }

    private void ApplyResult(ReferenceSearchResult r)
    {
        _result = r; ErrorCount = r.Stats.Errors;
        WarningList.Clear(); foreach (var w in r.Warnings) WarningList.Add(w);
        var final = r.Matches.Where(m => !string.Equals(m.File.Path, r.Reference.Path, StringComparison.OrdinalIgnoreCase)).GroupBy(m => m.File.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        bool same = final.Count == Rows.Count;
        if (same)
        {
            var cur = Rows.ToDictionary(x => x.FullPath, x => x.Class, StringComparer.OrdinalIgnoreCase);
            same = final.All(m => cur.TryGetValue(m.File.Path, out var c) && c == m.Class);
        }
        if (same) return;     // what the user already sees is complete: do not rebuild the list (keeps the scroll position)
        using (View.DeferRefresh())
        {
            Rows.Clear(); _paths.Clear();
            foreach (var m in final) { _paths.Add(m.File.Path); var row = NewRow(m); row.SyncSelected(Selection.Contains(m.File.Path)); Rows.Add(row); }
        }
        var gone = Selection.Items.Where(s => !_paths.Contains(s.Path)).Select(s => s.Path).ToList();
        Selection.RemoveRange(gone);
    }

    // ---------------- selection ----------------
    private void OnRowChecked(MatchRowViewModel row, bool on)
    {
        if (on) Selection.Add(new RefSelected(row.FullPath, row.Kind, row.File.Size));
        else Selection.Remove(row.FullPath);
    }

    private void UpdateSelectionBar() { SelectedCount = Selection.Count; SelectedBytesText = UiFormat.Bytes(Selection.TotalBytes); }

    public void SetSelected(IEnumerable<MatchRowViewModel> rows, bool on)
    {
        foreach (var r in rows.ToList()) r.IsSelected = on;
    }

    public void ClearSelection()
    {
        foreach (var r in Rows) r.SyncSelected(false);
        Selection.Clear();
    }

    // ---------------- review folder move / undo (same flow as the library results) ----------------
    [ObservableProperty] private string? _toastText;
    [ObservableProperty] private bool _toastIsError;
    [ObservableProperty] private long? _undoOpId;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _busyText = "";
    public bool HasToast => !string.IsNullOrEmpty(ToastText);
    public bool CanUndo => UndoOpId != null;
    public Severity ToastSeverity => ToastIsError ? Severity.Caution : Severity.Success;
    partial void OnToastIsErrorChanged(bool value) => OnPropertyChanged(nameof(ToastSeverity));
    partial void OnToastTextChanged(string? value) => OnPropertyChanged(nameof(HasToast));
    partial void OnUndoOpIdChanged(long? value) => OnPropertyChanged(nameof(CanUndo));

    public void ShowToast(string text, bool error = false, long? undoOpId = null) { ToastIsError = error; ToastText = text; UndoOpId = undoOpId; }
    public void DismissToast() { ToastText = null; UndoOpId = null; }

    /// <summary>
    /// Builds the safe-removal plan for the ticked matches. The reference file is the kept copy of the one group: it can never be moved
    /// from here, and a match that changed after the search (size/time/hash) is refused by the plan.
    /// </summary>
    public async Task<RemovalPlan?> BuildRemovalPlanAsync()
    {
        var reference = Reference?.File; if (reference == null) return null;
        var picked = Selection.Items.ToList();
        var byPath = Rows.ToDictionary(r => r.FullPath, StringComparer.OrdinalIgnoreCase);
        var members = new List<RemovalMember> { RemovalMember.From(reference, false, GroupKind.Exact, "The reference file you chose: it always stays") };
        foreach (var p in picked)
        {
            if (!byPath.TryGetValue(p.Path, out var row)) continue;
            var f = row.File;
            string reason = row.Class == MatchClass.ExactBinary ? "Identical copy of your reference file (verified by SHA-256). You selected it."
                : "Modified or similar copy (an estimate, not proof). You selected it.";
            members.Add(new RemovalMember(f.Path, f.Size, f.ModifiedUtc, row.Class == MatchClass.ExactBinary ? f.Sha256 : null, true, row.Kind, reason));
        }
        var group = new RemovalGroup($"Copies of {RefName}", members);
        var label = $"Find copies of {RefName}: {picked.Count} file{(picked.Count == 1 ? "" : "s")}";
        var svc = AppState.Services.Quarantine;
        var roots = _searchedRoots.ToList();
        IsBusy = true; BusyText = "Checking the files before anything moves...";
        try { return await Task.Run(() => RemovalPlan.Build(svc, label, new[] { group }, FromHistory ? null : new RemovalPlanOptions { ScannedRoots = roots })); }
        finally { IsBusy = false; BusyText = ""; }
    }

    /// <summary>After a move: rows whose file is gone are dimmed and un-ticked.</summary>
    public void AfterMove()
    {
        foreach (var r in Selection.Items.Select(s => s.Path).ToList())
        {
            var row = Rows.FirstOrDefault(x => string.Equals(x.FullPath, r, StringComparison.OrdinalIgnoreCase));
            if (row != null && !File.Exists(row.FullPath)) row.Exists = false;
        }
        ClearSelection();
        foreach (var row in Rows.Where(x => x.Exists && !File.Exists(x.FullPath))) row.Exists = false;
    }

    public async Task UndoAsync()
    {
        if (UndoOpId is not long op) return;
        var svc = AppState.Services.Quarantine;
        IsBusy = true; BusyText = "Restoring files...";
        try
        {
            var r = await DupScout.App.Services.Dialogs.RestoreAsking(svc, op);
            ShowToast(r.Failed == 0 ? $"Restored {r.Succeeded} file{(r.Succeeded == 1 ? "" : "s")} to their original locations."
                : $"Restored {r.Succeeded}, could not restore {r.Failed}: {string.Join("; ", r.Messages.Take(2))}", r.Failed > 0);
            foreach (var row in Rows) row.Exists = File.Exists(row.FullPath);
            AppState.RaiseResultsChanged();
        }
        catch (Exception ex) { ShowToast("Could not restore: " + ex.Message, true); }
        finally { IsBusy = false; BusyText = ""; }
    }

    // ---------------- export ----------------
    public RefExportModel? BuildExportModel()
    {
        if (Reference == null) return null;
        var matches = Rows.Select(r => r.Match).OrderBy(m => m, RefMatchOrdering.Comparer(RefSortKey.Quality, false)).ToList();
        return new RefExportModel(Reference.File, Reference.TypeName, Reference.AnalysisSupport, _searchedRoots, _optionsSummary,
            _searchedUtc, DateTime.UtcNow, Cancelled, _result?.Stats.FilesEnumerated ?? 0, ErrorCount, WarningList.ToList(), matches);
    }

    public Task ExportAsync(string path)
    {
        var model = BuildExportModel() ?? throw new InvalidOperationException("Nothing to export.");
        return Task.Run(() => RefSearchExport.WriteFile(path, model));
    }

    // ---------------- recent searches ----------------
    public ObservableCollection<RecentSearch> Recent { get; } = new();
    public bool HasRecent => Recent.Count > 0;

    public async Task RefreshRecentAsync()
    {
        List<RecentSearch> rows;
        try
        {
            rows = await Task.Run(() => Svc.ListSearches().Take(8).Select(r => new RecentSearch(r.Id,
                System.IO.Path.GetFileName(r.ReferencePath) is { Length: > 0 } n ? n : r.ReferencePath,
                $"{r.Matches:N0} match{(r.Matches == 1 ? "" : "es")}  ·  {Fmt.When(r.CreatedUtc)}  ·  {Fmt.ScanRoots(r.Roots)}" +
                    (r.Status.Equals("Completed", StringComparison.OrdinalIgnoreCase) ? "" : "  ·  stopped early"),
                r.ReferencePath, !r.Status.Equals("Completed", StringComparison.OrdinalIgnoreCase), r.Roots)).ToList());
        }
        catch (Exception ex) { AppState.Services.Log.Warn("Could not list earlier reference searches: " + ex.Message); rows = new(); }
        Recent.Clear(); foreach (var r in rows) Recent.Add(r);
        OnPropertyChanged(nameof(HasRecent));
    }

    public async Task OpenSearchAsync(RecentSearch r)
    {
        if (IsRunning) return;
        ReferenceSearchResult? res = null; string? err = null;
        try { res = await Task.Run(() => Svc.LoadSearch(r.Id)); } catch (Exception ex) { err = ex.Message; }
        if (res == null) { ShowToast("That earlier search could not be opened" + (err == null ? "." : ": " + err), true); return; }
        ResetResults();
        FailureTitle = FailureText = null; Cancelled = res.Cancelled;
        ReferenceInfo? info = null;
        if (File.Exists(res.Reference.Path)) { try { info = await Svc.DescribeAsync(res.Reference.Path); } catch { } }
        info ??= new ReferenceInfo(res.Reference, res.Category, UiFormat.CategoryName(res.Category).TrimEnd('s'), "Not available",
            new[] { "The reference file is no longer at its original location. The saved results are shown below." });
        _refGen++; Reference = info; ReferenceError = null;
        _searchedRoots = r.Roots.Split('|', StringSplitOptions.RemoveEmptyEntries).ToList();
        _optionsSummary = new List<string> { "Settings of earlier searches are not stored." };
        _searchedUtc = DateTime.UtcNow;
        ApplyResult(res);
        Cancelled = res.Cancelled;
        FromHistory = true; ShowResultsView = true;
        ElapsedText = RefSearchText.ElapsedText(res.Stats.Elapsed);
        StageText = RefSearchText.StageText(Cancelled ? RefSearchStage.Cancelled : RefSearchStage.Done);
        BuildSummary(); UpdateCounts(); ApplyFilter(); RaiseResultState(); RefreshState();
    }

    // ---------------- navigation inside the page ----------------
    public void BackToSetup()
    {
        if (IsRunning) return;
        ShowResultsView = false;
        RefreshState();
    }

    public string DragHint { get; private set; } = "";
    public void SetDragHint(string hint) { DragHint = hint; OnPropertyChanged(nameof(DragHint)); OnPropertyChanged(nameof(IsDragging)); }
    public bool IsDragging => DragHint.Length > 0;
}
