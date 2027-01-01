namespace DupScout.App.Pages.Logic;

/// <summary>What the user wants to find. Quick = exact copies only; Photos = exact + edited + similar pictures; Everything = every kind.</summary>
public enum ScanPreset { Quick, Photos, Everything, Custom }

/// <summary>Which "similar" analyses are on (exact copies are always checked).</summary>
public readonly record struct FindFlags(bool Images, bool Videos, bool Audio, bool Documents, bool Archives);

/// <summary>Pure mapping between the three friendly presets and the individual analysis switches kept under Advanced.</summary>
public static class ScanPresets
{
    public static FindFlags Flags(ScanPreset p) => p switch
    {
        ScanPreset.Quick => new(false, false, false, false, false),
        ScanPreset.Photos => new(true, false, false, false, false),
        ScanPreset.Everything => new(true, true, true, true, true),
        _ => new(true, true, true, true, true),
    };

    /// <summary>The preset these switches correspond to, or Custom when they match none of the three.</summary>
    public static ScanPreset Detect(FindFlags f) =>
        f == Flags(ScanPreset.Quick) ? ScanPreset.Quick :
        f == Flags(ScanPreset.Photos) ? ScanPreset.Photos :
        f == Flags(ScanPreset.Everything) ? ScanPreset.Everything : ScanPreset.Custom;

    public static string Title(ScanPreset p) => p switch
    {
        ScanPreset.Quick => "Quick",
        ScanPreset.Photos => "Photos",
        ScanPreset.Everything => "Everything",
        _ => "Custom",
    };

    public static string Description(ScanPreset p) => p switch
    {
        ScanPreset.Quick => "Finds exact copies only: files that are identical, byte for byte. The fastest option, and nothing needs checking by eye.",
        ScanPreset.Photos => "Finds exact copies, plus photos that were resized, re-saved or edited. Good for phone and camera folders.",
        ScanPreset.Everything => "Exact copies, similar photos, videos, music and documents, and archives. Takes the longest.",
        _ => "Your own mix of options from the Advanced section.",
    };

    public static string Glyph(ScanPreset p) => p switch
    {
        ScanPreset.Quick => "",       // lightning
        ScanPreset.Photos => "",      // picture
        ScanPreset.Everything => "",  // all apps / grid
        _ => "",
    };

    /// <summary>One-line summary of what will be looked for, for the Review step.</summary>
    public static string Summary(FindFlags f)
    {
        var parts = new List<string> { "exact copies" };
        if (f.Images) parts.Add("similar photos");
        if (f.Videos) parts.Add("similar videos");
        if (f.Audio) parts.Add("similar music");
        if (f.Documents) parts.Add("similar documents");
        if (f.Archives) parts.Add("archives");
        return parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
    }
}
