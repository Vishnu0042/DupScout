using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;
using DupScout.App.Pages.Logic;
using DupScout.App.Services;
using DupScout.App.Shell;
using DupScout.Core.Models;

namespace DupScout.App.Pages;

/// <summary>One row of the scan plan (a step the scan goes through).</summary>
public sealed partial class PhaseRowViewModel : ObservableObject
{
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private string _glyph = "";          // Segoe Fluent Icons: pending / running / done / skipped
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isDone;
    [ObservableProperty] private bool _isPending = true;
    [ObservableProperty] private bool _isSkipped;
    [ObservableProperty] private bool _isRunningNow;      // active and not paused: show the spinner
    [ObservableProperty] private bool _showBar;
    [ObservableProperty] private bool _barIndeterminate;
    [ObservableProperty] private double _barPercent;
}

public sealed partial class ScanProgressViewModel : ObservableObject
{
    public System.Collections.ObjectModel.ObservableCollection<PhaseRowViewModel> Phases { get; } = new();
    [ObservableProperty] private string _phaseTitle = "";
    [ObservableProperty] private bool _phaseIndeterminate = true;
    [ObservableProperty] private double _phasePercent;
    [ObservableProperty] private string _phaseText = "";
    [ObservableProperty] private string _skippedText = "0";
    [ObservableProperty] private string _overallBig = "";
    [ObservableProperty] private string _stepText = "";
    [ObservableProperty] private string _processedText = "-";
    [ObservableProperty] private string _remainingText = "-";
    [ObservableProperty] private string _phaseFraction = "";
    [ObservableProperty] private bool _hasPath;
    [ObservableProperty] private bool _hasErrors;
    [ObservableProperty] private bool _tilesLoading;
    public ObservableCollection<CategoryTile> ResultTiles { get; } = new();
    private long _tilesFor;

    [ObservableProperty] private string _title = "Scan";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private string _stageName = "";
    [ObservableProperty] private string _friendly = "";
    [ObservableProperty] private bool _indeterminate = true;
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _percentText = "";
    [ObservableProperty] private string _filesFound = "0";
    [ObservableProperty] private string _dataFound = "0 B";
    [ObservableProperty] private string _filesPerSec = "-";
    [ObservableProperty] private string _mbPerSec = "-";
    [ObservableProperty] private string _elapsed = "0:00";
    [ObservableProperty] private string _eta = "calculating...";
    [ObservableProperty] private string _currentPath = "";
    [ObservableProperty] private string _cpuText = "-";
    [ObservableProperty] private string _ramText = "-";
    [ObservableProperty] private long _errorCount;
    [ObservableProperty] private string _errorsText = "No problems so far";

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _stopping;
    [ObservableProperty] private bool _isDone;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _isStopped;
    [ObservableProperty] private bool _isFailed;
    [ObservableProperty] private string _resultHeadline = "";
    [ObservableProperty] private string _resultFiles = "";
    [ObservableProperty] private string _resultExact = "";
    [ObservableProperty] private string _resultSimilar = "";
    [ObservableProperty] private string _resultReclaim = "";
    [ObservableProperty] private string _resultDuration = "";
    [ObservableProperty] private string _resultErrors = "";
    [ObservableProperty] private string _resultNote = "";
    [ObservableProperty] private string _resultReport = "";

    public bool CanPause => IsRunning && !IsPaused && !Stopping;
    public bool CanResume => IsRunning && IsPaused && !Stopping;
    public bool CanCancel => IsRunning && !Stopping;
    public bool ShowResult => IsDone && IsCompleted;
    public bool ShowLive => !IsDone;
    public bool ShowSteps => !IsDone || IsStopped || IsFailed;
    public bool ShowStopped => IsStopped;
    public bool HasSimilar => true;
    public bool HasReport => ResultReport.Length > 0;
    partial void OnResultReportChanged(string value) => OnPropertyChanged(nameof(HasReport));

    public void Refresh()
    {
        var r = ScanRunner.Instance;
        var p = r.Latest;
        IsRunning = r.IsRunning; IsPaused = r.IsPaused; Stopping = r.IsRunning && r.CancelRequested;
        IsDone = !r.IsRunning && (r.Summary != null || r.FailureMessage != null);
        IsCompleted = IsDone && r.Summary is { Cancelled: false } && r.FailureMessage == null;
        IsStopped = IsDone && r.Summary is { Cancelled: true };
        IsFailed = IsDone && r.FailureMessage != null;
        OnPropertyChanged(nameof(CanPause)); OnPropertyChanged(nameof(CanResume)); OnPropertyChanged(nameof(CanCancel)); OnPropertyChanged(nameof(ShowResult));
        OnPropertyChanged(nameof(ShowLive)); OnPropertyChanged(nameof(ShowSteps)); OnPropertyChanged(nameof(ShowStopped));

        Subtitle = r.Options == null ? "" : $"{r.Label}: {Fmt.TrimMiddle(string.Join(", ", r.Options.Roots), 110)}";
        Title = IsRunning ? (Stopping ? "Stopping the scan..." : IsPaused ? "Scan paused" : "Scanning your files")
              : IsCompleted ? "Scan complete" : IsStopped ? "Scan stopped" : IsFailed ? "The scan could not finish" : "No scan is running";

        if (p != null)
        {
            StageName = p.PhaseTitle.Length > 0 ? p.PhaseTitle : Fmt.StageName(p.Stage);
            Friendly = Describe(p);
            // overall bar: an estimate across all planned steps, indeterminate until discovery has finished and the plan is known; never 100% until the scan is done
            Indeterminate = !p.OverallKnown && IsRunning;
            Percent = p.Overall * 100;
            PercentText = !IsRunning ? "" : !p.OverallKnown ? "Counting files - the total is not known yet"
                : $"{p.Overall:P0} of the whole scan (an estimate: each step shows its own exact progress)";
            OverallBig = ScanProgressFormat.OverallPercentText(p, IsCompleted) ?? "";
            StepText = ScanProgressFormat.StepOfCount(p) is { } st ? $"Step {st.Index} of {st.Count}" : "";
            ProcessedText = p.PhaseDeterminate ? Fmt.Number(p.FilesDone) : "-";
            RemainingText = ScanProgressFormat.Remaining(p) is { } rem ? Fmt.Number(rem) : "-";
            PhaseFraction = p.PhaseDeterminate ? Math.Min(p.PhaseFraction, 0.99).ToString("P0") : "";
            PhaseTitle = p.PhaseTitle;
            PhaseIndeterminate = !p.PhaseDeterminate; PhasePercent = p.PhaseFraction * 100;
            PhaseText = p.PhaseDeterminate ? $"{Fmt.Number(p.FilesDone)} of {Fmt.Number(p.FilesTotal)}{(p.PhaseEta is { } e ? $"  -  about {Fmt.Duration(e)} left in this step" : "")}"
                : p.Stage == ScanStage.Enumerating ? $"{Fmt.Number(p.FilesFound)} files found so far" : "Working - the length of this step cannot be predicted";
            SkippedText = Fmt.Number(p.Skipped);
            SyncPhases(p);
            FilesFound = Fmt.Number(p.FilesFound);
            DataFound = Fmt.Bytes(p.BytesFound);
            FilesPerSec = p.FilesPerSec > 0 && IsRunning && p.PhaseDeterminate ? p.FilesPerSec.ToString("N0") : "-";
            MbPerSec = p.MbPerSec > 0 && IsRunning ? p.MbPerSec.ToString("N1") : "-";
            Elapsed = Fmt.Clock(IsRunning ? DateTime.UtcNow - r.StartedUtc : p.Elapsed);
            Eta = !IsRunning ? "-" : p.PhaseEta is { } eta ? "about " + Fmt.Duration(eta) + " for this step" : p.PhaseDeterminate ? "calculating..." : "not predictable for this step";
            CurrentPath = Fmt.TrimMiddle(p.CurrentPath, 100);
            HasPath = CurrentPath.Length > 0 && IsRunning;
            ErrorCount = p.Errors;
            HasErrors = ErrorCount > 0;
        }
        else if (IsRunning)
        {
            StageName = "Getting ready"; Friendly = "Preparing the scan..."; Indeterminate = true; PercentText = ""; OverallBig = ""; StepText = ""; HasPath = false;
            Elapsed = Fmt.Clock(DateTime.UtcNow - r.StartedUtc);
        }
        ErrorsText = ErrorCount == 0 ? "No problems so far"
            : $"{Fmt.Number(ErrorCount)} file{(ErrorCount == 1 ? "" : "s")} could not be read (locked, no permission, or removed). They are skipped; nothing was changed.";

        if (IsDone)
        {
            OverallBig = IsCompleted ? "100%" : OverallBig;
            Indeterminate = false; Percent = IsCompleted ? 100 : Percent; PercentText = ""; PhaseIndeterminate = false; PhasePercent = IsCompleted ? 100 : PhasePercent; PhaseText = "";
            FillResult(r);
        }
    }

    private void SyncPhases(ScanProgress p)
    {
        if (Phases.Count != p.Phases.Count) { Phases.Clear(); foreach (var _ in p.Phases) Phases.Add(new PhaseRowViewModel()); }
        for (int i = 0; i < p.Phases.Count; i++)
        {
            var src = p.Phases[i]; var row = Phases[i];
            row.Title = src.Title; row.IsActive = src.State == PhaseState.Active; row.IsDone = src.State == PhaseState.Done;
            row.Glyph = ScanProgressFormat.PhaseGlyph(src.State);
            row.IsSkipped = src.State == PhaseState.Skipped; row.IsPending = src.State == PhaseState.Pending;
            row.IsRunningNow = src.State == PhaseState.Active && IsRunning && !IsPaused;
            row.ShowBar = row.IsActive; row.BarIndeterminate = row.IsActive && !src.Determinate; row.BarPercent = src.Fraction * 100;
            row.Detail = src.State switch
            {
                PhaseState.Done => src.Total > 0 ? $"done - {Fmt.Number(src.Total)}" : "done",
                PhaseState.Active => src.Determinate ? $"{src.Fraction:P0} - {Fmt.Number(src.Done)} of {Fmt.Number(src.Total)}" : "in progress",
                PhaseState.Skipped => "nothing to do",
                _ => "waiting",
            };
        }
    }

    private static string Describe(ScanProgress p) => p.Stage switch
    {
        ScanStage.Enumerating => "Listing the files in your chosen locations. This only reads names and sizes.",
        ScanStage.Fingerprinting => "Taking a quick fingerprint of files that could be identical.",
        ScanStage.Hashing => "Confirming which files are really identical by comparing their full contents.",
        ScanStage.Analyzing => "Reading pictures, videos, audio and documents so similar ones can be recognised.",
        ScanStage.Matching => p.PhaseTitle.StartsWith("Verifying") ? "Checking every possible match against the actual pixels so look-alikes are not reported as copies." : "Looking for files that are very similar and putting them into groups.",
        ScanStage.Saving => "Saving the results so you can review them.",
        ScanStage.Done => "All done.",
        ScanStage.Cancelled => "Stopped.",
        ScanStage.Failed => p.Message,
        _ => "Getting ready...",
    };

    private void FillResult(ScanRunner r)
    {
        if (r.FailureMessage != null)
        {
            ResultHeadline = "Something went wrong while scanning";
            ResultNote = r.FailureMessage + "\nYour files were not changed. Work finished so far is saved, so scanning again continues from there.";
            return;
        }
        var s = r.Summary!;
        if (s.Cancelled)
        {
            ResultHeadline = "The scan was stopped before it finished";
            ResultNote = "Your files were not changed. Work finished so far is saved in the index, so the next scan of the same locations is much quicker. Results are only built when a scan completes.";
            return;
        }
        ResultHeadline = s.ExactGroups + s.SimilarGroups == 0 ? "No duplicates found" : "Review what was found";
        ResultFiles = $"{Fmt.Number(s.FilesIndexed)} files ({Fmt.Bytes(s.BytesIndexed)})";
        ResultExact = Fmt.Number(s.ExactGroups);
        ResultSimilar = Fmt.Number(s.SimilarGroups);
        ResultReclaim = Fmt.Bytes(s.ReclaimableBytes);
        ResultDuration = Fmt.Duration(s.Elapsed);
        ResultErrors = s.Errors == 0 ? "none" : Fmt.Number(s.Errors) + " skipped";
        ResultReport = s.Report == null ? "" : ScanReportText.Build(s.Report);
        _ = LoadTilesAsync(s.ScanId);
        ResultNote = s.ExactGroups + s.SimilarGroups == 0
            ? "Nothing to clean up in these locations."
            : "Nothing has been moved. Open the results to choose which copies to move to the review folder; you can restore them at any time.";
    }

    private async Task LoadTilesAsync(long scanId)
    {
        if (scanId <= 0 || scanId == _tilesFor) return;
        _tilesFor = scanId; TilesLoading = true;
        try
        {
            var tiles = await Task.Run(() => ResultsBreakdown.Load(scanId));
            ResultTiles.Clear(); foreach (var x in tiles) ResultTiles.Add(x);
        }
        catch (Exception ex) { AppState.Services.Log.Warn("Result categories failed: " + ex.Message); }
        finally { TilesLoading = false; }
    }

    public void UpdateLoad()
    {
        var m = SystemMonitor.Instance;
        CpuText = $"{m.CpuNow:0}%";
        RamText = Fmt.Bytes((long)(m.RamMbNow * 1048576));
    }
}
