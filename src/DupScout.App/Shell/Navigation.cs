using DupScout.App.Shell.Logic;

namespace DupScout.App.Shell;

/// <summary>Cross-page navigation helpers (so Home tiles, the completed-scan hero and History do not each know page keys).</summary>
public static class Navigation
{
    private static readonly List<string> Pending = new();

    /// <summary>Opens the results page for a category: exact, modified, possible, images, documents, videos, audio, allfiles (anything else opens the overview).</summary>
    public static void OpenResults(string categoryKey) => AppState.Navigate?.Invoke(NavMap.ResultsKey(categoryKey));

    /// <summary>Opens the New scan page with these folders pre-selected (files are ignored: DupScout scans folders).</summary>
    public static void StartNewScanWith(IEnumerable<string> paths)
    {
        lock (Pending) { foreach (var p in paths) if (Directory.Exists(p) && !Pending.Contains(p, StringComparer.OrdinalIgnoreCase)) Pending.Add(p); }
        AppState.Navigate?.Invoke("newscan");
    }

    /// <summary>Folders waiting to be added by the New scan page (cleared when read).</summary>
    public static List<string> TakePendingFolders()
    {
        lock (Pending) { var l = Pending.ToList(); Pending.Clear(); return l; }
    }
}
