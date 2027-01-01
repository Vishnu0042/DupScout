using System.Windows.Controls;

namespace DupScout.App.Results;

/// <summary>
/// The single "Results" destination (rail item). Hosts the <see cref="ResultsHubPage"/>: overview plus one page per category.
/// Keys that select a category: results (overview), exact, modified, possible, documents, videos, audio, allfiles; the old keys images and review still work.
/// </summary>
public sealed class ResultsHostPage : UserControl
{
    private static readonly string[] Keys =
        { "results", "exact", "modified", "possible", "documents", "videos", "audio", "allfiles", "images", "review" };
    public static bool Handles(string key) => Keys.Contains(key);

    private readonly ResultsHubPage _hub = new();

    public ResultsHostPage()
    {
        System.Windows.Automation.AutomationProperties.SetName(this, "Results");
        Content = _hub;
    }

    public void Select(string key) => _hub.Select(key);

    /// <summary>The hub (for QA switches and tests).</summary>
    public ResultsHubPage Hub => _hub;
}
