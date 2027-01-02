using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;
using Microsoft.Data.Sqlite;

namespace DupScout.Core.Quarantine;

/// <summary>A copy that must still be in its place (and unchanged) when a file of its group is moved.</summary>
public sealed record KeeperRef(string Path, long? Size, DateTime? ModifiedUtc);

/// <summary>
/// One approved move. The optional Expected* values come from the scan (RemovalPlan fills them): the file is only moved when it still
/// matches them, and (when Keepers is set) only while at least one keeper still exists unchanged.
/// </summary>
public sealed record PlannedMove(string OriginalPath, string QuarantinePath, long Size, string GroupLabel, bool SameVolume, string? Warning)
{
    public long? ExpectedSize { get; init; }
    public DateTime? ExpectedModifiedUtc { get; init; }
    public string? ExpectedSha256 { get; init; }
    public IReadOnlyList<KeeperRef>? Keepers { get; init; }
}
public sealed record QuarantinePlan(string Label, string Root, IReadOnlyList<PlannedMove> Moves, IReadOnlyList<string> Refused)
{
    public long TotalBytes => Moves.Sum(m => m.Size);
    public bool HasCrossVolume => Moves.Any(m => !m.SameVolume);
}

public enum QItemState { Pending, Copied, Verified, Moved, Restored, Failed, RestoreFailed }
public sealed record QuarantineItem(long Id, long OpId, string OriginalPath, string QuarantinePath, string? Sha256, long Size, string State, string? Error, string? RestoredPath);
public sealed record QuarantineOp(long Id, DateTime CreatedUtc, string Kind, string? Label, string State, string Root, string? ManifestPath, int Items, int Restorable);
public sealed record OpResult(long OpId, int Succeeded, int Failed, IReadOnlyList<string> Messages, IReadOnlyList<FileOutcome>? Outcomes = null)
{
    public IReadOnlyList<FileOutcome> Files => Outcomes ?? Array.Empty<FileOutcome>();
    /// <summary>Restore only: items left in the review folder because they were changed there. Restoring them again with acceptChanged puts the changed file back.</summary>
    public IReadOnlyList<long> Changed { get; init; } = Array.Empty<long>();
}

/// <summary>Where a quarantined file would be restored to and whether anything is in the way.</summary>
public enum RestoreIssue { None, NameTaken, FolderWillBeCreated, DriveMissing, Protected, SourceMissing }
public sealed record RestoreTarget(QuarantineItem Item, string Target, RestoreIssue Issue, string Note)
{
    /// <summary>True when the user must pick another folder (the original place cannot be used).</summary>
    public bool NeedsOtherFolder => Issue is RestoreIssue.DriveMissing or RestoreIssue.Protected;
    public bool CanRestore => Issue != RestoreIssue.SourceMissing && !NeedsOtherFolder;
}

/// <summary>
/// Reversible "move to review folder" workflow. There is intentionally NO permanent-delete feature in this application:
/// the only file removal is the source side of an explicitly approved move, after the destination copy has been
/// hash-verified (cross-volume), and cleanup of our own partial copy files inside the quarantine folder after a failed copy.
/// Every operation is journaled in SQLite and in a JSON manifest next to the quarantined files.
/// </summary>
public sealed partial class QuarantineService
{
    private readonly Store _store; private readonly ILog _log; private readonly string _root;
    public string Root => _root;

    private readonly string[] _formerRoots;     // review folders the user chose earlier, from the settings, never from the history

    public QuarantineService(Store store, string root, ILog? log = null, IReadOnlyCollection<string>? formerRoots = null)
    {
        _formerRoots = (formerRoots ?? Array.Empty<string>()).Where(System.IO.Path.IsPathFullyQualified).ToArray();
        _store = store; _log = log ?? NullLog.Instance; _root = System.IO.Path.GetFullPath(root);
        var key = DbKey(store);
        _opLock = Gates.GetOrAdd(key, _ => new object());
        OperationLockName = @"Local\DupScout.Quarantine." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..24];
    }

    public static string CategoryFolder(GroupKind k) => k switch
    {
        GroupKind.Exact => "ExactDuplicates", GroupKind.SimilarImage => "SimilarImages", GroupKind.SimilarVideo => "SimilarVideos",
        GroupKind.SimilarDocument => "SimilarDocuments", GroupKind.SimilarAudio => "SimilarAudio", _ => "OtherDuplicates"
    };

    /// <summary>Builds a preview of exactly what would happen. Nothing touches disk. Protected/missing/inside-quarantine files are refused.</summary>
    public QuarantinePlan Plan(string label, IEnumerable<(string Path, GroupKind Kind)> selection)
    {
        var moves = new List<PlannedMove>(); var refused = new List<string>();
        var opDir = System.IO.Path.Combine(_root, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenSource = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int n = 0;
        foreach (var (path, kind) in selection)
        {
            string full;
            if (ProtectedPaths.HasUnsafeName(path)) { refused.Add($"{path}: {ProtectedPaths.UnsafeNameReason}"); continue; }
            try { full = System.IO.Path.GetFullPath(path); } catch { refused.Add($"{path}: invalid path"); continue; }
            if (!seenSource.Add(full)) continue;
            if (Refusal(full) is { } block) { refused.Add($"{full}: {block.Reason}"); continue; }
            if (!File.Exists(full)) { refused.Add($"{full}: file no longer exists"); continue; }
            var fi = new FileInfo(full);
            if ((fi.Attributes & FileAttributes.System) != 0) { refused.Add($"{full}: system file"); continue; }
            if (fi.LinkTarget != null || (fi.Attributes & FileAttributes.ReparsePoint) != 0) { refused.Add($"{full}: link/reparse point"); continue; }
            var destDir = System.IO.Path.Combine(opDir, CategoryFolder(kind));
            var dest = System.IO.Path.Combine(destDir, $"{++n:D4}_{Sanitize(fi.Name)}");
            while (!used.Add(dest) || File.Exists(dest)) dest = System.IO.Path.Combine(destDir, $"{++n:D4}_{Sanitize(fi.Name)}");
            bool same = string.Equals(System.IO.Path.GetPathRoot(full), System.IO.Path.GetPathRoot(_root), StringComparison.OrdinalIgnoreCase);
            moves.Add(new PlannedMove(full, dest, fi.Length, CategoryFolder(kind), same,
                same ? null : "Different drive: will copy, verify the hash, and only then remove the original."));
        }
        return new QuarantinePlan(label, _root, moves, refused);
    }

    /// <summary>Location-based refusal (protected place or the review folder itself) for a full path; null when the location is acceptable.</summary>
    public RemovalRefusal? Refusal(string fullPath)
    {
        if (IsInside(fullPath, _root)) return new(fullPath, RefusalKind.InReviewFolder, "It is already inside the review folder.");
        var why = ProtectedPaths.RemovalBlockReason(fullPath, new[] { _root });
        if (why != null) return new(fullPath, RefusalKind.Protected, why);
        // a folder link (junction / symbolic link) on the path can lead somewhere else entirely: judge the place the file really is in too
        var real = ResolveLinks(fullPath);
        if (!string.Equals(real, fullPath, StringComparison.OrdinalIgnoreCase))
        {
            if (IsInside(real, _root)) return new(fullPath, RefusalKind.InReviewFolder, "A folder link on its path leads into the review folder.");
            var why2 = ProtectedPaths.RemovalBlockReason(real, new[] { _root });
            if (why2 != null) return new(fullPath, RefusalKind.Protected, "A folder link on its path leads into a protected place. " + why2);
        }
        // what Windows itself says about where the file is (subst drives, 8.3 names, links of any kind): judged as well, because ResolveLinks only follows junctions and symbolic links by their stored targets
        var canon = ProtectedPaths.RealPath(fullPath);
        if (canon != null && !string.Equals(canon, fullPath, StringComparison.OrdinalIgnoreCase) && !string.Equals(canon, real, StringComparison.OrdinalIgnoreCase))
        {
            var canonRoot = ProtectedPaths.RealPath(_root);
            if (IsInside(canon, _root) || (canonRoot != null && IsInside(canon, canonRoot))) return new(fullPath, RefusalKind.InReviewFolder, "Its real location (a drive substitution or link on its path) is inside the review folder.");
            var why3 = ProtectedPaths.RemovalBlockReason(canon, new[] { _root });
            if (why3 != null) return new(fullPath, RefusalKind.Protected, "Its real location (a drive substitution or link on its path) is a protected place. " + why3);
        }
        return null;
    }

    /// <summary>
    /// The path with every folder link (junction or symbolic link) on it replaced by its real target, top down. Files are not followed (a file link is refused elsewhere).
    /// Unchanged when there is no link or it cannot be read. Pure path logic plus metadata reads: nothing is opened, moved or created.
    /// </summary>
    public static string ResolveLinks(string fullPath, bool lastIsFile = true)
    {
        try
        {
            var root = System.IO.Path.GetPathRoot(fullPath); if (string.IsNullOrEmpty(root)) return fullPath;
            var parts = fullPath[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            var cur = root; int substitutions = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                cur = System.IO.Path.Combine(cur, parts[i]);
                if ((lastIsFile && i == parts.Length - 1) || !Directory.Exists(cur)) continue;          // the last part is the file itself
                var di = new DirectoryInfo(cur);
                if ((di.Attributes & FileAttributes.ReparsePoint) == 0 || di.LinkTarget == null) continue;
                var target = di.ResolveLinkTarget(true);
                if (target != null && ++substitutions <= 32) cur = System.IO.Path.GetFullPath(target.FullName);
            }
            return cur;
        }
        catch { return fullPath; }
    }

    /// <summary>Same drive for the real locations (folder links resolved), not just the drive letters in the paths.</summary>
    private static bool SameRealVolume(string a, string b) =>
        string.Equals(System.IO.Path.GetPathRoot(ResolveLinks(System.IO.Path.GetFullPath(a))), System.IO.Path.GetPathRoot(ResolveLinks(System.IO.Path.GetFullPath(b))), StringComparison.OrdinalIgnoreCase);

    /// <summary>Null when the review folder may be used; otherwise why not (it lies inside a Windows or system location, directly or through a folder link).</summary>
    public string? RootProblem
    {
        get
        {
            var real = ResolveLinks(_root, lastIsFile: false);
            return ProtectedPaths.IsProtected(_root) || ProtectedPaths.IsProtected(real)
                ? "The review folder is inside a Windows or system location. Choose another review folder in Settings; DupScout never writes there." : null;
        }
    }

    /// <summary>True when a path recorded in the journal lies inside the review folder (the current one, or the one the operation was made with). The journal is a plain database / JSON file: a damaged or edited entry must not make DupScout move or delete a file that is not in the review folder.</summary>
    private bool InReviewArea(string quarantinePath, long opId, string? opRoot, string? opRecord = null, Dictionary<string, HashSet<string>>? read = null)
    {
        try
        {
            var full = ProtectedPaths.Full(quarantinePath);
            if (IsInside(full, _root)) return !ThroughLink(full, _root);
            foreach (var former in _formerRoots)
                if (ProtectedPaths.Full(former).TrimEnd('\\') is var f && IsInside(full, f)) return !ThroughLink(full, f);
            // The operation's folder comes from the database too. Another folder than today's is only believed when its own record of this
            // operation, a file in that folder, names this very file; a folder on another computer is never asked.
            if (string.IsNullOrWhiteSpace(opRoot) || ProtectedPaths.IsOtherComputer(opRoot)) return false;
            var old = ProtectedPaths.Full(opRoot).TrimEnd('\\');
            if (!IsInside(full, old) || ThroughLink(full, old)) return false;
            // only the file name is taken from the history: a rebuilt history keeps each record's original name, which is not its new number
            var name = System.IO.Path.GetFileName(opRecord ?? "");
            if (!RecordName.IsMatch(name)) name = $"op-{opId}.json";
            var record = System.IO.Path.Combine(old + "\\", "_manifests", name);
            if (read == null || !read.TryGetValue(record, out var listed))
            {
                listed = new(StringComparer.OrdinalIgnoreCase);
                if (File.Exists(record) && JsonSerializer.Deserialize<Manifest>(File.ReadAllText(record)) is { Items: { } items })
                    foreach (var i in items) listed.Add(ProtectedPaths.Full(i.QuarantinePath));
                if (read != null) read[record] = listed;
            }
            return listed.Contains(full);
        }
        catch { return false; }
    }

    private static readonly System.Text.RegularExpressions.Regex RecordName = new(@"^op-\d+\.json$");

    /// <summary>Whether a file the history says is in the review folder is still there. A place on another computer is only asked when it is in a folder the user chose.</summary>
    public bool Holds(string quarantinePath)
    {
        if (ProtectedPaths.IsOtherComputer(quarantinePath)
            && !_formerRoots.Append(_root).Any(r => quarantinePath.StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))) return false;
        return File.Exists(quarantinePath);
    }

    /// <summary>A folder or file link on the way from <paramref name="root"/> down to <paramref name="full"/> (the root itself may be one: the user chose it).</summary>
    internal static bool ThroughLink(string full, string root)
    {
        var cur = root.TrimEnd('\\') + "\\";
        var parts = full[cur.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            cur = System.IO.Path.Combine(cur, parts[i]);
            if ((i == parts.Length - 1 ? new FileInfo(cur).LinkTarget : new DirectoryInfo(cur).LinkTarget) != null) return true;
        }
        return false;
    }

    /// <summary>The record that may be rewritten after a restore: op-N.json directly in a _manifests folder of today's review folder, or of the operation's own when it is still there.</summary>
    private bool IsOurRecord(string path, string? opRoot)
    {
        try
        {
            var full = ProtectedPaths.Full(path);
            var dir = System.IO.Path.GetDirectoryName(full);
            if (dir == null || !RecordName.IsMatch(System.IO.Path.GetFileName(full))) return false;
            if (!string.Equals(System.IO.Path.GetFileName(dir), "_manifests", StringComparison.OrdinalIgnoreCase) || new DirectoryInfo(dir).LinkTarget != null) return false;
            var parent = System.IO.Path.GetDirectoryName(dir)?.TrimEnd('\\');
            bool Same(string folder) => string.Equals(parent, ProtectedPaths.Full(folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            return Same(_root) || (_formerRoots.Any(Same) && File.Exists(full)) || (!string.IsNullOrWhiteSpace(opRoot) && !ProtectedPaths.IsOtherComputer(opRoot) && Same(opRoot) && File.Exists(full));
        }
        catch { return false; }
    }

    private static bool IsInside(string path, string root) =>
        path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static string Sanitize(string name)
    {
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        if (name.Length <= 150) return name;
        // only the stem is cut: "....exe.jpg" must never turn into "....exe"
        var ext = System.IO.Path.GetExtension(name); if (ext.Length > 30) ext = ext[^30..];
        int keep = 150 - ext.Length; if (char.IsHighSurrogate(name[keep - 1])) keep--;
        return name[..keep].TrimEnd('.', ' ') + ext;
    }

    // ---------------- execute ----------------
    /// <summary>Runs a RemovalPlan the user confirmed. Every file is re-checked right before it moves (see MoveOne).</summary>
    public OpResult Execute(RemovalPlan plan, IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        if (!plan.CanExecute) throw new InvalidOperationException(plan.Blocker ?? "The plan has nothing to move.");
        return Execute(plan.ToQuarantinePlan(), progress, ct);
    }

    // Moves and restores run one at a time per service: two overlapping runs (a double click on "Undo", a restore started while a move is still running)
    // could otherwise act on the same file and leave the journal saying the opposite of what is on disk.
    // The lock is shared by every QuarantineService of the same database in this process (AppServices.ApplySettings makes a new service), and a named mutex extends it to other DupScout
    // windows/processes on the same database: one move or restore at a time, and startup recovery can tell "crashed" from "another window is working right now".
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _opLock;
    /// <summary>Name of the machine-session-wide mutex held while a move or restore runs (tests use it to play "another window").</summary>
    public string OperationLockName { get; }

    private static string DbKey(Store store)
    {
        string p; try { p = System.IO.Path.GetFullPath(store.Database.Path); } catch { p = store.Database.Path ?? ""; }
        return p.ToUpperInvariant();
    }

    private IDisposable EnterOperation()
    {
        var mutex = new Mutex(false, OperationLockName);
        try { mutex.WaitOne(); } catch (AbandonedMutexException) { /* a process died holding it: we own it now */ }
        return new MutexHold(mutex);
    }
    private sealed class MutexHold(Mutex m) : IDisposable { public void Dispose() { try { m.ReleaseMutex(); } catch { } m.Dispose(); } }

    private static int _running;
    /// <summary>True while any move or restore of this process is running (the window asks before closing then).</summary>
    public static bool AnyOperationRunning => Volatile.Read(ref _running) > 0;

    public OpResult Execute(QuarantinePlan plan, IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        lock (_opLock) { using (EnterOperation()) { Interlocked.Increment(ref _running); try { return ExecuteCore(plan, progress, ct); } finally { Interlocked.Decrement(ref _running); } } }
    }

    private OpResult ExecuteCore(QuarantinePlan plan, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        if (RootProblem is { } rootProblem) throw new InvalidOperationException(rootProblem);       // nothing is journaled or touched when the review folder is unusable
        _keeperHashes.Clear();
        long opId = InsertOp("Move", plan.Label, "Running", null);
        var manifestDir = System.IO.Path.Combine(_root, "_manifests"); Directory.CreateDirectory(manifestDir);
        if (new DirectoryInfo(manifestDir).LinkTarget != null) throw new InvalidOperationException("The review folder's _manifests folder is a link to somewhere else. Remove that link; DupScout does not write through it.");
        // an earlier record (left by a lost or rebuilt history) keeps its name: this one takes the next free number
        long number = opId;
        while (File.Exists(System.IO.Path.Combine(manifestDir, $"op-{number}.json"))) number++;
        var manifestPath = System.IO.Path.Combine(manifestDir, $"op-{number}.json");
        SetManifest(opId, manifestPath);
        var items = new List<(long Id, PlannedMove M)>();
        foreach (var m in plan.Moves) items.Add((InsertItem(opId, m.OriginalPath, m.QuarantinePath, m.Size, m.GroupLabel), m));
        WriteManifest(opId, plan.Label, manifestPath);      // journal exists BEFORE any file is touched

        int ok = 0, fail = 0, done = 0; var msgs = new List<string>(); var outcomes = new List<FileOutcome>();
        for (int idx = 0; idx < items.Count; idx++)
        {
            var (id, m) = items[idx];
            if (ct.IsCancellationRequested) { CancelRest(items, idx, outcomes, msgs); break; }
            try { var note = MoveOne(id, m, ct); ok++; outcomes.Add(new FileOutcome(m.OriginalPath, m.QuarantinePath, OutcomeKind.Moved, "Moved to the review folder", note)); }
            catch (OperationCanceledException) { SetItem(id, "Failed", "cancelled", null); outcomes.Add(new FileOutcome(m.OriginalPath, null, OutcomeKind.Cancelled, "Cancelled", "This file was not touched.")); CancelRest(items, idx + 1, outcomes, msgs); msgs.Add("Cancelled during " + m.OriginalPath); break; }
            catch (Exception ex)
            {
                var (kind, headline, guidance) = RemovalGuidance.Describe(ex);
                SetItem(id, "Failed", headline, null); fail++;
                msgs.Add($"{m.OriginalPath}: {headline}"); outcomes.Add(new FileOutcome(m.OriginalPath, null, kind, headline, guidance));
                _log.Warn($"Quarantine failed for {m.OriginalPath}: {ex}");
            }
            progress?.Report((++done, items.Count));
        }
        SetOpState(opId, fail == 0 ? "Completed" : ok == 0 ? "Failed" : "Partial");
        WriteManifest(opId, plan.Label, manifestPath);
        return new OpResult(opId, ok, fail, msgs, outcomes);
    }

    /// <summary>Items after a cancel were never touched: record that instead of leaving them "Pending" forever.</summary>
    private void CancelRest(List<(long Id, PlannedMove M)> items, int from, List<FileOutcome> outcomes, List<string> msgs)
    {
        if (from >= items.Count) return;
        for (int i = from; i < items.Count; i++)
        {
            SetItem(items[i].Id, "Failed", "cancelled before this file; not touched", null);
            outcomes.Add(new FileOutcome(items[i].M.OriginalPath, null, OutcomeKind.Cancelled, "Cancelled before this file", "Not touched."));
        }
        msgs.Add($"Cancelled by user; {items.Count - from:N0} remaining file(s) untouched.");
    }

    private static bool TimesDiffer(DateTime a, DateTime b) => (a - b).Duration() > TimeSpan.FromSeconds(2);

    /// <summary>Moves one file. Returns null normally, or a note for the user when the file IS in the review folder but something could not be completed.</summary>
    private string? MoveOne(long itemId, PlannedMove m, CancellationToken ct)
    {
        var src = m.OriginalPath; var dst = m.QuarantinePath;
        if (ProtectedPaths.HasUnsafeName(src)) throw new MoveRefusedException(RefusalKind.InvalidPath, ProtectedPaths.UnsafeNameReason);
        var srcInfo = new FileInfo(src);
        if (!srcInfo.Exists) throw new FileNotFoundException("Source no longer exists", src);
        if (Refusal(System.IO.Path.GetFullPath(src)) is { } block) throw new MoveRefusedException(block.Kind, block.Reason);
        // ---- safety re-checks right before touching anything (the dialog may have been open for minutes) ----
        if (m.ExpectedSize is long es && srcInfo.Length != es) throw new MoveRefusedException(RefusalKind.ChangedSinceScan, "the file's size changed after the scan");
        if (m.ExpectedModifiedUtc is DateTime em && TimesDiffer(srcInfo.LastWriteTimeUtc, em)) throw new MoveRefusedException(RefusalKind.ChangedSinceScan, "the file was edited after the scan");
        if (m.Keepers is { Count: > 0 } keepers && !keepers.Any(k => KeeperIntact(k)))
            throw new MoveRefusedException(RefusalKind.KeeperMissing, "no other copy of it is left in its place (the copy that should stay is missing or changed)");
        if (File.Exists(dst)) throw new IOException("Destination already exists (never overwritten)");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dst)!);
        var mtime = srcInfo.LastWriteTimeUtc; var ctime = srcInfo.CreationTimeUtc; long size = srcInfo.Length;
        // "same drive" must hold for the real locations: a folder link can put a file that looks local on another drive, where a rename would be an unverified copy-and-delete done by Windows
        bool sameVolume = m.SameVolume && SameRealVolume(src, dst);
        var identity = IdentityOf(src);
        var before = Hasher.Sha256Simple(src, ct);                // hash of what we are about to move
        if (m.ExpectedSha256 != null && !string.Equals(before, m.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new MoveRefusedException(RefusalKind.ChangedSinceScan, "its content is different from what the scan saw");
        // "exact duplicate" may rest on a saved result or a cached hash: the file that stays is read again, so the last copy of these bytes never moves
        if (m.GroupLabel == CategoryFolder(GroupKind.Exact) && m.Keepers is { Count: > 0 } twins)
        {
            bool unread = false;
            if (!twins.OrderBy(k => ProtectedPaths.IsOtherComputer(k.Path)).Any(k => { var same = HoldsSameContent(k, before, ct); unread |= same == null; return same == true; }))
                throw new MoveRefusedException(RefusalKind.KeeperMissing, unread
                    ? "the copy that should stay could not be read (in use, offline or online-only), so nothing was moved"
                    : "the copy that should stay no longer has the same content; scan again");
        }
        if (!sameVolume && (srcInfo.Attributes & FileAttributes.Encrypted) != 0)
            throw new MoveRefusedException(RefusalKind.Protected, "it is encrypted, and the copy on the other drive would not be; choose a review folder on the same drive");
        SetItem(itemId, "Pending", null, null, before);
        var attrs = srcInfo.Attributes;
        if (sameVolume)
        {
            File.Move(src, dst, overwrite: false);                // atomic rename on the same volume
            // From here on the file IS in the review folder. Nothing below may report it as "not touched" or "cancelled": the item is Moved (restorable) or really moved back.
            SetItem(itemId, "Copied", null, null);
            string? after = null; Exception? verifyError = null;
            try { Fault("after-rename", dst); after = Hasher.Sha256Simple(dst, CancellationToken.None); }       // not cancellable: a cancel here must not strand a moved file
            catch (Exception ex) { verifyError = ex; }
            if (verifyError != null)
            {
                _log.Warn($"Moved {src}, but the content check after the move failed: {verifyError.Message}");
                const string why = "The file was moved, but the check afterwards could not be completed (another program, for example a virus scanner, was using it). It is in the review folder and can be restored.";
                SetItem(itemId, "Moved", why, null);
                return why;
            }
            if (!string.Equals(before, after, StringComparison.Ordinal) || new FileInfo(dst).Length != size)
            {
                try { File.Move(dst, src, overwrite: false); }
                catch (Exception mex)
                {
                    const string why2 = "The file was moved and the check afterwards found a difference, but it could not be moved back. It is in the review folder; look at it before restoring.";
                    _log.Warn("Verification failed after move and the file could not be moved back: " + mex.Message);
                    SetItem(itemId, "Moved", why2, null);
                    return why2;
                }
                throw new IOException("Verification failed after move; file was moved back");
            }
            SetItem(itemId, "Verified", null, null);
        }
        else
        {
            // The copy is written under a reserved temporary name and only gets its final name after it is complete and its SHA-256 matches:
            // a crash, a cancel or a full disk can never leave a half-written file that looks like the real one.
            var tmp = dst + PartialSuffix;
            CopyToTemp(src, tmp, ct, "copy-chunk");
            try
            {
                Fault("copied", tmp);
                File.SetLastWriteTimeUtc(tmp, mtime); File.SetCreationTimeUtc(tmp, ctime);
                SetItem(itemId, "Copied", null, null);
                srcInfo.Refresh();      // the original must not have been edited while it was being copied
                if (!srcInfo.Exists || srcInfo.Length != size || srcInfo.LastWriteTimeUtc != mtime)
                    throw new MoveRefusedException(RefusalKind.ChangedSinceScan, "the file changed while it was being copied; the original was left untouched");
                var after = Hasher.Sha256Simple(tmp, ct);
                if (!string.Equals(before, after, StringComparison.Ordinal) || new FileInfo(tmp).Length != size)
                    throw new IOException("Hash verification failed after copy; original left untouched");
                File.Move(tmp, dst, overwrite: false);             // verified: only now does the copy get its real name
            }
            catch { RemoveOwn(tmp); throw; }
            try { File.SetAttributes(dst, attrs & KeptAttributes); } catch { /* attributes are best effort */ }
            SetItem(itemId, "Verified", null, null);
            if (!File.Exists(dst)) throw new IOException("Verified copy vanished; original left untouched");
            Fault("before-source-delete", src);
            try { DeleteIfUnchanged(src, size, mtime, before, attrs, identity); }        // sole source removal: approved cross-volume move, copy verified above
            catch { if (File.Exists(src)) RemoveOwn(dst); throw; }              // the original is still in place (changed, locked, being written): leave no stray copy behind
        }
        SetItem(itemId, "Moved", null, null);
        return null;
    }

    /// <summary>Suffix of the temporary name a copy has until it is complete and verified. Never the name of a finished file.</summary>
    public const string PartialSuffix = ".dupscout-partial";
    private const FileAttributes KeptAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive | FileAttributes.NotContentIndexed | FileAttributes.Temporary;

    /// <summary>
    /// Test hook: called at named points of a copy ("copy-chunk", "copied", "after-rename", "before-source-delete", "restore-chunk", "restore-copied") with the file concerned. Null in production.
    /// A test that blocks inside it freezes the operation exactly where a crash would stop it; one that throws simulates a failing disk.
    /// </summary>
    public Action<string, string>? FaultInjection { get; set; }
    private void Fault(string point, string path) => FaultInjection?.Invoke(point, path);

    /// <summary>
    /// Copies <paramref name="src"/> to the new file <paramref name="tmp"/> in 1 MB chunks that honour cancellation. The temporary file is created with CreateNew (an existing file is
    /// never touched) and removed again when anything goes wrong while it is being written.
    /// </summary>
    private void CopyToTemp(string src, string tmp, CancellationToken ct, string chunkPoint)
    {
        bool created = false;
        try
        {
            using var s = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var d = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            var buf = new byte[1 << 20]; int n;
            while ((n = s.Read(buf, 0, buf.Length)) > 0)
            {
                d.Write(buf, 0, n);
                Fault(chunkPoint, tmp);
                ct.ThrowIfCancellationRequested();
            }
            d.Flush(true);
            d.Dispose();
            KeepStreams(src, tmp);
        }
        catch { if (created) RemoveOwn(tmp); throw; }
    }

    /// <summary>
    /// A copy is a new file: Windows keeps more than the content in NTFS streams, among them the mark that says a file came from the internet. Each is copied over.
    /// A drive that cannot hold them (FAT, some servers) is logged, not refused. (Permissions are those of the folder the copy is written to, as with a copy in Explorer.)
    /// </summary>
    private void KeepStreams(string from, string to)
    {
        foreach (var name in ExtraStreams(from))
        {
            try
            {
                using var s = new FileStream(from + name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var d = new FileStream(to + name, FileMode.Create, FileAccess.Write, FileShare.None);
                s.CopyTo(d);
            }
            // a full disk or a stream another program holds is a failed copy (the original stays); only a drive that cannot hold streams is passed over
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException or NotSupportedException) && (ex.HResult & 0xFFFF) is not (32 or 33 or 39 or 112))
            {
                _log.Warn($"Extra information of the file ({name}{(name.StartsWith(":Zone.Identifier", StringComparison.OrdinalIgnoreCase) ? ", the downloaded-from-internet mark" : "")}) could not be kept on {to}: {ex.Message}");
            }
        }
    }

    /// <summary>Names of the streams a file has besides its content, as ":name:$DATA".</summary>
    private static List<string> ExtraStreams(string path)
    {
        var names = new List<string>();
        var full = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path.Replace('/', '\\');
        using var find = FindFirstStreamW(full, 0, out var data, 0);
        if (find.IsInvalid) return names;           // none, or a file system without streams
        do if (!string.Equals(data.Name, "::$DATA", StringComparison.OrdinalIgnoreCase)) names.Add(data.Name);
        while (FindNextStreamW(find, out data));
        return names;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindStreamData { public long Size; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name; }

    private sealed class FindHandle() : SafeHandleMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => FindClose(handle);
        [DllImport("kernel32.dll")] private static extern bool FindClose(IntPtr h);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern FindHandle FindFirstStreamW(string name, int level, out FindStreamData data, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextStreamW(FindHandle find, out FindStreamData data);

    private const long GuardHashLimit = 64L << 20;

    /// <summary>
    /// The only removal of a user's file (the source of an approved cross-drive move, or our review copy after a restore). One handle does everything: it asks for read and delete access and lets
    /// others only read, so opening it FAILS while any other program still has the file open for writing (late bytes of a live writer cannot be lost: NTFS updates size and time lazily while a writer
    /// holds a handle), and nobody can write, rename or replace it while we hold it. Through that handle the file must still be the one that was copied (volume and file number), with the same
    /// length, time and (up to 64 MB) SHA-256; then that same handle marks it for deletion, so what is removed is what was checked.
    /// Throws IOException when it is in use, MoveRefusedException when it changed; the file is untouched in both cases.
    /// </summary>
    private void DeleteIfUnchanged(string path, long size, DateTime mtimeUtc, string sha256, FileAttributes attrs, FileIdentity copied)
    {
        var info = new FileInfo(path);
        using var guard = info.Create(FileMode.Open, FileSystemRights.Read | FileSystemRights.Delete | FileSystemRights.Synchronize, FileShare.Read, 1, FileOptions.SequentialScan, null);
        info.Refresh();
        // a link is never followed to its target, and a file that took the place of the copied one (same size and time) has another file number
        if (info.LinkTarget != null || (copied != default && Hasher.GetIdentity(guard.SafeFileHandle) != copied))
            throw new MoveRefusedException(RefusalKind.ChangedSinceScan, "the file was replaced after it was copied; the original was left untouched");
        if (!info.Exists || info.Length != size || guard.Length != size || info.LastWriteTimeUtc != mtimeUtc)
            throw new MoveRefusedException(RefusalKind.ChangedSinceScan, "the file changed after it was copied; the original was left untouched");
        if (size <= GuardHashLimit)
        {
            var h = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(guard));
            if (!string.Equals(h, sha256, StringComparison.OrdinalIgnoreCase))
                throw new MoveRefusedException(RefusalKind.ChangedSinceScan, "the file's content changed after it was copied; the original was left untouched");
        }
        bool readOnly = (attrs & FileAttributes.ReadOnly) != 0;
        if (readOnly) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);       // the user approved the move; the verified copy keeps the read-only flag
        Fault("before-delete", path);
        uint delete = 0x1 | 0x2;   // delete, POSIX semantics: the name goes at once even while a reader (or a preview) still holds the file
        if (!SetFileInformationByHandle(guard.SafeFileHandle, 21 /* FileDispositionInfoEx */, ref delete, 4)
            && !SetFileInformationByHandle(guard.SafeFileHandle, 4 /* FileDispositionInfo, where the file system lacks the newer one: gone when the last handle closes */, ref delete, 1))
        {
            int error = Marshal.GetLastWin32Error();
            if (readOnly) { try { File.SetAttributes(path, attrs); } catch { } }
            var why = $"The original could not be removed: {new Win32Exception(error).Message}";
            throw error == 5 /* access denied */ ? new UnauthorizedAccessException(why) : new IOException(why, unchecked((int)0x80070000) | error);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle h, int infoClass, ref uint info, int size);

    /// <summary>Volume and file number of a file (all zero where the file system has none), to recognise it again later.</summary>
    private static FileIdentity IdentityOf(string path) { using var h = Hasher.OpenRead(path); return Hasher.GetIdentity(h); }

    private readonly Dictionary<(string, long, DateTime), string> _keeperHashes = new();     // one operation: a kept file is read once, however many copies leave

    // null: it could not be read (which says nothing about its content)
    private bool? HoldsSameContent(KeeperRef k, string sha256, CancellationToken ct)
    {
        if (!KeeperIntact(k)) return false;
        try
        {
            var fi = new FileInfo(k.Path);
            if (((int)fi.Attributes & (0x00040000 | 0x00400000 | (int)FileAttributes.Offline)) != 0) return null;    // online-only: reading it would download it
            var key = (k.Path, fi.Length, fi.LastWriteTimeUtc);
            if (!_keeperHashes.TryGetValue(key, out var h)) _keeperHashes[key] = h = Hasher.Sha256Simple(k.Path, ct);
            return string.Equals(h, sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static bool KeeperIntact(KeeperRef k)
    {
        try
        {
            var fi = new FileInfo(k.Path);
            if (!fi.Exists) return false;
            if (k.Size is long s && fi.Length != s) return false;
            if (k.ModifiedUtc is DateTime t && TimesDiffer(fi.LastWriteTimeUtc, t)) return false;
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Removes only a file this application itself wrote as an unfinished or rejected copy: a temporary file with the reserved suffix, or a copy inside the review folder.
    /// Anything else is refused. This is the one place that cleans up our own temporary files.
    /// </summary>
    private void RemoveOwn(string path)
    {
        try
        {
            var full = System.IO.Path.GetFullPath(path);
            if (!File.Exists(full)) return;
            if (!full.EndsWith(PartialSuffix, StringComparison.OrdinalIgnoreCase) && !IsInside(full, _root)) { _log.Warn("Refused to remove a file that is not ours: " + full); return; }
            var a = File.GetAttributes(full);
            if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(full, a & ~FileAttributes.ReadOnly);
            File.Delete(full);
        }
        catch (Exception ex) { _log.Warn("Could not remove our own temporary copy: " + ex.Message); }
    }

    // ---------------- restore ----------------
    /// <summary>
    /// Restores items of an operation (or a subset) to their original locations, or into <paramref name="alternateFolder"/> when given
    /// (for example when the original folder or drive is gone). Never overwrites: collisions get a "(restored N)" suffix.
    /// </summary>
    /// <summary>
    /// <see cref="ProtectedPaths.RemovalBlockReason"/> for the place as spelled, and again for where Windows says its nearest existing folder really is (links, subst drives, short names).
    /// A network place is judged by its name only: asking about it would contact that computer.
    /// </summary>
    private string? RestoreBlockReason(string wanted, bool mayContact)
    {
        if (ProtectedPaths.RemovalBlockReason(wanted, new[] { _root }) is { } no) return no;
        if (ProtectedPaths.IsOtherComputer(wanted))       // short names over there are only expanded by asking it, which is for Restore, not for a preview
            return mayContact ? ProtectedPaths.RemovalBlockReason(System.IO.Path.GetFullPath(ProtectedPaths.Local(wanted)), new[] { _root }) : null;
        var full = ProtectedPaths.Local(wanted);
        var dir = System.IO.Path.GetDirectoryName(full); var rest = System.IO.Path.GetFileName(full);
        while (dir != null && !Directory.Exists(dir)) { rest = System.IO.Path.Combine(System.IO.Path.GetFileName(dir), rest); dir = System.IO.Path.GetDirectoryName(dir); }
        return dir != null && ProtectedPaths.RealPath(dir) is { } real ? ProtectedPaths.RemovalBlockReason(System.IO.Path.Combine(real, rest), new[] { _root }) : null;
    }

    public OpResult Restore(long opId, IReadOnlyCollection<long>? onlyItemIds = null, CancellationToken ct = default, string? alternateFolder = null, bool acceptChanged = false)
    {
        lock (_opLock) { using (EnterOperation()) { Interlocked.Increment(ref _running); try { return RestoreCore(opId, onlyItemIds, ct, alternateFolder, acceptChanged); } finally { Interlocked.Decrement(ref _running); } } }
    }

    private OpResult RestoreCore(long opId, IReadOnlyCollection<long>? onlyItemIds, CancellationToken ct, string? alternateFolder, bool acceptChanged)
    {
        var items = GetItems(opId).Where(i => i.State == "Moved" && (onlyItemIds == null || onlyItemIds.Contains(i.Id))).ToList();
        if (items.Count == 0) return new OpResult(0, 0, 0, Array.Empty<string>());        // already restored (or nothing selected): no journal entry for a restore that did nothing
        var op = ListOps().FirstOrDefault(o => o.Id == opId); var opRoot = op?.Root;
        var read = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var swept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long restoreOp = InsertOp("Restore", $"Restore of operation {opId}", "Running", opId);
        int ok = 0, fail = 0; var msgs = new List<string>(); var outcomes = new List<FileOutcome>(); var changed = new List<long>();
        foreach (var it in items)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                if (!InReviewArea(it.QuarantinePath, opId, opRoot, op?.ManifestPath, read)) throw new UnauthorizedAccessException("The saved location of this file is outside the review folder, so it was not touched (the journal may have been edited or damaged).");
                if (!File.Exists(it.QuarantinePath)) throw new FileNotFoundException("Quarantined file is missing", it.QuarantinePath);
                string wanted;
                if (alternateFolder == null)
                {
                    // nothing is ever moved out of these places, so a record that says so is wrong (and could be planted to put a program where Windows starts it)
                    if (RestoreBlockReason(it.OriginalPath, mayContact: true) is { } no) throw new UnauthorizedAccessException("Original location is protected; restore manually. " + no);
                    wanted = it.OriginalPath;
                }
                else
                {
                    wanted = System.IO.Path.Combine(alternateFolder, System.IO.Path.GetFileName(it.OriginalPath));
                    if (RestoreBlockReason(wanted, mayContact: true) is { } why) throw new UnauthorizedAccessException("The chosen folder is not allowed: " + why);
                }
                var realWanted = ResolveLinks(System.IO.Path.GetFullPath(wanted));
                if (!string.Equals(realWanted, System.IO.Path.GetFullPath(wanted), StringComparison.OrdinalIgnoreCase) && ProtectedPaths.RemovalBlockReason(realWanted, new[] { _root }) is { } linkWhy)
                    throw new UnauthorizedAccessException("A folder link on the restore path leads into a protected place: " + linkWhy);
                // The journal hash tells whether the file was edited in the review folder (in Explorer, by another program, by someone else with access to it).
                // It is then not put at the old place unasked: the caller asks, and repeats with acceptChanged.
                var held = IdentityOf(it.QuarantinePath);
                var current = Hasher.Sha256Simple(it.QuarantinePath, ct);
                bool edited = it.Sha256 != null && !string.Equals(current, it.Sha256, StringComparison.OrdinalIgnoreCase);
                if (edited && !acceptChanged)
                {
                    const string headline = "Left in the review folder: it was changed there";
                    changed.Add(it.Id); fail++;
                    SetItem(it.Id, "RestoreFailed", headline, null, keepState: "Moved");
                    msgs.Add($"{it.OriginalPath}: {headline}");
                    outcomes.Add(new FileOutcome(it.OriginalPath, null, OutcomeKind.Failed, headline, "Look at the file in the review folder, then restore it again if the changed version is the one you want."));
                    continue;
                }
                var target = UniqueRestorePath(wanted);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                if (System.IO.Path.GetDirectoryName(target) is { } folder && ProtectedPaths.IsOtherComputer(folder) && swept.Add(folder)) SettleRestoreTemps(folder);
                bool same = string.Equals(System.IO.Path.GetPathRoot(it.QuarantinePath), System.IO.Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase) && SameRealVolume(it.QuarantinePath, target);
                var mtime = File.GetLastWriteTimeUtc(it.QuarantinePath); var ctime = File.GetCreationTimeUtc(it.QuarantinePath); var attrs = File.GetAttributes(it.QuarantinePath);
                string? leftover = null;
                if (!same && (attrs & FileAttributes.Encrypted) != 0)
                    throw new UnauthorizedAccessException("It is encrypted, and a copy on another drive would not be. Restore it to the drive the review folder is on.");
                if (same) File.Move(it.QuarantinePath, target, overwrite: false);       // atomic rename: content cannot change
                else
                {
                    // copy under a reserved temporary name, verify, rename: a crash leaves the review copy intact and no half-written file at the original place
                    // short fixed-length name in the target's own folder (never longer than the target name itself, so it fits wherever the target fits); startup sweeps leftovers of a crash
                    var tmp = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(target)!, "~" + Guid.NewGuid().ToString("N")[..8] + PartialSuffix);
                    CopyToTemp(it.QuarantinePath, tmp, ct, "restore-chunk");
                    try
                    {
                        Fault("restore-copied", tmp);
                        File.SetLastWriteTimeUtc(tmp, mtime); File.SetCreationTimeUtc(tmp, ctime);
                        if (!string.Equals(Hasher.Sha256Simple(tmp, ct), current, StringComparison.Ordinal))
                            throw new IOException("Hash verification failed after the restore copy; the copy in the review folder was kept");
                        File.Move(tmp, target, overwrite: false);
                    }
                    catch { RemoveOwn(tmp); throw; }
                    try { File.SetAttributes(target, attrs & KeptAttributes); } catch { /* best effort */ }
                    // the restored copy is complete and verified, so the item IS restored. The review copy is only removed when it is still exactly what was copied (nobody is writing to it);
                    // otherwise it stays in the review folder, harmless, and the user is told.
                    try { DeleteIfUnchanged(it.QuarantinePath, new FileInfo(it.QuarantinePath).Length, mtime, current, attrs, held); }
                    catch (Exception dex) when (dex is IOException or UnauthorizedAccessException or MoveRefusedException)
                    {
                        _log.Warn("Restored, but did not remove the review copy: " + dex.Message);
                        leftover = "The file was put back, but the copy in the review folder was left there because it is in use or was changed while it was being restored.";
                    }
                }
                SetItem(it.Id, "Restored", edited ? "the file was changed in the review folder after it was moved; the changed version was restored" : leftover, target);
                ok++; outcomes.Add(new FileOutcome(it.OriginalPath, target, OutcomeKind.Moved, edited ? "Restored (it had been changed in the review folder)" : "Restored",
                    edited ? "The file was edited in the review folder after DupScout moved it. The edited version was put back, not the version that was moved." + (leftover == null ? "" : " " + leftover) : leftover));
            }
            catch (Exception ex)
            {
                var (kind, headline, guidance) = RemovalGuidance.Describe(ex);
                if (ex is FileNotFoundException) { headline = "The file is no longer in the review folder"; guidance = "It may have been removed from the review folder in Explorer. There is nothing left to restore."; }
                else if (ex is DirectoryNotFoundException) { headline = "The original folder or drive is not available"; guidance = "Reconnect the drive, or choose another folder to put the file back into. It is still safe in the review folder."; }
                SetItem(it.Id, "RestoreFailed", ex.Message, null, keepState: "Moved"); fail++;
                msgs.Add($"{it.OriginalPath}: {headline}"); outcomes.Add(new FileOutcome(it.OriginalPath, null, kind == OutcomeKind.Cancelled ? kind : OutcomeKind.Failed, headline, guidance));
            }
        }
        SetOpState(restoreOp, fail == 0 ? "Completed" : ok == 0 ? "Failed" : "Partial");
        var manifestPath = GetOpManifest(opId);
        if (manifestPath != null && IsOurRecord(manifestPath, opRoot)) WriteManifest(opId, null, manifestPath);
        return new OpResult(restoreOp, ok, fail, msgs, outcomes) { Changed = changed };
    }

    /// <summary>
    /// Read-only preview of where each item would go and what is in the way (name taken, folder gone, drive missing...).
    /// Items are laid out in order, so two files with the same name get distinct targets.
    /// </summary>
    public List<RestoreTarget> PreviewRestore(IEnumerable<QuarantineItem> items, string? alternateFolder = null)
    {
        var l = new List<RestoreTarget>(); var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ops = ListOps().ToDictionary(o => o.Id);
        var read = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items)
        {
            var op = ops.GetValueOrDefault(it.OpId);
            if (!InReviewArea(it.QuarantinePath, it.OpId, op?.Root, op?.ManifestPath, read))
            { l.Add(new(it, it.OriginalPath, RestoreIssue.SourceMissing, "Its saved location is outside the review folder, so it will not be touched.")); continue; }
            if (!File.Exists(it.QuarantinePath)) { l.Add(new(it, it.OriginalPath, RestoreIssue.SourceMissing, "No longer in the review folder (it was removed there), so it cannot be restored.")); continue; }
            string wanted = alternateFolder == null ? it.OriginalPath : System.IO.Path.Combine(alternateFolder, System.IO.Path.GetFileName(it.OriginalPath));
            var dir = System.IO.Path.GetDirectoryName(wanted) ?? "";
            if (RestoreBlockReason(wanted, mayContact: false) != null)
            { l.Add(new(it, wanted, RestoreIssue.Protected, "The original place is a protected Windows location. Choose another folder.")); continue; }
            if (ProtectedPaths.IsNetworkPath(wanted))       // a preview asks the other computer nothing; Restore itself never overwrites
            { l.Add(new(it, wanted, RestoreIssue.None, "A network location. It is contacted only when you press Restore.")); continue; }
            var root = System.IO.Path.GetPathRoot(wanted);
            if (!string.IsNullOrEmpty(root) && !Directory.Exists(root)) { l.Add(new(it, wanted, RestoreIssue.DriveMissing, $"The drive {root.TrimEnd((char)92)} is not connected. Reconnect it, or choose another folder.")); continue; }
            var target = wanted; bool renamed = false;
            for (int i = 1; File.Exists(target) || claimed.Contains(target); i++)
            {
                renamed = true;
                target = System.IO.Path.Combine(dir, $"{System.IO.Path.GetFileNameWithoutExtension(wanted)} (restored {i}){System.IO.Path.GetExtension(wanted)}");
            }
            claimed.Add(target);
            if (renamed) l.Add(new(it, target, RestoreIssue.NameTaken, "A file with this name is already there. Yours is restored next to it as \"" + System.IO.Path.GetFileName(target) + "\"; nothing is overwritten."));
            else if (!Directory.Exists(dir)) l.Add(new(it, target, RestoreIssue.FolderWillBeCreated, "The original folder no longer exists. It will be created again."));
            else l.Add(new(it, target, RestoreIssue.None, ""));
        }
        return l;
    }

    private static string UniqueRestorePath(string original)
    {
        if (!File.Exists(original)) return original;
        var dir = System.IO.Path.GetDirectoryName(original)!; var name = System.IO.Path.GetFileNameWithoutExtension(original); var ext = System.IO.Path.GetExtension(original);
        for (int i = 1; ; i++) { var p = System.IO.Path.Combine(dir, $"{name} (restored {i}){ext}"); if (!File.Exists(p)) return p; }
    }

    // ---------------- recovery ----------------
    /// <summary>Call at startup: reconciles operations interrupted by a crash (state Running) from what is actually on disk.</summary>
    public int RecoverInterrupted()
    {
        // Another DupScout window (or a move/restore of this process) that is working right now owns every "Running" operation: nothing is crashed, so nothing may be "recovered".
        if (!Monitor.TryEnter(_opLock)) return 0;
        try
        {
            using var mutex = new Mutex(false, OperationLockName);
            bool owned;
            try { owned = mutex.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }        // abandoned = the process that held it died: that IS a crash
            if (!owned) return 0;
            try { return RecoverCore(); }
            finally { try { mutex.ReleaseMutex(); } catch { } }
        }
        finally { Monitor.Exit(_opLock); }
    }

    private static readonly System.Text.RegularExpressions.Regex RestoreTempName = new(@"^~[0-9a-f]{8}" + System.Text.RegularExpressions.Regex.Escape(PartialSuffix) + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Settles unfinished temporary copies a crash left behind: in the review folder, and (restore copies have no journal row) in the folders items were restored into or came from.
    /// Only names that end exactly with our suffix (restore temps: the exact generated pattern) and that are older than <paramref name="minAge"/> are looked at, and a copy is only
    /// removed when the file provably still exists elsewhere (see <see cref="SettleItemPartial"/> and <see cref="SettleRestoreTemp"/>); a copy that may be the last one is completed or kept.
    /// Returns how many were settled (removed or completed).
    /// </summary>
    public int SweepStalePartials(TimeSpan? minAge = null)
    {
        var limit = DateTime.UtcNow - (minAge ?? TimeSpan.FromMinutes(10)); int n = 0;
        var items = ListOps().Where(o => o.Kind == "Move").Take(50).SelectMany(o => GetItems(o.Id)).ToList();
        void Sweep(string dir, bool inReview)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                var walk = new EnumerationOptions { RecurseSubdirectories = inReview, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };   // never through folder links
                foreach (var f in Directory.EnumerateFiles(dir, "*" + PartialSuffix, walk).ToList())
                {
                    if (!inReview && !RestoreTempName.IsMatch(System.IO.Path.GetFileName(f))) continue;
                    if (File.GetLastWriteTimeUtc(f) > limit) continue;
                    if (inReview)
                    {
                        var it = items.FirstOrDefault(i => string.Equals(ProtectedPaths.Full(i.QuarantinePath + PartialSuffix), ProtectedPaths.Full(f), StringComparison.OrdinalIgnoreCase));
                        if (it == null) { _log.Warn("Kept an unfinished copy that no journal entry explains (after a power cut it can be the only copy left): " + f); continue; }
                        if (SettleItemPartial(it)) n++;
                    }
                    else if (SettleRestoreTemp(f, items)) n++;
                }
            }
            catch (Exception ex) { _log.Warn("Could not sweep " + dir + ": " + ex.Message); }
        }
        Sweep(_root, true);
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items.Where(i => i.State is "Moved" or "Restored" or "RestoreFailed"))
        {
            try { if (System.IO.Path.GetDirectoryName(it.OriginalPath) is { Length: > 0 } d1) dirs.Add(d1); if (it.RestoredPath != null && System.IO.Path.GetDirectoryName(it.RestoredPath) is { Length: > 0 } d2) dirs.Add(d2); } catch { }
            if (dirs.Count >= 1000) break;
        }
        // stored network places are left alone at startup: merely looking would contact another computer
        foreach (var d in dirs.Where(d => !IsInside(d + "\\", _root) && !ProtectedPaths.IsOtherComputer(d))) Sweep(d, false);
        return n;
    }

    // startup does not contact other computers, so their leftovers wait for an explicit restore into the same folder
    private void SettleRestoreTemps(string folder)
    {
        try
        {
            var limit = DateTime.UtcNow - TimeSpan.FromMinutes(10);
            var temps = Directory.EnumerateFiles(folder, "~*" + PartialSuffix).Where(f => RestoreTempName.IsMatch(System.IO.Path.GetFileName(f)) && File.GetLastWriteTimeUtc(f) <= limit).ToList();
            if (temps.Count == 0) return;
            var items = ListOps().Where(o => o.Kind == "Move").Take(50).SelectMany(o => GetItems(o.Id)).ToList();
            foreach (var t in temps) SettleRestoreTemp(t, items);
        }
        catch (Exception ex) { _log.Warn("Could not tidy " + folder + ": " + ex.Message); }
    }

    /// <summary>
    /// The unfinished copy (<c>QuarantinePath + PartialSuffix</c>) of a move. After a power cut it can be the only copy: each drive commits its own file-system journal, so the drive of the
    /// original may have kept the removal of the original while the review drive lost the rename that gave the verified copy its real name. The original is only ever removed after the copy's
    /// SHA-256 equalled the journal's, so: a copy with that exact content and no original and no final copy is completed (renamed); a copy without it was never the basis of a removal and is removed;
    /// without a journal hash it is removed only while the original is still there. Returns true when the temporary name is gone.
    /// </summary>
    private bool SettleItemPartial(QuarantineItem it)
    {
        var partial = it.QuarantinePath + PartialSuffix;
        try
        {
            if (!File.Exists(partial)) return false;
            // an original on another computer is not asked about; a complete verified copy is then simply kept under its real name
            bool original = !ProtectedPaths.IsOtherComputer(it.OriginalPath) && File.Exists(it.OriginalPath), final = File.Exists(it.QuarantinePath);
            bool complete = it.Sha256 != null && new FileInfo(partial).Length == it.Size && string.Equals(Hasher.Sha256Simple(partial), it.Sha256, StringComparison.OrdinalIgnoreCase);
            if (complete && !original && !final)
            {
                File.Move(partial, it.QuarantinePath, overwrite: false);
                SetItem(it.Id, "Moved", "recovered after interruption: the verified copy was completed in the review folder", null);
                _log.Warn("Completed a verified copy whose rename was lost in an interruption: " + it.QuarantinePath);
                return true;
            }
            if (it.Sha256 == null && !original) { _log.Warn("Kept an unfinished copy because its original is gone and the journal has no hash to check it against: " + partial); return false; }
            RemoveOwn(partial);
            return !File.Exists(partial);
        }
        catch (Exception ex) { _log.Warn("Could not settle " + partial + ": " + ex.Message); return false; }
    }

    /// <summary>
    /// A restore temp (<c>~xxxxxxxx.dupscout-partial</c>) in a folder items came from or went back to. A restore removes the review copy only after the temp was verified and renamed, so after a
    /// power cut the temp can be the only copy. Items of this folder whose file exists nowhere (no review copy, no restored file) and that have the temp's size are candidates: a temp with a
    /// candidate's journal hash is put back under the original name (never over an existing file); a temp that could still be a candidate's only copy is kept; otherwise it is removed.
    /// </summary>
    private bool SettleRestoreTemp(string temp, IReadOnlyList<QuarantineItem> items)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(temp));
            long len = new FileInfo(temp).Length;
            bool InDir(string? p) { try { return p != null && string.Equals(System.IO.Path.GetDirectoryName(ProtectedPaths.Full(p)), dir, StringComparison.OrdinalIgnoreCase); } catch { return false; } }
            var orphans = items.Where(i => (InDir(i.OriginalPath) || InDir(i.RestoredPath)) && i.Size == len
                                           && !Holds(i.QuarantinePath) && !(i.RestoredPath != null && Holds(i.RestoredPath))).ToList();   // a place not asked about counts as gone: the temp is then kept or put back, never removed
            if (orphans.Count == 0) { RemoveOwn(temp); return !File.Exists(temp); }
            var sha = Hasher.Sha256Simple(temp);
            var match = orphans.FirstOrDefault(i => string.Equals(i.Sha256, sha, StringComparison.OrdinalIgnoreCase));
            if (match == null) { _log.Warn("Kept an unfinished restore copy: it may be the only copy of a file restored before an interruption: " + temp); return false; }
            var target = UniqueRestorePath(System.IO.Path.Combine(dir!, System.IO.Path.GetFileName(match.OriginalPath)));
            File.Move(temp, target, overwrite: false);
            SetItem(match.Id, "Restored", "recovered after interruption: the verified restore copy was completed", target);
            _log.Warn("Completed a restore whose rename was lost in an interruption: " + target);
            return true;
        }
        catch (Exception ex) { _log.Warn("Could not settle " + temp + ": " + ex.Message); return false; }
    }

    private int RecoverCore()
    {
        int fixedItems = 0;
        SweepStalePartials();
        foreach (var op in ListOps().Where(o => o.State == "Running"))
        {
            foreach (var it in GetItems(op.Id).Where(i => i.State is "Pending" or "Copied" or "Verified"))
            {
                if (ProtectedPaths.IsOtherComputer(it.QuarantinePath) && !IsInside(it.QuarantinePath, _root)) continue;
                SettleItemPartial(it);        // an unfinished copy from the crash: removed while the original is in place, completed when it is the verified last copy, otherwise kept
                bool asked = !ProtectedPaths.IsOtherComputer(it.OriginalPath);
                bool src = asked && File.Exists(it.OriginalPath), dst = File.Exists(it.QuarantinePath);
                if (!asked && !dst) SetItem(it.Id, "Failed", "interrupted; the original is on another computer and was not checked", null);
                else if (!src && dst) SetItem(it.Id, "Moved", "recovered after interruption", null);                   // move had completed
                else if (src && !dst) SetItem(it.Id, "Failed", "interrupted before the move; original untouched", null);
                else if (src && dst) SetItem(it.Id, "Failed", "interrupted after the copy was verified; the original was not removed and a verified copy exists in the review folder (safe to ignore)", null);
                else SetItem(it.Id, "Failed", "neither original nor quarantined copy found", null);
                fixedItems++;
            }
            SetOpState(op.Id, "Partial");
        }
        return fixedItems;
    }

    /// <summary>If the database was lost/corrupted, rebuilds the undo history from the JSON manifests in the review folder.</summary>
    public int ReimportManifests()
    {
        var dir = System.IO.Path.Combine(_root, "_manifests");
        if (!Directory.Exists(dir) || new DirectoryInfo(dir).LinkTarget != null) return 0;
        var known = new HashSet<string>(ListOps().Select(o => o.ManifestPath ?? ""), StringComparer.OrdinalIgnoreCase);
        int n = 0;
        foreach (var f in Directory.EnumerateFiles(dir, "op-*.json"))
        {
            if (known.Contains(f)) continue;
            try
            {
                var man = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(f));
                if (man == null) continue;
                long id = InsertOp("Move", man.Label, man.State ?? "Completed", null, man.CreatedUtc);
                SetManifest(id, f);
                foreach (var i in man.Items)
                {
                    if (!InReviewArea(i.QuarantinePath, id, null)) { _log.Warn($"Manifest {f}: an entry points outside the review folder and was not imported"); continue; }
                    if (!System.IO.Path.IsPathFullyQualified(i.OriginalPath)) { _log.Warn($"Manifest {f}: an entry without a full original path was not imported"); continue; }
                    var restored = i.RestoredPath is { } r && System.IO.Path.IsPathFullyQualified(r) && !ProtectedPaths.IsNetworkPath(r) ? r : null;   // only shown and previewed, never needed to restore
                    // startup recovery looks for the original of an unfinished move; for an imported record naming another computer that is not done
                    var state = i.State is "Pending" or "Copied" or "Verified" && ProtectedPaths.IsNetworkPath(i.OriginalPath) ? (File.Exists(i.QuarantinePath) ? "Moved" : "Failed") : i.State;
                    long iid = InsertItem(id, i.OriginalPath, i.QuarantinePath, i.Size, null);
                    SetItem(iid, state, i.Error, restored, i.Sha256);
                }
                n++;
            }
            catch (Exception ex) { _log.Warn($"Bad manifest {f}: {ex.Message}"); }
        }
        return n;
    }

    // ---------------- queries ----------------
    public List<QuarantineOp> ListOps()
    {
        using var c = _store.OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = @"SELECT o.id,o.created_utc,o.kind,o.label,o.state,o.root,o.manifest_path,
              (SELECT COUNT(*) FROM quarantine_items i WHERE i.op_id=o.id),
              (SELECT COUNT(*) FROM quarantine_items i WHERE i.op_id=o.id AND i.state='Moved')
              FROM quarantine_ops o ORDER BY o.id DESC";
        using var r = cmd.ExecuteReader(); var l = new List<QuarantineOp>();
        while (r.Read()) l.Add(new QuarantineOp(r.GetInt64(0), new DateTime(r.GetInt64(1), DateTimeKind.Utc), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
            r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetInt32(7), r.GetInt32(8)));
        return l;
    }

    public List<QuarantineItem> GetItems(long opId)
    {
        using var c = _store.OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,op_id,original_path,quarantine_path,sha256,size,state,error,restored_path FROM quarantine_items WHERE op_id=@o ORDER BY id";
        cmd.Parameters.AddWithValue("@o", opId);
        using var r = cmd.ExecuteReader(); var l = new List<QuarantineItem>();
        while (r.Read()) l.Add(new QuarantineItem(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
            r.IsDBNull(5) ? 0 : Math.Clamp(r.GetInt64(5), 0, long.MaxValue >> 20), r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8)));
        return l;
    }

    // ---------------- journal plumbing (short-lived connections; WAL + busy timeout) ----------------
    private long InsertOp(string kind, string? label, string state, long? related, DateTime? created = null)
    {
        using var c = _store.OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO quarantine_ops(created_utc,kind,label,state,root,related_op) VALUES(@t,@k,@l,@s,@r,@rel); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("@t", (created ?? DateTime.UtcNow).Ticks); cmd.Parameters.AddWithValue("@k", kind);
        cmd.Parameters.AddWithValue("@l", (object?)label ?? DBNull.Value); cmd.Parameters.AddWithValue("@s", state);
        cmd.Parameters.AddWithValue("@r", _root); cmd.Parameters.AddWithValue("@rel", (object?)related ?? DBNull.Value);
        return (long)cmd.ExecuteScalar()!;
    }
    private long InsertItem(long op, string orig, string q, long size, string? group)
    {
        using var c = _store.OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO quarantine_items(op_id,original_path,quarantine_path,size,state,group_kind) VALUES(@o,@p,@q,@s,'Pending',@g); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("@o", op); cmd.Parameters.AddWithValue("@p", orig); cmd.Parameters.AddWithValue("@q", q);
        cmd.Parameters.AddWithValue("@s", size); cmd.Parameters.AddWithValue("@g", (object?)group ?? DBNull.Value);
        return (long)cmd.ExecuteScalar()!;
    }
    private void SetItem(long id, string state, string? error, string? restored, string? sha = null, string? keepState = null)
    {
        using var c = _store.OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE quarantine_items SET state=@s, error=@e, restored_path=COALESCE(@r,restored_path), sha256=COALESCE(@h,sha256) WHERE id=@id";
        cmd.Parameters.AddWithValue("@s", keepState ?? state); cmd.Parameters.AddWithValue("@e", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@r", (object?)restored ?? DBNull.Value); cmd.Parameters.AddWithValue("@h", (object?)sha ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", id); cmd.ExecuteNonQuery();
    }
    private void SetOpState(long id, string state) => Exec("UPDATE quarantine_ops SET state=@v WHERE id=@id", ("@v", state), ("@id", id));
    private void SetManifest(long id, string path) => Exec("UPDATE quarantine_ops SET manifest_path=@v WHERE id=@id", ("@v", path), ("@id", id));
    private string? GetOpManifest(long id)
    {
        using var c = _store.OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT manifest_path FROM quarantine_ops WHERE id=@i"; cmd.Parameters.AddWithValue("@i", id);
        return cmd.ExecuteScalar() as string;
    }
    private void Exec(string sql, params (string, object)[] ps)
    {
        using var c = _store.OpenRead(); using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }

    private sealed record ManifestItem(string OriginalPath, string QuarantinePath, string? Sha256, long Size, string State, string? Error, string? RestoredPath);
    private sealed record Manifest(string? Label, string? State, DateTime CreatedUtc, List<ManifestItem> Items);

    private void WriteManifest(long opId, string? label, string path)
    {
        var items = GetItems(opId).Select(i => new ManifestItem(i.OriginalPath, i.QuarantinePath, i.Sha256, i.Size, i.State, i.Error, i.RestoredPath)).ToList();
        var op = ListOps().First(o => o.Id == opId);
        var json = JsonSerializer.Serialize(new Manifest(label ?? op.Label, op.State, op.CreatedUtc, items), new JsonSerializerOptions { WriteIndented = true });
        // a new, unguessable name: a link planted in the folder under a known one would be written through
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) f.Write(System.Text.Encoding.UTF8.GetBytes(json));
        try { File.Move(tmp, path, overwrite: true); }            // atomic manifest replace
        catch { RemoveOwn(tmp); throw; }
    }
}
