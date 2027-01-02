using System.ComponentModel;
using System.Runtime.InteropServices;
using DupScout.Core.Scanning;

namespace DupScout.Core.Quarantine;

/// <summary>What a file looked like. A path that merely exists proves nothing; recovery and undo compare stamps.</summary>
public sealed record FileStamp(long Size, DateTime ModifiedUtc, string Quick, ulong Volume, ulong FileIndex);

public enum PathProbe { Match, Foreign, Absent, Unknown }

/// <summary>Called before each step, so that a crash at any point leaves a written trace of what was attempted.</summary>
public sealed record TransferJournal(Action<string> Target, Action<string> Temp, Action<string> Sha);

public enum TransferKind { Moved, SourceKept }
public sealed record TransferResult(TransferKind Kind, string Target, string? Note);

/// <summary>Every candidate name in the destination is already taken (nothing was changed).</summary>
public sealed class NameTakenException(string path) : IOException("A file with that name is already there: " + path)
{
    public string TargetPath { get; } = path;
}

/// <summary>
/// One-file move used by File Triage. It lives in this class on purpose: removing a user's file happens only through
/// <c>DeleteIfUnchanged</c> / <c>RemoveOwn</c> of QuarantineService.cs, which guard tests pin.
/// Never overwrites: every rename is MoveFileExW without REPLACE_EXISTING and without COPY_ALLOWED.
/// </summary>
public sealed partial class QuarantineService
{
    private const string TriageTempPrefix = "~tri-";
    private const int ErrNotSameDevice = 17, ErrExists = 80, ErrAlreadyExists = 183, ErrSharing = 32, ErrLock = 33, ErrDenied = 5;
    private const int MaxNameLength = 255;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string from, string to, uint flags);
    private delegate uint CopyProgress(long total, long done, long streamSize, long streamDone, uint stream, uint reason, IntPtr src, IntPtr dst, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CopyFileExW(string from, string to, CopyProgress progress, IntPtr data, ref int cancel, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong freeToCaller, out ulong total, out ulong free);

    /// <summary>The \\?\ form, so that long paths work whatever the machine's long-path policy says.</summary>
    private static string Long(string full) => full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;

    private static IOException Win32(int code, string path) => new(new Win32Exception(code).Message + " (" + path + ")", unchecked((int)0x80070000) | code);

    public static FileStamp Stamp(string path)
    {
        var fi = new FileInfo(path);
        var (quick, id) = Hasher.QuickHash(path, fi.Length);
        return new FileStamp(fi.Length, fi.LastWriteTimeUtc, quick, id.VolumeSerial, id.FileIndex);
    }

    public static PathProbe Examine(string path, FileStamp stamp)
    {
        try
        {
            FileAttributes a;
            try { a = File.GetAttributes(path); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // "not there" only means something when the drive itself answers
                return Directory.Exists(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(path))) ? PathProbe.Absent : PathProbe.Unknown;
            }
            if ((a & FileAttributes.Directory) != 0) return PathProbe.Foreign;
            var fi = new FileInfo(path);
            if (fi.Length != stamp.Size || (fi.LastWriteTimeUtc - stamp.ModifiedUtc).Duration() > TimeSpan.FromSeconds(2)) return PathProbe.Foreign;
            return Hasher.QuickHash(path, fi.Length).Quick == stamp.Quick ? PathProbe.Match : PathProbe.Foreign;
        }
        catch { return PathProbe.Unknown; }
    }

    /// <summary>name.ext, then name (1).ext, name (2).ext ... (only the first when <paramref name="rename"/> is false). Long names are shortened to fit.</summary>
    public static IEnumerable<string> Candidates(string folder, string fileName, bool rename, string label = "")
    {
        yield return System.IO.Path.Combine(folder, fileName);
        if (!rename) yield break;
        var ext = System.IO.Path.GetExtension(fileName);
        var stem = fileName[..^ext.Length];
        for (int i = 1; i < 10_000; i++)
        {
            var suffix = $" ({label}{i})";
            int room = Math.Max(1, MaxNameLength - ext.Length - suffix.Length);
            yield return System.IO.Path.Combine(folder, (stem.Length > room ? stem[..room] : stem) + suffix + ext);
        }
    }

    /// <summary>
    /// Moves one file to the first free candidate (all candidates are in one folder). Throws when nothing was moved; the source is then where it was.
    /// <paramref name="expect"/> is compared once the operation lock is held: waiting for it can take minutes.
    /// </summary>
    public TransferResult Transfer(string source, IEnumerable<string> targets, TransferJournal journal, CancellationToken ct, FileStamp? expect = null)
    {
        lock (_opLock)
        using (EnterOperation())
        {
            Interlocked.Increment(ref _running);
            try { return TransferCore(source, targets, journal, ct, expect); }
            finally { Interlocked.Decrement(ref _running); }
        }
    }

    private TransferResult TransferCore(string source, IEnumerable<string> targets, TransferJournal journal, CancellationToken ct, FileStamp? expect)
    {
        var name = source[(source.LastIndexOf('\\') + 1)..];
        if (name.EndsWith('.') || name.EndsWith(' ')) throw new MoveRefusedException(RefusalKind.Protected, "names that end in a dot or a space cannot be moved safely; rename the file first");
        source = System.IO.Path.GetFullPath(source);
        if (Refusal(source) is { } block) throw new MoveRefusedException(block.Kind, block.Reason);
        var info = new FileInfo(source);
        if (!info.Exists) throw new FileNotFoundException("The file is no longer there", source);
        if ((info.Attributes & FileAttributes.System) != 0) throw new MoveRefusedException(RefusalKind.Protected, "it is a system file");
        if (info.LinkTarget != null || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
            throw new MoveRefusedException(RefusalKind.Protected, "it is a link or an online-only file");
        if (expect != null && Examine(source, expect) != PathProbe.Match)
            throw new MoveRefusedException(RefusalKind.ChangedSinceScan, "it changed while it was waiting to be moved");

        using var names = targets.GetEnumerator();
        if (!names.MoveNext()) throw new ArgumentException("No destination", nameof(targets));
        var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(names.Current))!;
        if (Refusal(System.IO.Path.Combine(folder, name)) is { } destBlock) throw new MoveRefusedException(destBlock.Kind, "the destination cannot be used: " + destBlock.Reason);
        Directory.CreateDirectory(folder);
        if (string.Equals(ProtectedPaths.RealPath(folder) ?? folder, ProtectedPaths.RealPath(info.DirectoryName!) ?? info.DirectoryName, StringComparison.OrdinalIgnoreCase))
            throw new MoveRefusedException(RefusalKind.Protected, "it is already in that folder");

        ct.ThrowIfCancellationRequested();
        var (target, error) = Publish(source, names, journal, busyRetries: 15);
        if (error == 0) return new TransferResult(TransferKind.Moved, target, null);
        if (error != ErrNotSameDevice) throw Failure(error, source, target);
        return CopyAcross(source, folder, names, journal, ct);
    }

    /// <summary>Renames <paramref name="from"/> to the current candidate, walking on while the name is taken. Returns 0, or the Win32 error that stopped it.</summary>
    private static (string Target, int Error) Publish(string from, IEnumerator<string> names, TransferJournal journal, int busyRetries)
    {
        while (true)
        {
            var target = System.IO.Path.GetFullPath(names.Current);
            int error = 0, busy = 0;
            // a name that is already taken is never written into the journal: recovery and undo would take the stranger there for our file
            if (!Directory.Exists(target) && !File.Exists(target))
            {
                journal.Target(target);
                while (true)
                {
                    if (MoveFileExW(Long(from), Long(target), 0)) return (target, 0);
                    error = Marshal.GetLastWin32Error();
                    if (error is not (ErrSharing or ErrLock) || ++busy > busyRetries) break;
                    Thread.Sleep(100);      // a preview or a virus scanner may still be letting go of the file
                }
                if (!(error is ErrExists or ErrAlreadyExists || (error == ErrDenied && File.Exists(target)))) return (target, error);
            }
            if (!names.MoveNext()) throw new NameTakenException(target);
        }
    }

    private static Exception Failure(int error, string source, string target) => error switch
    {
        ErrDenied => new UnauthorizedAccessException($"Access denied ({source} -> {target})"),
        _ => Win32(error, source),
    };

    private TransferResult CopyAcross(string source, string folder, IEnumerator<string> names, TransferJournal journal, CancellationToken ct)
    {
        // deny writers for as long as the move lasts: what is copied, verified and removed is one and the same content
        using var guard = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var info = new FileInfo(source);
        var identity = Hasher.GetIdentity(guard.SafeFileHandle);
        long size = info.Length; var mtime = info.LastWriteTimeUtc; var ctime = info.CreationTimeUtc; var attrs = info.Attributes;
        if (GetDiskFreeSpaceExW(folder, out var free, out _, out _) && free < (ulong)size) throw Win32(0x70 /* disk full */, folder);

        var temp = System.IO.Path.Combine(folder, TriageTempPrefix + Guid.NewGuid().ToString("N")[..16] + PartialSuffix);
        journal.Temp(temp);
        string target; string sha;
        try
        {
            int cancel = 0; Exception? inner = null;
            CopyProgress progress = (_, _, _, _, _, _, _, _, _) =>
            {
                try { Fault("copy-chunk", temp); } catch (Exception ex) { inner = ex; return 1; }     // never let an exception cross the native frame
                return ct.IsCancellationRequested ? 1u : 0u;
            };
            if (!CopyFileExW(Long(source), Long(temp), progress, IntPtr.Zero, ref cancel, 1 /* fail if exists */))
            {
                int error = Marshal.GetLastWin32Error();
                GC.KeepAlive(progress);
                if (inner != null) throw inner;
                ct.ThrowIfCancellationRequested();
                throw Failure(error, source, temp);
            }
            Fault("copied", temp);
            File.SetAttributes(temp, FileAttributes.Normal);
            using (var flush = new FileStream(temp, FileMode.Open, FileAccess.Write, FileShare.Read)) flush.Flush(true);
            File.SetLastWriteTimeUtc(temp, mtime); File.SetCreationTimeUtc(temp, ctime);
            sha = Hasher.Sha256Simple(source, ct);
            if (new FileInfo(temp).Length != size || Hasher.Sha256Simple(temp, ct) != sha) throw new IOException("Hash verification failed after copy; original left untouched");
            journal.Sha(sha);
            var (published, renameError) = Publish(temp, names, journal, busyRetries: 30);
            if (renameError != 0) throw Failure(renameError, temp, published);
            target = published;
        }
        catch (Exception ex)
        {
            // as below: our copy is only removed while the original is proven to be there; without it, this may be all that is left
            if (File.Exists(source)) { RemoveOwn(temp); throw; }
            throw File.Exists(temp) ? new IOException($"The original disappeared during the move. What had been copied was kept: {temp}", ex) : ex;
        }
        try { File.SetAttributes(target, attrs & KeptAttributes); } catch { /* attributes are best effort */ }
        FileIdentity written = default;
        try { written = IdentityOf(target); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        try
        {
            Fault("before-source-delete", source);
            DeleteIfUnchanged(source, size, mtime, sha, attrs, identity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MoveRefusedException)
        {
            // our copy is only ever taken back while the original is proven to be in place; it may be the only one left
            if (!File.Exists(source))
                return Directory.Exists(System.IO.Path.GetPathRoot(source))
                    ? new TransferResult(TransferKind.Moved, target, null)
                    : new TransferResult(TransferKind.SourceKept, target, "The file was copied, but the original could not be reached afterwards. The copy was kept: " + ex.Message);
            // the original is still here: take back our own copy (only if it is still exactly what we wrote)
            try { DeleteIfUnchanged(target, size, mtime, sha, attrs & KeptAttributes, written); }
            catch (Exception second)
            {
                _log.Warn($"Both copies kept: {source} and {target}: {second.Message}");
                return new TransferResult(TransferKind.SourceKept, target, "The file was copied, but the original could not be removed. Both copies were kept: " + ex.Message);
            }
            throw;
        }
        return new TransferResult(TransferKind.Moved, target, null);
    }

    private static bool IsTriageTemp(string path)
    {
        var n = System.IO.Path.GetFileName(path);
        return n.StartsWith(TriageTempPrefix, StringComparison.Ordinal) && n.EndsWith(PartialSuffix, StringComparison.Ordinal);
    }

    /// <summary>Recovery: removes an unfinished triage copy. Only call while the original is proven to be in place.</summary>
    public void DiscardTriageTemp(string temp) { if (IsTriageTemp(temp)) RemoveOwn(temp); }

    /// <summary>Recovery: the original is gone and the temporary copy is complete (SHA-256 equals the journal's): give it its name.</summary>
    public bool CompleteTriageTemp(string temp, string target, string sha)
    {
        if (!IsTriageTemp(temp) || !File.Exists(temp) || Hasher.Sha256Simple(temp) != sha) return false;
        return MoveFileExW(Long(System.IO.Path.GetFullPath(temp)), Long(System.IO.Path.GetFullPath(target)), 0);
    }
}
