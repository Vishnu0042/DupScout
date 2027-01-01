using System.Text.RegularExpressions;
using DupScout.Core.Compare;
using DupScout.Core.Models;

namespace DupScout.Core.Scanning;

/// <summary>
/// Suggests (never applies) which member of a group the user may want to keep, with a human-readable reason.
/// Heuristics only: location, file name, resolution/quality, age. Size/age alone never decide "the original".
/// </summary>
public static partial class KeeperSuggester
{
    private static readonly string[] GoodFolders = { "pictures", "photos", "documents", "music", "videos", "originals", "masters", "library", "projects" };
    private static readonly string[] BadFolders = { "downloads", "temp", "tmp", "cache", "backup", "backups", "copy", "copies", "duplicate", "duplicates", "trash", "recycle", "old", "unsorted", "inbox" };

    [GeneratedRegex(@"(?i)(^copy of\b|[ _-]copy\b|\bcopy \(\d+\)|\(\d+\)(\.[^.]+)?$)")]
    private static partial Regex CopyName();

    public static void Apply(DuplicateGroup g)
    {
        if (g.Members.Count == 0) return;
        long maxPixels = g.Members.Max(m => Pixels(m.File));
        long maxSize = g.Members.Max(m => m.File.Size);
        long maxDur = g.Members.Max(m => m.File.Meta?.DurationMs ?? 0);
        var oldest = g.Members.Min(m => m.File.CreatedUtc < m.File.ModifiedUtc ? m.File.CreatedUtc : m.File.ModifiedUtc);
        bool resDiffers = g.Members.Select(m => Pixels(m.File)).Distinct().Count() > 1;
        bool sizeDiffers = g.Members.Select(m => m.File.Size).Distinct().Count() > 1;

        GroupMember? best = null; double bestScore = double.MinValue; List<string> bestReasons = new();
        foreach (var m in g.Members)
        {
            double s = 0; var why = new List<string>();
            var segs = m.File.Folder.Split('\\', StringSplitOptions.RemoveEmptyEntries).Select(x => x.ToLowerInvariant()).ToArray();
            if (segs.Any(x => GoodFolders.Contains(x))) { s += 2; why.Add("stored in a primary library folder"); }
            if (segs.Any(x => BadFolders.Contains(x))) { s -= 2; }
            if (CopyName().IsMatch(m.File.Name)) s -= 3; else { s += 1; why.Add("clean file name (no copy marker)"); }
            s -= m.File.Name.Length * 0.01;
            if (resDiffers && maxPixels > 0 && Pixels(m.File) == maxPixels) { s += 2; why.Add("highest resolution"); }
            if (maxDur > 0 && m.File.Meta?.DurationMs == maxDur && g.Members.Any(o => (o.File.Meta?.DurationMs ?? 0) < maxDur)) { s += 1; why.Add("longest duration"); }
            if (!resDiffers && sizeDiffers && m.File.Size == maxSize && g.Kind != GroupKind.Exact) { s += 0.5; why.Add("least compressed (largest) at same resolution"); }
            var created = m.File.CreatedUtc < m.File.ModifiedUtc ? m.File.CreatedUtc : m.File.ModifiedUtc;
            if (created == oldest && g.Members.Any(o => o.File.CreatedUtc != m.File.CreatedUtc)) { s += 0.5; why.Add("earliest date"); }
            if (s > bestScore) { bestScore = s; best = m; bestReasons = why; }
        }
        foreach (var m in g.Members) { m.IsSuggestedKeeper = false; m.KeeperReason = null; }
        best!.IsSuggestedKeeper = true;
        best.KeeperReason = (bestReasons.Count > 0 ? string.Join("; ", bestReasons) : "no strong signal; first by path order") + ". Suggestion only: you decide which file is the original.";
        g.ReclaimableBytes = Reclaimable(g.Members, best);
    }

    /// <summary>
    /// Measured suggestion (resolution with upscale detection, sharpness, compression artefacts, metadata, integrity ... see
    /// <see cref="QualityAssessor"/>). Decodes the members, so call it on demand (compare window, review page), not for every group of a scan.
    /// Marks the suggested keeper like <see cref="Apply"/> and returns the full recommendation (reasons, caveats, per-file "why not").
    /// Falls back to the cheap heuristic when nothing can be recommended (all members damaged) or the group has a single member.
    /// </summary>
    public static KeeperRecommendation? ApplyDeep(DuplicateGroup g, CancellationToken ct = default)
    {
        if (g.Members.Count < 2) { Apply(g); return null; }
        var rec = QualityAssessor.Assess(g.Members.Select(m => m.File).ToList(), ct: ct).Recommendation;
        var keeper = rec.KeepPath == null ? null : g.Members.FirstOrDefault(m => string.Equals(m.File.Path, rec.KeepPath, StringComparison.OrdinalIgnoreCase));
        if (keeper == null) { Apply(g); return rec; }
        foreach (var m in g.Members) { m.IsSuggestedKeeper = false; m.KeeperReason = null; }
        keeper.IsSuggestedKeeper = true;
        string conf = rec.Confidence switch { KeeperConfidence.Clear => "", KeeperConfidence.Slight => " (slight preference)", _ => " (no clear winner)" };
        keeper.KeeperReason = string.Join("; ", rec.Reasons) + conf + ". Suggestion only: you decide which file is the original.";
        g.ReclaimableBytes = Reclaimable(g.Members, keeper);
        return rec;
    }

    private static long Pixels(FileRecord f) => (long)(f.Meta?.Width ?? 0) * (f.Meta?.Height ?? 0);

    /// <summary>Bytes freed if every member except the keeper were removed; hard links to the same physical file count once.</summary>
    public static long Reclaimable(IEnumerable<GroupMember> members, GroupMember keeper)
    {
        var seen = new HashSet<(ulong, ulong)>();
        if (keeper.File.VolumeSerial != 0) seen.Add((keeper.File.VolumeSerial, keeper.File.FileIndex));
        long total = 0;
        foreach (var m in members)
        {
            if (ReferenceEquals(m, keeper)) continue;
            if (m.File.VolumeSerial != 0 && !seen.Add((m.File.VolumeSerial, m.File.FileIndex))) continue;
            total += m.File.Size;
        }
        return total;
    }
}
