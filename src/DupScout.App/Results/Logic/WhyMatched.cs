using DupScout.App.Compare;
using DupScout.Core.Models;

namespace DupScout.App.Results.Logic;

/// <summary>
/// The instant (no pixels read) part of "Why matched": what the scan itself stored about two files. Pixel evidence for pictures is added on demand
/// from the Core comparer. Every line is tagged Measured or Estimate and a similarity score is never presented as proof.
/// </summary>
public static class WhyMatched
{
    public static IReadOnlyList<EvidenceItem> FromScan(GroupKind kind, FileRecord reference, GroupMember member, bool needsReview)
    {
        var f = member.File; var list = new List<EvidenceItem>();
        EvidenceItem M(string text, BadgeKind k = BadgeKind.Success, string glyph = "") => new("Measured", true, text, k, glyph);
        EvidenceItem E(string text, BadgeKind k = BadgeKind.Caution, string glyph = "") => new("Estimate", false, text, k, glyph);

        if (ReferenceEquals(reference, f)) return list;
        bool sameSize = reference.Size == f.Size;
        bool sameSha = !string.IsNullOrEmpty(reference.Sha256) && string.Equals(reference.Sha256, f.Sha256, StringComparison.OrdinalIgnoreCase);

        if (kind == GroupKind.Exact || sameSha)
        {
            list.Add(sameSha ? M("Both files have the same SHA-256 fingerprint, so their content is identical byte for byte.")
                : M("The scan compared the content of these files byte for byte and found it identical."));
            list.Add(M(sameSize ? $"Both files are exactly {f.Size:N0} bytes." : "The sizes differ, which should not happen for identical content: compare before moving.", sameSize ? BadgeKind.Success : BadgeKind.Caution));
            if (reference.VolumeSerial != 0 && reference.VolumeSerial == f.VolumeSerial && reference.FileIndex == f.FileIndex)
                list.Add(M("Hard link: both names point to the same data on disk, so moving one frees no space.", BadgeKind.Caution, ""));
            return list;
        }

        var rel = string.IsNullOrWhiteSpace(member.Relation) ? null : member.Relation.Trim();
        if (rel != null) list.Add(new EvidenceItem("Measured", true, $"The scan classified this copy as: {rel}.", BadgeKind.Neutral, ""));
        if (!string.IsNullOrWhiteSpace(member.Method)) list.Add(new EvidenceItem("Measured", true, $"Method used by the scan: {member.Method}.", BadgeKind.Neutral, ""));
        if (member.Score != null && UiFormat.ScorePercent(member.Score) is { } pct)
            list.Add(E($"The method reported a score of {pct}. This is a score from an algorithm, not a probability and not proof that the files are the same.", BadgeKind.Neutral, ""));
        list.Add(kind switch
        {
            GroupKind.SimilarImage => needsReview
                ? E("The scan could not confirm these pictures as the same photo. They look alike, and may well be different photos.", BadgeKind.Caution)
                : E("The scan verified the picture structure. Open the comparison to see the aligned pixels.", BadgeKind.Info, ""),
            GroupKind.SimilarVideo => E("Videos are matched from sample frames. Different footage can look alike: play both before deciding.", BadgeKind.Caution),
            GroupKind.SimilarAudio => E("Audio is matched from a sound fingerprint. Different recordings can sound alike: listen to both before deciding.", BadgeKind.Caution),
            GroupKind.SimilarDocument => E("Documents are matched by how much of their text is shared. Open the text comparison to see what differs.", BadgeKind.Info, ""),
            _ => E("Similar, not identical. Compare before moving anything.", BadgeKind.Caution),
        });
        return list;
    }

    /// <summary>The honest one-line headline above a group: what kind of evidence the group rests on.</summary>
    public static string GroupHeadline(GroupKind kind, bool needsReview) => kind switch
    {
        GroupKind.Exact => "Confirmed identical: every file has exactly the same content.",
        GroupKind.SimilarImage when needsReview => "Possible match, not confirmed: these pictures look alike but could not be proven to be the same photo.",
        GroupKind.SimilarImage => "Confirmed same photo, modified: the pictures line up after resizing, cropping, rotating or re-compressing.",
        GroupKind.SimilarVideo => "Similar videos: they appear to show the same footage. Not identical files.",
        GroupKind.SimilarAudio => "Similar audio: the recordings sound alike. Not identical files.",
        GroupKind.SimilarDocument => "Similar documents: much of the text is shared. Not identical files.",
        _ => "Similar files. Not identical.",
    };
}
