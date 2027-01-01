namespace DupScout.App.Shell.Logic;

/// <summary>Which rail item is highlighted (<see cref="NavKey"/>) and which page is shown (<see cref="PageKey"/>) for a navigation key.</summary>
public sealed record NavTarget(string NavKey, string PageKey);

/// <summary>
/// Pure navigation rules (no WPF), shared by MainWindow and the tests.
/// Rail: Home, Scan, Results, Photos, Find copies, Review folder, History, Sort files | footer: AI models, Settings.
/// Every "--page" key stays reachable: dashboard, newscan, refsearch, results, exact, images, videos, documents, audio, allfiles, review,
/// quarantine, history, triage, performance, settings, models, photos, progress.
/// </summary>
public static class NavMap
{
    public static readonly string[] MainKeys = { "dashboard", "newscan", "results", "photos", "refsearch", "quarantine", "history", "triage" };
    public static readonly string[] FooterKeys = { "models", "settings" };

    public static bool IsRailKey(string key) => MainKeys.Contains(key) || FooterKeys.Contains(key);

    public static NavTarget Resolve(string? key, bool scanViewVisible, Func<string, bool> isResultsKey)
    {
        key = string.IsNullOrWhiteSpace(key) ? "dashboard" : key.Trim().ToLowerInvariant();
        string nav = key, page = key;
        if (key == "progress") nav = "newscan";
        else if (key == "newscan" && scanViewVisible) page = "progress";
        else if (isResultsKey(key)) { nav = "results"; page = "results"; }
        else if (key == "performance") nav = "settings";
        if (!IsRailKey(nav)) { nav = "dashboard"; page = "dashboard"; }
        return new NavTarget(nav, page);
    }

    /// <summary>
    /// Maps a result category (as used by Home tiles) to a results page key: exact, modified, possible, documents, videos, audio, allfiles
    /// (anything else opens the overview, key "results"). The old keys "images" and "review" still open the same pages (see ResultsHostPage).
    /// </summary>
    public static string ResultsKey(string? category) => (category ?? "").Trim().ToLowerInvariant() switch
    {
        "exact" or "exactduplicates" => "exact",
        "modified" or "modifiedcopies" or "similar" or "similarimages" or "images" or "photos" => "modified",
        "possible" or "possiblematches" or "review" => "possible",
        "documents" or "similardocuments" => "documents",
        "videos" or "similarvideos" => "videos",
        "audio" or "similaraudio" => "audio",
        "allfiles" or "other" => "allfiles",
        _ => "results",
    };
}
