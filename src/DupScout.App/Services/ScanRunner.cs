using System.Windows.Threading;
using DupScout.Core;
using DupScout.Core.Models;
using DupScout.Core.Scanning;

namespace DupScout.App.Services;

/// <summary>
/// Owns the one scan that can run at a time: ScanControl, cancellation, the latest progress and the final summary.
/// Progress is stored thread-safely and published to the UI thread by a 250 ms timer, so a fast engine never floods the UI.
/// </summary>
public sealed class ScanRunner
{
    public static ScanRunner Instance { get; } = new();

    private sealed class Sink : IProgress<ScanProgress>
    {
        public volatile ScanProgress? Latest;
        public void Report(ScanProgress value) => Latest = value;
    }

    private ScanControl? _control;
    private CancellationTokenSource? _cts;
    private Sink? _sink;
    private DispatcherTimer? _timer;

    public bool IsRunning { get; private set; }
    public bool IsPaused => _control?.IsPaused ?? false;
    public bool CancelRequested { get; private set; }
    public ScanProgress? Latest { get; private set; }
    public ScanSummary? Summary { get; private set; }
    public string? FailureMessage { get; private set; }
    public ScanOptions? Options { get; private set; }
    public string Label { get; private set; } = "";
    public DateTime StartedUtc { get; private set; }

    /// <summary>True from the moment a scan starts until the user dismisses its completion card.</summary>
    public bool ShowProgressView { get; private set; }

    /// <summary>Raised on the UI thread whenever progress or state changed.</summary>
    public event Action? Changed;
    /// <summary>Raised on the UI thread when a scan has ended (completed, cancelled or failed).</summary>
    public event Action<ScanSummary?>? Finished;

    public bool Start(ScanOptions options, string label)
    {
        if (IsRunning) return false;
        var svc = AppState.Services;
        // the optional AI picture comparison in a scan follows the one AI device choice (Settings > AI and graphics), resolved to a card NOW (ordinals are not stable)
        try
        {
            var ai = DupScout.Core.AppServices.DeviceFromSettings(svc.Settings); var sel = DupScout.Core.Ai.GpuSelector.Resolve(ai);
            options.Performance.Gpu = ai.Mode == DupScout.Core.Models.GpuMode.Off || sel.Adapter == null ? DupScout.Core.Models.GpuMode.Off : DupScout.Core.Models.GpuMode.Manual;
            options.Performance.GpuAdapterIndex = sel.Adapter?.Index ?? 0;
        }
        catch { }
        IsRunning = true; CancelRequested = false; ShowProgressView = true;
        Summary = null; FailureMessage = null; Latest = null;
        Options = options; Label = label; StartedUtc = DateTime.UtcNow;
        _control = new ScanControl();
        _cts = new CancellationTokenSource();
        _sink = new Sink();
        var control = _control; var ct = _cts.Token; var sink = _sink;

        _timer ??= new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick -= OnTick; _timer.Tick += OnTick; _timer.Start();
        svc.Log.Info($"Scan started ({label}): {string.Join(" | ", options.Roots)}");
        Changed?.Invoke();

        _ = Task.Run(async () =>
        {
            ScanSummary? summary = null; string? failure = null;
            try { summary = await svc.Engine.RunAsync(options, sink, control, ct); }
            catch (Exception ex) { failure = ex.Message; svc.Log.Error("Scan failed", ex); }
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => Complete(summary, failure, sink.Latest));
        });
        return true;
    }

    private void OnTick(object? s, EventArgs e)
    {
        if (_sink?.Latest != null) Latest = _sink.Latest;
        Changed?.Invoke();
    }

    private void Complete(ScanSummary? summary, string? failure, ScanProgress? last)
    {
        _timer?.Stop();
        if (last != null) Latest = last;
        Summary = summary; FailureMessage = failure; IsRunning = false;
        _cts?.Dispose(); _cts = null;
        if (summary != null && !summary.Cancelled && failure == null && summary.ScanId > 0)
        {
            AppState.CurrentScanId = summary.ScanId;
            AppState.RaiseResultsChanged();
        }
        AppState.Services.Log.Info(failure != null ? $"Scan failed: {failure}" : summary?.Cancelled == true ? "Scan cancelled" :
            $"Scan finished: {summary?.FilesIndexed} files, {summary?.ExactGroups} exact groups, {summary?.SimilarGroups} similar groups");
        Changed?.Invoke();
        Finished?.Invoke(summary);
    }

    public void Pause() { if (IsRunning) { _control?.Pause(); Changed?.Invoke(); } }
    public void Resume() { if (IsRunning) { _control?.Resume(); Changed?.Invoke(); } }
    public void Cancel()
    {
        if (!IsRunning) return;
        CancelRequested = true;
        _control?.Resume();            // a paused worker must wake up to observe cancellation
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        Changed?.Invoke();
    }

    /// <summary>Hides the completion card and returns the New scan page to normal.</summary>
    public void Dismiss()
    {
        if (IsRunning) return;
        ShowProgressView = false;
        Changed?.Invoke();
    }

    public double? Fraction => Latest is { OverallKnown: true } p ? p.Overall : null;
}
