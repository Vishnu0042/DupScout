using DupScout.Core.Ai;

namespace DupScout.App.Photos.Logic;

/// <summary>
/// The words of the photo-quality filter, in one place and without jargon: what each flag means, how it was measured, what a tile's badge says. Pure (no WPF), so it is tested.
/// Everything here describes a measurement for the user to look at; nothing suggests that DupScout will act on it.
/// </summary>
public static class QualityText
{
    /// <summary>Said once next to the filter: where the numbers come from and what they are used for.</summary>
    public const string HowMeasured = "Measured on this computer, not by AI. It is only a list to look at: nothing is deleted, moved or changed. Right-click a photo to mark it fine.";

    /// <summary>One or two plain sentences: what the flag means and what is NOT listed under it.</summary>
    public static string Explain(string flag) => flag switch
    {
        PhotoFlags.Blurry => "Blurry: very little fine detail (grain does not count as detail). Plain sky, fog or walls are never listed. Soft photos can be on purpose, so look before you decide.",
        PhotoFlags.Dark => "Too dark: nothing in the photo is bright, even its brightest spots are dark grey. Night photos with lights and dark-mode screenshots are not listed.",
        PhotoFlags.Over => "Over-exposed: washed out, mostly light and even the darkest parts are light grey. Bright snow or high-key photos with real shadows are not listed; white pages can be.",
        PhotoFlags.Fine => "Marked fine: photos you cleared. They are no longer listed as blurry, too dark or over-exposed. Right-click one to remove the mark.",
        PhotoFlags.Unreadable => "Cannot be measured: the picture could not be read (damaged or in a format DupScout cannot open), so measuring again would change nothing.",
        PhotoFlags.NotMeasured => "Not measured yet: new photos, or photos analysed before sharpness and exposure were measured. Measuring needs no download and changes nothing.",
        _ => HowMeasured,
    };

    /// <summary>The full wording for a tooltip.</summary>
    public static string Detail(string flag) => string.IsNullOrEmpty(flag) ? HowMeasured : Explain(flag) + "\n" + HowMeasured;

    /// <summary>The filter's entries with their counts, in menu order. Entries with nothing in them are left out, except the one currently chosen.</summary>
    public static IReadOnlyList<(string Value, string Text)> FilterEntries(IReadOnlyDictionary<string, int>? counts, string? chosen)
    {
        var l = new List<(string, string)> { ("", "Any quality") };
        foreach (var f in new[] { PhotoFlags.Blurry, PhotoFlags.Dark, PhotoFlags.Over, PhotoFlags.Fine, PhotoFlags.NotMeasured, PhotoFlags.Unreadable })
        {
            int n = counts?.GetValueOrDefault(f) ?? 0;
            if (n > 0 || string.Equals(f, chosen, StringComparison.OrdinalIgnoreCase) || f is PhotoFlags.Blurry or PhotoFlags.Dark or PhotoFlags.Over) l.Add((f, $"{f}  ({n:N0})"));
        }
        return l;
    }

    /// <summary>The badge on a tile: the flags that apply now, or "Marked fine".</summary>
    public static string Badge(PhotoInfo p) => p.MarkedFine ? (p.Technical is { Count: > 0 } ? PhotoFlags.Fine : "") : p.Technical is { Count: > 0 } t ? string.Join(", ", t) : "";

    /// <summary>Why a photo carries its badge, with its numbers in plain words. Empty when it has no badge.</summary>
    public static string BadgeTip(PhotoInfo p)
    {
        if (p.Quality == null || p.Technical is not { Count: > 0 }) return "";
        var q = p.Quality; var lines = new List<string>();
        if (p.MarkedFine) lines.Add("You marked this photo as fine, so it is not listed as " + string.Join(" or ", p.Technical.Select(t => t.ToLowerInvariant())) + ".");
        foreach (var t in p.Technical)
            lines.Add(t switch
            {
                PhotoFlags.Blurry => $"Blurry: edge detail score {q.Sharpness:0} (listed below {PhotoQuality.BlurBelow:0}; crisp photos usually score in the hundreds).",
                PhotoFlags.Dark => $"Too dark: the brightest spots reach only {q.Highlight:0} of 255 (listed below {PhotoQuality.DarkHighlightBelow:0}).",
                PhotoFlags.Over => $"Over-exposed: the middle of the photo is {q.Median:0} of 255 and even the darkest parts are {q.Shadow:0} (listed from {PhotoQuality.BrightShadowAtLeast:0}).",
                _ => t,
            });
        lines.Add("Measured from the pixels. Right-click to " + (p.MarkedFine ? "remove the mark." : "mark it as fine."));
        return string.Join("\n", lines);
    }

    /// <summary>The line under the filters: what is measured, with the not-measured count. Null when there is nothing to say. On a short window only the meaning is shown.</summary>
    public static string? Note(int total, int measured, string? chosen, bool qualitySort, bool compact = false, int unreadable = 0)
    {
        if (total == 0) return null;
        if (measured == 0) return $"Sharpness and exposure have not been measured yet for these {total:N0} photos. It needs no download and changes nothing.";
        if (measured == unreadable && unreadable == total) return $"None of these {total:N0} photos could be read, so none can be measured.";
        bool on = !string.IsNullOrEmpty(chosen) || qualitySort;
        string unmeasured = measured < total ? $" {total - measured:N0} of {total:N0} photos are not measured yet." : "";
        if (unreadable > 0) unmeasured += unreadable == 1 ? " 1 photo could not be read." : $" {unreadable:N0} photos could not be read.";
        if (!on) return measured < total ? unmeasured.Trim() : null;
        string head = !string.IsNullOrEmpty(chosen) ? Explain(chosen!) : "Sorted by the measured numbers. Plain pictures (sky, fog) and photos not measured yet come last.";
        return head + unmeasured + (compact ? "" : " " + HowMeasured);
    }

    public static bool NeedsMeasuring(int total, int measured) => total > 0 && measured < total;

    public static string SortLabel(PhotoSort s) => s switch { PhotoSort.Blurriest => "Blurriest first", PhotoSort.Darkest => "Darkest first", PhotoSort.Brightest => "Brightest first", _ => s.ToString() };
}
