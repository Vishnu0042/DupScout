using DupScout.Core.Compare;
using DupScout.Core.Models;

namespace DupScout.App.Results.Logic;

public sealed record MemberBadge(string Text, BadgeKind Kind, string Tip, string Glyph = "");

/// <summary>What the badge rules need to know about one copy. Built from the scan record alone (instant) or from a full quality assessment.</summary>
public sealed record MemberFacts(string Path, long Size, int Width, int Height, DateTime ModifiedUtc, FileCategory Category,
    int? JpegQuality = null, double? Blockiness = null, bool LikelyUpscaled = false, bool Damaged = false, string? DamageDetail = null,
    bool CameraOriginalLooking = false, bool QualityKnown = false)
{
    public long Pixels => (long)Math.Max(0, Width) * Math.Max(0, Height);

    public static MemberFacts FromRecord(FileRecord f) =>
        new(f.Path, f.Size, f.Meta?.Width ?? 0, f.Meta?.Height ?? 0, f.ModifiedUtc, f.Category);

    public static MemberFacts FromQuality(FileQuality q, FileRecord? rec = null)
    {
        bool camera = (q.Exif.Make != null || q.Exif.Model != null) && q.Exif.DateTaken != null && string.IsNullOrWhiteSpace(q.Exif.Software)
                      && !q.LikelyUpscaled && q.NameHints.Count == 0 && q.Eligible;
        return new MemberFacts(q.Path, q.SizeBytes, q.Width, q.Height, rec?.ModifiedUtc ?? q.ModifiedUtc, q.Category,
            q.JpegQuality, q.Blockiness, q.LikelyUpscaled, !q.Eligible, q.IntegrityDetail, camera, QualityKnown: true);
    }
}

/// <summary>
/// Derives the short badges on a copy's card. Every badge compares the copy with the other copies of the same group
/// (a badge never appears when all copies are equal) and says in its tooltip what it was derived from.
/// Words such as "Original-looking" are estimates and the tooltip says so.
/// </summary>
public static class MemberBadges
{
    public static IReadOnlyList<MemberBadge> Derive(IReadOnlyList<MemberFacts> all, MemberFacts me, string? recommendedPath, string? userKeeperPath)
    {
        var list = new List<MemberBadge>();
        bool same(string a, string? b) => b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        var effective = userKeeperPath ?? recommendedPath;

        if (same(me.Path, userKeeperPath))
            list.Add(new MemberBadge("Your choice", BadgeKind.Accent, "You chose to keep this copy. Nothing happens on disk until you move files yourself.", ""));
        if (same(me.Path, recommendedPath))
            list.Add(new MemberBadge("Recommended to keep", BadgeKind.Success, "DupScout's suggestion, based on measured quality. It is only a suggestion: you decide.", ""));

        if (me.Damaged)
            list.Add(new MemberBadge("Possible damage", BadgeKind.Danger, me.DamageDetail is { Length: > 0 } ? me.DamageDetail : "This file looks damaged or cut short; it is never recommended.", ""));

        var others = all.Where(o => !same(o.Path, me.Path)).ToList();
        if (others.Count == 0) return list;

        if (me.CameraOriginalLooking && !me.Damaged)
            list.Add(new MemberBadge("Original-looking", BadgeKind.Info,
                "Estimate: it has camera and date information, no editing software, and no sign of upscaling or a 'copy' name. Not proof that it is the original.", ""));

        if (me.Pixels > 0 && others.All(o => o.Pixels > 0) && others.All(o => me.Pixels >= o.Pixels * 1.05))
            list.Add(new MemberBadge("Higher resolution", BadgeKind.Neutral, $"{me.Width}×{me.Height} pixels: the most pixels in this group (not always more real detail).", ""));
        else if (me.Pixels > 0 && others.All(o => o.Pixels > 0) && others.All(o => me.Pixels * 1.05 <= o.Pixels))
            list.Add(new MemberBadge("Lower resolution", BadgeKind.Neutral, $"{me.Width}×{me.Height} pixels: the fewest pixels in this group.", ""));

        if (others.All(o => me.Size < o.Size * 0.95))
            list.Add(new MemberBadge("Smaller file", BadgeKind.Neutral, "The smallest file in this group. Smaller is not better by itself: it may be more compressed.", ""));

        var oldest = all.Min(a => a.ModifiedUtc); var newest = all.Max(a => a.ModifiedUtc);
        if (all.Count >= 2 && (newest - oldest) > TimeSpan.FromMinutes(1))
        {
            if (me.ModifiedUtc == oldest) list.Add(new MemberBadge("Older", BadgeKind.Neutral, "The earliest 'modified' date in this group.", ""));
            else if (me.ModifiedUtc == newest) list.Add(new MemberBadge("Newer", BadgeKind.Neutral, "The latest 'modified' date in this group.", ""));
        }

        if (!me.Damaged && IsLowerQuality(all, me, out var why))
            list.Add(new MemberBadge("Lower quality", BadgeKind.Caution, why, ""));
        return list;
    }

    /// <summary>Lower quality only from measured signals: clearly heavier JPEG compression, visible block artefacts, or an estimated upscale.</summary>
    public static bool IsLowerQuality(IReadOnlyList<MemberFacts> all, MemberFacts me, out string why)
    {
        why = "";
        var reasons = new List<string>();
        var qs = all.Where(a => a.JpegQuality != null).Select(a => a.JpegQuality!.Value).ToList();
        if (me.JpegQuality is int q && qs.Count >= 2 && q <= qs.Max() - 8) reasons.Add($"JPEG quality about {q} versus {qs.Max()} in the best copy");
        if (me.Blockiness is double b && b >= 0.2 && all.Any(a => a.Blockiness is double ob && ob + 0.1 < b)) reasons.Add("visible block artefacts");
        if (me.LikelyUpscaled) reasons.Add("estimate: it looks upscaled from a smaller picture");
        if (reasons.Count == 0) return false;
        why = "Lower quality than another copy: " + string.Join("; ", reasons) + ".";
        return true;
    }
}
