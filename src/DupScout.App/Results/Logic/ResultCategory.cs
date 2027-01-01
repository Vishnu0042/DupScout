using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.App.Results.Logic;

/// <summary>
/// The seven kinds of result a user can browse. Unrelated kinds are never mixed on one page.
/// "Visually similar photographs" (AI/semantic similarity) is deliberately NOT here: it is not a duplicate category and lives on the Photos page.
/// </summary>
public enum ResultCategory { Exact, Modified, Possible, Documents, Videos, Audio, Other }

public sealed record CategoryStat(ResultCategory Category, int Groups, int Files, long ReclaimBytes)
{
    public bool IsEmpty => Groups == 0;
}

public static class ResultCategories
{
    public static readonly ResultCategory[] All =
        { ResultCategory.Exact, ResultCategory.Modified, ResultCategory.Possible, ResultCategory.Documents, ResultCategory.Videos, ResultCategory.Audio, ResultCategory.Other };

    public static string Title(ResultCategory c) => c switch
    {
        ResultCategory.Exact => "Exact duplicates",
        ResultCategory.Modified => "Modified copies",
        ResultCategory.Possible => "Possible matches",
        ResultCategory.Documents => "Similar documents",
        ResultCategory.Videos => "Videos",
        ResultCategory.Audio => "Audio",
        _ => "Other files",
    };

    public static string ShortTitle(ResultCategory c) => c switch
    {
        ResultCategory.Exact => "Exact", ResultCategory.Modified => "Modified", ResultCategory.Possible => "Possible",
        ResultCategory.Documents => "Documents", ResultCategory.Videos => "Videos", ResultCategory.Audio => "Audio", _ => "Other",
    };

    /// <summary>One plain-language line under the page title. Possible matches say plainly that they are NOT confirmed.</summary>
    public static string Description(ResultCategory c) => c switch
    {
        ResultCategory.Exact => "Files with byte-for-byte identical content, confirmed by SHA-256. Safe to treat as the same file.",
        ResultCategory.Modified => "Pictures that are confirmed to show the same photo but were resized, re-compressed, cropped, rotated, mirrored or edited.",
        ResultCategory.Possible => "Look-alikes that could NOT be confirmed as the same picture. Many are different photos: look before you decide, nothing is selected for you.",
        ResultCategory.Documents => "Documents whose text is largely the same, such as saved versions or edited copies.",
        ResultCategory.Videos => "Videos that appear to show the same footage in different files or encodings.",
        ResultCategory.Audio => "Recordings that sound alike, such as the same song in different formats.",
        _ => "Archives and other kinds of file that are exact copies of each other.",
    };

    public static string Glyph(ResultCategory c) => c switch
    {
        ResultCategory.Exact => "", ResultCategory.Modified => "", ResultCategory.Possible => "",
        ResultCategory.Documents => "", ResultCategory.Videos => "", ResultCategory.Audio => "", _ => "",
    };

    /// <summary>Page key used by Navigation / NavMap (the ones the lead wires).</summary>
    public static string Key(ResultCategory c) => c switch
    {
        ResultCategory.Exact => "exact", ResultCategory.Modified => "modified", ResultCategory.Possible => "possible",
        ResultCategory.Documents => "documents", ResultCategory.Videos => "videos", ResultCategory.Audio => "audio", _ => "allfiles",
    };

    /// <summary>Maps any navigation key or category word to a category (null = overview). Old keys keep working: images -> Modified, review -> Possible.</summary>
    public static ResultCategory? FromKey(string? key) => (key ?? "").Trim().ToLowerInvariant() switch
    {
        "exact" or "exactduplicates" => ResultCategory.Exact,
        "modified" or "modifiedcopies" or "similar" or "similarimages" or "images" or "photos" => ResultCategory.Modified,
        "possible" or "possiblematches" or "review" => ResultCategory.Possible,
        "documents" or "similardocuments" => ResultCategory.Documents,
        "videos" or "similarvideos" => ResultCategory.Videos,
        "audio" or "similaraudio" => ResultCategory.Audio,
        "allfiles" or "other" or "otherfiles" => ResultCategory.Other,
        _ => null,
    };

    /// <summary>
    /// The single category a group belongs to (used for totals, so nothing is counted twice):
    /// a group that needs human judgement is a possible match whatever its kind; otherwise the kind decides.
    /// Exact copies of archives / unknown types are "Other files".
    /// </summary>
    public static ResultCategory Primary(GroupSummary g)
    {
        if (g.NeedsReview) return ResultCategory.Possible;
        return g.Kind switch
        {
            GroupKind.SimilarImage => ResultCategory.Modified,
            GroupKind.SimilarVideo => ResultCategory.Videos,
            GroupKind.SimilarAudio => ResultCategory.Audio,
            GroupKind.SimilarDocument => ResultCategory.Documents,
            GroupKind.SimilarArchive => ResultCategory.Other,
            _ => g.Category is FileCategory.Archive or FileCategory.Other ? ResultCategory.Other : ResultCategory.Exact,
        };
    }

    /// <summary>Whether a group is listed on a category's page. Identical to <see cref="Primary"/>.</summary>
    public static bool Includes(ResultCategory c, GroupSummary g) => Primary(g) == c;

    public static List<CategoryStat> Summarise(IReadOnlyList<GroupSummary> all)
    {
        var sums = new (int G, int F, long B)[All.Length];
        foreach (var g in all)
        {
            int i = (int)Primary(g);
            sums[i].G++; sums[i].F += g.MemberCount; sums[i].B += g.ReclaimableBytes;
        }
        return All.Select(c => new CategoryStat(c, sums[(int)c].G, sums[(int)c].F, sums[(int)c].B)).ToList();
    }

    /// <summary>Which relation filter makes sense on a page (resized / cropped ... only exist for pictures).</summary>
    public static bool ShowsRelationFilter(ResultCategory c) => c is ResultCategory.Modified or ResultCategory.Possible;
    public static bool ShowsTypeFilter(ResultCategory c) => c is ResultCategory.Exact or ResultCategory.Other or ResultCategory.Possible;
    public static bool ShowsScoreSort(ResultCategory c) => c is not (ResultCategory.Exact or ResultCategory.Other);
}
