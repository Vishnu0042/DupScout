using System.Windows;
using DupScout.App.Photos.Logic;
using DupScout.Core.Ai;
using DupScout.Core.Models;

namespace DupScout.App.Photos;

/// <summary>
/// The one photo-analysis run of the app. It lives outside the page, so leaving the Photos page does not stop it and coming back shows the same
/// progress. Progress reports are only stored here (any thread); the page reads them on a timer, so a fast analyser can never flood the UI thread.
/// Results are saved per photo as they are made, so Stop (or closing the app) loses nothing and the next run continues with what is missing.
/// </summary>
public static class PhotoIndexJob
{
    private static CancellationTokenSource? _cts;
    private static volatile IndexProgress? _latest;
    private sealed class Reporter(Action<IndexProgress> f) : IProgress<IndexProgress> { public void Report(IndexProgress v) => f(v); }

    public static bool IsRunning { get; private set; }
    public static bool IsStopping { get; private set; }
    public static IndexTracker? Tracker { get; private set; }
    public static IndexSummary? Summary { get; private set; }
    public static string? Error { get; private set; }
    public static bool WasStopped { get; private set; }
    public static IndexOptions? Options { get; private set; }
    public static IReadOnlyList<string> Engines { get; private set; } = Array.Empty<string>();
    public static DateTime Started { get; private set; }
    /// <summary>Raised on the UI thread when a run ended (finished, stopped or failed).</summary>
    public static event Action? Finished;

    private static DupScout.Core.AppServices Svc => AppState.Services;

    /// <summary>The names the engine reports for the steps this run will do, in order.</summary>
    public static IReadOnlyList<string> StagesFor(IndexOptions what)
    {
        var l = new List<string>(); var p = Svc.Photos;
        if (what.Similar && p.Has(ModelRole.SimilarPhotos)) l.Add("Similar photos");
        if (what.Text && p.Has(ModelRole.TextSearch)) l.Add("Search by description");
        if (what.Objects && p.Has(ModelRole.Objects)) l.Add("Objects and people");
        if (what.Faces && p.Has(ModelRole.FaceRecognition)) l.Add("Faces and people");
        else if (what.Faces && p.Has(ModelRole.Faces)) l.Add("Faces");
        if (what.Quality) l.Add("Photo quality");
        return l;
    }

    public static bool Start(IndexOptions what, IReadOnlyList<string> roots)
    {
        if (IsRunning) return false;
        var stages = StagesFor(what);
        if (stages.Count == 0 || roots.Count == 0) return false;
        HookExit();
        IsRunning = true; IsStopping = false; WasStopped = false; Error = null; Summary = null; Options = what; Started = DateTime.UtcNow;
        Tracker = new IndexTracker(stages); _latest = null; Engines = Array.Empty<string>();
        _cts = new CancellationTokenSource(); var ct = _cts.Token; var folders = roots.ToList();
        _ = Task.Run(async () =>
        {
            try
            {
                Svc.Photos.Device = DupScout.Core.AppServices.DeviceFromSettings(Svc.Settings);
                Summary = await Svc.Photos.IndexAsync(folders, what, Svc.Settings.LastScan.Performance, new Reporter(p => _latest = p), ct);
            }
            catch (OperationCanceledException) { WasStopped = true; }
            catch (Exception ex) { Svc.Log.Error("Photo analysis failed", ex); Error = ex.Message; }
            finally
            {
                Pump(); if (Summary != null) Engines = Summary.Engines;
                try { Svc.Photos.ReleaseEngines(); Svc.Photos.InvalidateCaches(); } catch { }     // give the models' memory (video memory too) back
                IsRunning = false; IsStopping = false; _cts?.Dispose(); _cts = null;
                Application.Current?.Dispatcher.BeginInvoke(() => Finished?.Invoke());
            }
        });
        return true;
    }

    public static void Cancel() { var c = _cts; if (c == null) return; IsStopping = true; try { c.Cancel(); } catch (ObjectDisposedException) { } }

    private static bool _exitHooked;
    /// <summary>Closing the app mid-run must not tear the native model sessions down while a worker is still inside one: ask the run to stop and wait (briefly) until the models are released.</summary>
    private static void HookExit()
    {
        if (_exitHooked) return; _exitHooked = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => StopAndWait();
        if (Application.Current != null) Application.Current.Exit += (_, _) => StopAndWait();
    }

    public static void StopAndWait(int milliseconds = 6000)
    {
        if (!IsRunning) return;
        Cancel(); var sw = System.Diagnostics.Stopwatch.StartNew();
        while (IsRunning && sw.ElapsedMilliseconds < milliseconds) Thread.Sleep(40);
    }

    /// <summary>Copies the latest report into the tracker and refreshes which device each running model uses. Call from the UI timer.</summary>
    public static void Pump()
    {
        var t = Tracker; var p = _latest; if (t == null) return;
        if (p != null) t.Update(p, DateTime.UtcNow);
        if (IsRunning) { var e = Svc.Photos.EngineReport(); if (e.Count > 0) Engines = e; }
    }
}
