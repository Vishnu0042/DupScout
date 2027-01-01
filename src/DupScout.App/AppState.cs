using DupScout.Core;

namespace DupScout.App;

/// <summary>Process-wide UI state shared between pages (frozen contract between shell pages and results pages).</summary>
public static class AppState
{
    /// <summary>Composition root. Set once in App.OnStartup before any window is created.</summary>
    public static AppServices Services { get; set; } = null!;

    /// <summary>Scan whose results the Results/Exact/Similar/... pages display. 0 = none yet.</summary>
    public static long CurrentScanId { get; set; }

    /// <summary>Raised (on the UI thread) when CurrentScanId changes, a scan completes, or a quarantine operation changed what is on disk.</summary>
    public static event Action? ResultsChanged;
    public static void RaiseResultsChanged() => ResultsChanged?.Invoke();

    /// <summary>Set by MainWindow. Keys: "dashboard","newscan","results","exact","images","videos","documents","audio","allfiles","quarantine","history","performance","settings".</summary>
    public static Action<string>? Navigate { get; set; }
}
