using DupScout.Core.Models;
using DupScout.Core.Scanning;

namespace DupScout.Core.Quarantine;

/// <summary>Why a file will NOT be moved. Every refusal comes with a plain-language reason shown to the user.</summary>
public enum RefusalKind
{
    InvalidPath, Protected, InReviewFolder, Missing, SystemFile, Link, OutsideScannedFolders,
    ChangedSinceScan, LastCopy, KeeperMissing, ReviewFolderUnusable, SameFile, Other,
}

public sealed record RemovalRefusal(string Path, RefusalKind Kind, string Reason);

public enum WarningKind { ReadOnly, CloudOnly, InUse, DifferentDrive, Hidden }
public sealed record RemovalWarning(WarningKind Kind, string Text);

/// <summary>One file of a group as the scan saw it. <see cref="Remove"/> is true only for files the user explicitly ticked.</summary>
public sealed record RemovalMember(string Path, long Size, DateTime ModifiedUtc, string? Sha256, bool Remove, GroupKind Kind = GroupKind.Exact, string? Reason = null)
{
    public static RemovalMember From(FileRecord f, bool remove, GroupKind kind, string? reason = null) =>
        new(f.Path, f.Size, f.ModifiedUtc, f.Sha256, remove, kind, reason);
}

/// <summary>
/// A set of files that are copies/versions of each other. At least one member that is NOT removed must survive, unchanged.
/// For "find copies of a file" the reference file is a member with Remove = false.
/// </summary>
public sealed record RemovalGroup(string Title, IReadOnlyList<RemovalMember> Members, long GroupId = 0)
{
    /// <summary>Builds the group from a library result group; <paramref name="removePaths"/> are the files the user ticked.</summary>
    public static RemovalGroup FromGroup(DuplicateGroup g, IEnumerable<string> removePaths, string? title = null)
    {
        var set = new HashSet<string>(removePaths, StringComparer.OrdinalIgnoreCase);
        var name = title ?? g.Members.Select(m => m.File.Name).FirstOrDefault() ?? $"Group {g.Id}";
        return new RemovalGroup(name, g.Members.Select(m => RemovalMember.From(m.File, set.Contains(m.File.Path), g.Kind)).ToList(), g.Id);
    }
}

public sealed record KeptFile(string Path, long Size, DateTime ModifiedUtc)
{
    /// <summary>Extra explanation, e.g. "You selected it, but it was refused (see below), so it stays where it is."</summary>
    public string? Note { get; init; }
}

/// <summary>One file that will be moved, with the evidence the dialog shows next to it.</summary>
public sealed record RemovalItem(PlannedMove Move, string GroupTitle, string Reason, IReadOnlyList<RemovalWarning> Warnings, IReadOnlyList<KeptFile> Kept)
{
    public string Path => Move.OriginalPath;
    public long Size => Move.Size;
    public string Name => System.IO.Path.GetFileName(Move.OriginalPath);
    public bool HasWarnings => Warnings.Count > 0;
}

/// <summary>What stays: per group, the kept files and how many copies leave.</summary>
public sealed record RemovalGroupSummary(string Title, IReadOnlyList<KeptFile> Kept, int MovedCount, long MovedBytes)
{
    /// <summary>The files of this group that move.</summary>
    public IReadOnlyList<RemovalItem> Items { get; init; } = Array.Empty<RemovalItem>();
}

public sealed class RemovalPlanOptions
{
    /// <summary>Folders the scan covered. When set, files outside them are refused (stale results must never reach other folders).</summary>
    public IReadOnlyList<string>? ScannedRoots { get; init; }
    /// <summary>Free bytes on the volume of the given path (tests inject this). Default: DriveInfo.</summary>
    public Func<string, long?>? FreeSpace { get; init; }
    /// <summary>Allowed difference between the saved and the current modified time (FAT stores 2 s resolution).</summary>
    public TimeSpan MtimeTolerance { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// The pure, unit-testable decision of "what exactly will be moved to the review folder, what stays, and what is refused and why".
/// Nothing is touched on disk while building it. Invariants:
///  * only files the user ticked (Remove = true) are ever candidates; nothing is chosen by an algorithm;
///  * at least one member of every group that is NOT moved, still exists, and is unchanged since the scan survives, otherwise
///    ALL removals of that group are refused ("last copy");
///  * protected locations, the review folder, links/system files, missing files and files changed since the scan are refused;
///  * the same file is never planned twice.
/// QuarantineService.Execute re-checks the most important ones right before each move (keeper still there, file unchanged, hash equal to the scan).
/// </summary>
public sealed class RemovalPlan
{
    public string Label { get; }
    public string ReviewRoot { get; }
    public IReadOnlyList<RemovalItem> Items { get; }
    public IReadOnlyList<RemovalRefusal> Refused { get; }
    public IReadOnlyList<RemovalGroupSummary> Groups { get; }
    /// <summary>A reason the whole plan cannot run (for example not enough free space), or null.</summary>
    public string? Blocker { get; }

    public long TotalBytes => Items.Sum(i => i.Size);
    public int Count => Items.Count;
    public bool HasCrossVolume => Items.Any(i => !i.Move.SameVolume);
    public bool HasWarnings => Items.Any(i => i.HasWarnings);
    public bool CanExecute => Items.Count > 0 && Blocker == null;
    public int KeptCount => Groups.Sum(g => g.Kept.Count);

    /// <summary>Text of the one destructive-looking button. Never "Delete".</summary>
    public string ConfirmText => Count == 1 ? "Move 1 file to the review folder" : $"Move {Count:N0} files to the review folder";
    public const string ReassuranceText = "Nothing is deleted. The files are moved to the review folder, and you can put them back at any time.";

    private RemovalPlan(string label, string root, List<RemovalItem> items, List<RemovalRefusal> refused, List<RemovalGroupSummary> groups, string? blocker)
    { Label = label; ReviewRoot = root; Items = items; Refused = refused; Groups = groups; Blocker = blocker; }

    public static RemovalPlan Build(QuarantineService service, string label, IEnumerable<RemovalGroup> groups, RemovalPlanOptions? options = null)
    {
        options ??= new RemovalPlanOptions();
        var groupList = groups.ToList();
        var refused = new List<RemovalRefusal>();
        string root = service.Root;

        // ---- 1. per-file checks of everything the user ticked ----
        var scannedRoots = options.ScannedRoots?.Select(NormDir).ToList();
        var candidates = new List<(int G, RemovalMember M, string Full, FileInfo Info, List<RemovalWarning> Warn)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int gi = 0; gi < groupList.Count; gi++)
            foreach (var m in groupList[gi].Members.Where(x => x.Remove))
            {
                string full;
                if (ProtectedPaths.HasUnsafeName(m.Path)) { refused.Add(new(m.Path, RefusalKind.InvalidPath, ProtectedPaths.UnsafeNameReason)); continue; }
                try { full = System.IO.Path.GetFullPath(m.Path); }
                catch { refused.Add(new(m.Path, RefusalKind.InvalidPath, "The path is not valid.")); continue; }
                if (!seen.Add(full)) continue;
                if (service.Refusal(full) is { } block) { refused.Add(new(full, block.Kind, block.Reason)); continue; }
                if (scannedRoots != null && !scannedRoots.Any(r => Inside(full, r)))
                { refused.Add(new(full, RefusalKind.OutsideScannedFolders, "It is not inside the folders that were scanned, so the saved results may not describe it.")); continue; }
                FileInfo fi;
                try { fi = new FileInfo(full); if (!fi.Exists) { refused.Add(new(full, RefusalKind.Missing, "The file is no longer there (moved, renamed or already removed).")); continue; } }
                catch (Exception ex) { refused.Add(new(full, RefusalKind.Missing, "The file cannot be read: " + ex.Message)); continue; }
                if ((fi.Attributes & FileAttributes.System) != 0) { refused.Add(new(full, RefusalKind.SystemFile, "It is marked as a Windows system file.")); continue; }
                if (fi.LinkTarget != null || (fi.Attributes & FileAttributes.ReparsePoint) != 0) { refused.Add(new(full, RefusalKind.Link, "It is a shortcut/link to another place, not a real copy.")); continue; }
                if (ChangedSince(m, fi, options.MtimeTolerance, out var what))
                { refused.Add(new(full, RefusalKind.ChangedSinceScan, $"It was changed after the scan ({what}). It may no longer be a copy of the others, so it was left alone. Scan again to refresh the results.")); continue; }
                candidates.Add((gi, m, full, fi, Warnings(fi, root)));
            }

        // ---- 1b. one file under two paths is not two copies ----
        // Overlapping scan roots, a junction or a drive-letter mapping (subst) can list the SAME directory entry under two paths. Moving one path moves the other too, so a
        // "copy" that is only another path of the file that stays would take the kept copy away. (A hard link has its own entry and is a different case: moving it is safe.)
        var alias = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var finals = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? Final(string p) { if (!finals.TryGetValue(p, out var f)) finals[p] = f = Hasher.FinalPath(p); return f; }
        // an alias always has the same name, so files with different names are never looked up
        bool SameEntry(string x, string y) =>
            !string.Equals(x, y, StringComparison.OrdinalIgnoreCase)
            && string.Equals(System.IO.Path.GetFileName(x), System.IO.Path.GetFileName(y), StringComparison.OrdinalIgnoreCase)
            && Final(x) is { } fx && Final(y) is { } fy && string.Equals(fx, fy, StringComparison.OrdinalIgnoreCase);
        for (int gi = 0; gi < groupList.Count; gi++)
        {
            var cands = candidates.Where(c => c.G == gi).ToList(); if (cands.Count == 0) continue;
            foreach (var c in cands)
                foreach (var other in groupList[gi].Members)
                {
                    string of; try { of = System.IO.Path.GetFullPath(other.Path); } catch { continue; }
                    if (!SameEntry(c.Full, of)) continue;
                    bool otherIsTicked = cands.Any(x => string.Equals(x.Full, of, StringComparison.OrdinalIgnoreCase));
                    if (!otherIsTicked || string.Compare(c.Full, of, StringComparison.OrdinalIgnoreCase) > 0) { alias.Add(c.Full); break; }      // of two ticked names of one file, only the first is planned
                }
        }
        foreach (var path in alias)
            refused.Add(new(path, RefusalKind.SameFile, "It is the same file as another path in this group (reached through a link, a shared scan folder or a drive letter), not a separate copy. Moving it would also take away the copy you keep."));
        candidates.RemoveAll(c => alias.Contains(c.Full));

        // ---- 2. keeper survival: per group at least one non-removed member must remain, unchanged ----
        var removing = new HashSet<string>(candidates.Select(c => c.Full), StringComparer.OrdinalIgnoreCase);
        var keptByGroup = new Dictionary<int, List<KeptFile>>();
        var drop = new HashSet<int>();      // group indexes whose removals are all refused
        for (int gi = 0; gi < groupList.Count; gi++)
        {
            if (!candidates.Any(c => c.G == gi)) continue;
            var kept = new List<KeptFile>();
            foreach (var m in groupList[gi].Members)
            {
                string full; try { full = System.IO.Path.GetFullPath(m.Path); } catch { continue; }
                if (removing.Contains(full)) continue;
                if (candidates.Any(c => c.G == gi && SameEntry(c.Full, full))) continue;      // another name of a file that is being moved is not a surviving copy
                var fi = new FileInfo(full);
                if (!fi.Exists || ChangedSince(m, fi, options.MtimeTolerance, out _)) continue;
                if (IsInsideReview(full, root)) continue;      // a copy inside the review folder is not a surviving original
                kept.Add(new KeptFile(full, fi.Length, fi.LastWriteTimeUtc)
                {
                    Note = m.Remove ? "You selected it, but it cannot be moved (see the list of files that will NOT be moved), so it stays where it is." : null,
                });
            }
            if (kept.Count == 0) drop.Add(gi); else keptByGroup[gi] = kept;
        }
        foreach (var gi in drop)
            foreach (var c in candidates.Where(c => c.G == gi))
                refused.Add(new(c.Full, RefusalKind.LastCopy,
                    "This would leave no copy in its place: every file of this group is selected, or the others are missing or changed. DupScout always keeps at least one copy."));
        candidates.RemoveAll(c => drop.Contains(c.G));

        // ---- 3. destination checks ----
        string? blocker = service.RootProblem;      // an unusable review folder (inside a Windows or system location) blocks the whole plan
        long crossBytes = candidates.Sum(c => SameVolume(c.Full, root) ? 0 : c.Info.Length);
        if (candidates.Count > 0)
        {
            var free = (options.FreeSpace ?? DefaultFreeSpace)(root);
            long need = crossBytes;      // same-volume moves are renames and need no extra space
            if (blocker == null && free != null && need > 0 && free.Value < need + (64L << 20))
                blocker = $"The review folder's drive has {FormatBytes(free.Value)} free but {FormatBytes(need)} must be copied there first. Free some space or choose another review folder in Settings.";
        }

        // ---- 4. build items using the service's own planner so paths and journal names stay identical ----
        var items = new List<RemovalItem>();
        var itemGroup = new List<int>();
        var plan = service.Plan(label, candidates.Select(c => (c.Full, c.M.Kind)));
        var byPath = plan.Moves.ToDictionary(m => m.OriginalPath, StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
        {
            if (!byPath.TryGetValue(c.Full, out var pm)) continue;     // the service refused it (race): it is listed below
            var keep = keptByGroup[c.G];
            var move = pm with
            {
                ExpectedSize = c.M.Size > 0 ? c.M.Size : null,
                ExpectedModifiedUtc = c.M.ModifiedUtc == default ? null : c.M.ModifiedUtc,
                ExpectedSha256 = string.IsNullOrEmpty(c.M.Sha256) ? null : c.M.Sha256,
                Keepers = keep.Select(k => new KeeperRef(k.Path, k.Size, k.ModifiedUtc)).ToList(),
            };
            var warns = c.Warn.ToList();
            if (!move.SameVolume) warns.Add(new(WarningKind.DifferentDrive, "On a different drive than the review folder: it is copied, verified with SHA-256, and only then removed from its place."));
            items.Add(new RemovalItem(move, groupList[c.G].Title, c.M.Reason ?? "You selected this copy to review.", warns, keep));
            itemGroup.Add(c.G);
        }
        foreach (var r in plan.Refused) refused.Add(new(r, RefusalKind.Other, r));

        var summaries = new List<RemovalGroupSummary>();
        for (int gi = 0; gi < groupList.Count; gi++)
        {
            if (!keptByGroup.TryGetValue(gi, out var k)) continue;
            var its = items.Where((_, idx) => itemGroup[idx] == gi).ToList();
            if (its.Count > 0) summaries.Add(new RemovalGroupSummary(groupList[gi].Title, k, its.Count, its.Sum(i => i.Size)) { Items = its });
        }
        return new RemovalPlan(label, root, items, refused, summaries, blocker);
    }

    /// <summary>The service-level plan (what QuarantineService.Execute runs). Same moves, with the safety expectations attached.</summary>
    public QuarantinePlan ToQuarantinePlan() => new(Label, ReviewRoot, Items.Select(i => i.Move).ToList(), Refused.Select(r => $"{r.Path}: {r.Reason}").ToList());

    // ---------------- helpers ----------------
    internal static bool ChangedSince(RemovalMember m, FileInfo fi, TimeSpan tol, out string what)
    {
        what = "";
        if (m.Size > 0 && fi.Length != m.Size) { what = "its size is different now"; return true; }
        if (m.ModifiedUtc != default && (fi.LastWriteTimeUtc - m.ModifiedUtc).Duration() > tol) { what = "its modified time is different now"; return true; }
        return false;
    }

    private static List<RemovalWarning> Warnings(FileInfo fi, string reviewRoot)
    {
        var w = new List<RemovalWarning>();
        var a = fi.Attributes;
        if ((a & FileAttributes.ReadOnly) != 0) w.Add(new(WarningKind.ReadOnly, "Marked read-only. It is moved anyway; restoring puts it back as it was."));
        if ((a & (FileAttributes.Offline | (FileAttributes)0x400000 /* RECALL_ON_DATA_ACCESS */ | (FileAttributes)0x40000 /* RECALL_ON_OPEN */)) != 0)
            w.Add(new(WarningKind.CloudOnly, "Stored in the cloud (not fully on this PC). Moving it may download it first, which can be slow."));
        if ((a & FileAttributes.Hidden) != 0) w.Add(new(WarningKind.Hidden, "Hidden file."));
        if (w.Any(x => x.Kind == WarningKind.CloudOnly)) return w;      // opening a cloud placeholder would download it just to look: skip the in-use probe
        try { using var _ = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (IOException) { w.Add(new(WarningKind.InUse, "Another program is using it right now. If it cannot be moved, close that program and try again.")); }
        catch (UnauthorizedAccessException) { /* access problems are reported when moving */ }
        return w;
    }

    private static string NormDir(string p) => System.IO.Path.GetFullPath(p).TrimEnd('\\') + "\\";
    private static bool Inside(string full, string rootWithSlash) => full.StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase);
    private static bool IsInsideReview(string full, string root) => Inside(full, NormDir(root));
    private static bool SameVolume(string a, string b) => string.Equals(System.IO.Path.GetPathRoot(a), System.IO.Path.GetPathRoot(b), StringComparison.OrdinalIgnoreCase);

    private static long? DefaultFreeSpace(string path)
    {
        try
        {
            var p = System.IO.Path.GetFullPath(path);
            while (!Directory.Exists(p)) { var up = System.IO.Path.GetDirectoryName(p); if (string.IsNullOrEmpty(up)) break; p = up; }
            return new DriveInfo(System.IO.Path.GetPathRoot(p)!).AvailableFreeSpace;
        }
        catch { return null; }
    }

    internal static string FormatBytes(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" }; double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return (i == 0 ? $"{v:N0}" : $"{v:N1}") + " " + u[i];
    }
}
