using DupScout.Core.Models;

namespace DupScout.App.Results.Logic;

public enum RelationClass { Exact, Resized, Recompressed, Cropped, Rotated, Mirrored, Similar, Other }

/// <summary>Maps the free-text relation stored with each group member to a visual class. Never upgrades "similar" to "identical".</summary>
public static class RelationInfo
{
    public static RelationClass Classify(string? relation, GroupKind kind)
    {
        var r = (relation ?? "").Trim().ToLowerInvariant();
        if (r.Length == 0) return kind == GroupKind.Exact ? RelationClass.Exact : RelationClass.Similar;
        if (r.Contains("exact") || r.Contains("identical")) return RelationClass.Exact;
        if (r.Contains("crop")) return RelationClass.Cropped;
        if (r.Contains("rotat")) return RelationClass.Rotated;
        if (r.Contains("mirror") || r.Contains("flip")) return RelationClass.Mirrored;
        if (r.Contains("resiz") || r.Contains("scaled") || r.Contains("thumbnail")) return RelationClass.Resized;
        if (r.Contains("compress") || r.Contains("re-enc") || r.Contains("reenc") || r.Contains("transcod") || r.Contains("re-encod")) return RelationClass.Recompressed;
        if (r.Contains("similar") || r.Contains("visual")) return RelationClass.Similar;
        return RelationClass.Other;
    }

    public static string Label(RelationClass c, GroupKind kind, string? raw = null) => c switch
    {
        RelationClass.Exact => "Exact duplicate",
        RelationClass.Resized => "Resized",
        RelationClass.Recompressed => kind == GroupKind.SimilarImage ? "Re-compressed" : "Re-encoded",
        RelationClass.Cropped => "Cropped",
        RelationClass.Rotated => "Rotated",
        RelationClass.Mirrored => "Mirrored",
        RelationClass.Similar => kind switch
        {
            GroupKind.SimilarImage => "Possible match - looks alike, may be a different photo",
            GroupKind.SimilarVideo => "Similar video - may be different footage",
            GroupKind.SimilarAudio => "Similar audio - may be a different recording",
            GroupKind.SimilarDocument => "Similar text - may be a different document",
            _ => "Similar - not identical"
        },
        _ => string.IsNullOrWhiteSpace(raw) ? "Related" : raw!.Trim()
    };

    /// <summary>Short filter label (relation filter on the similar-images page).</summary>
    public static string FilterLabel(RelationClass c) => c switch
    {
        RelationClass.Exact => "Exact copy", RelationClass.Resized => "Resized", RelationClass.Recompressed => "Re-compressed",
        RelationClass.Cropped => "Cropped", RelationClass.Rotated => "Rotated", RelationClass.Mirrored => "Mirrored",
        RelationClass.Similar => "Similar", _ => "Other"
    };

    /// <summary>True when the group's stored summary (dominant relations) mentions the relation class.</summary>
    public static bool SummaryMatches(string? summary, RelationClass filter)
    {
        if (string.IsNullOrWhiteSpace(summary)) return filter == RelationClass.Similar;
        foreach (var part in summary.Split(new[] { '/', ',', ';', '+' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Classify(part, GroupKind.SimilarImage) == filter) return true;
        return false;
    }

    /// <summary>Splits a stored summary into chips ("Resized / re-compressed" -> two chips).</summary>
    public static IReadOnlyList<string> Chips(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return Array.Empty<string>();
        return summary.Split(new[] { '/', ',', ';', '+' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s).Distinct().Take(4).ToList();
    }
}
