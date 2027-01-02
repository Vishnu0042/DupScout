using System.Buffers;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace DupScout.Core.Scanning;

public sealed class FileChangedException(string path) : IOException("File changed while being read: " + path);

public readonly record struct FileIdentity(ulong VolumeSerial, ulong FileIndex);

/// <summary>Streaming hashes with bounded buffers. Files are only ever opened read-only (shared read/write/delete).</summary>
public static class Hasher
{
    public const int SampleBytes = 64 * 1024;
    public const int StreamBuffer = 1024 * 1024;

    public static SafeFileHandle OpenRead(string path, bool sequential = false) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            sequential ? FileOptions.SequentialScan : FileOptions.None);

    /// <summary>
    /// XxHash3 (64 bit) over the size and: the first 64 KB for files of up to 192 KB (a file of up to 64 KB is therefore read completely, a file between 64 and 192 KB only by its first 64 KB: the older wording "whole file when small" was wrong),
    /// otherwise the head, middle and tail 64 KB. It is a pre-filter and an identity hint, never proof of equality: exact duplicates are confirmed with a full SHA-256. Changing what it covers would change every stored "size:quick"
    /// signature (People decisions, pair-verdict cache, feature stamps), so the coverage is pinned by SecurityReviewTests. Also returns the file identity.
    /// </summary>
    public static (string Quick, FileIdentity Id) QuickHash(string path, long expectedSize) => QuickHash(path, expectedSize, out _);

    /// <summary>As above; also returns the NTFS change time of the open file (0 when the file system has none), read through the same read-only handle.</summary>
    public static (string Quick, FileIdentity Id) QuickHash(string path, long expectedSize, out long changeTime)
    {
        using var h = OpenRead(path);
        changeTime = ChangeTime(h);
        long size = RandomAccess.GetLength(h);
        if (size != expectedSize) throw new FileChangedException(path);
        var xx = new XxHash3();
        xx.Append(BitConverter.GetBytes(size));
        var buf = ArrayPool<byte>.Shared.Rent(SampleBytes);
        try
        {
            void Sample(long offset)
            {
                int want = (int)Math.Min(SampleBytes, size - offset), got = 0;
                while (got < want) { int n = RandomAccess.Read(h, buf.AsSpan(got, want - got), offset + got); if (n <= 0) break; got += n; }
                xx.Append(buf.AsSpan(0, got));
            }
            if (size <= 3L * SampleBytes) Sample(0);
            else { Sample(0); Sample(size / 2 - SampleBytes / 2); Sample(size - SampleBytes); }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
        return (Convert.ToHexString(xx.GetCurrentHash()), GetIdentity(h));
    }

    /// <summary>Full SHA-256, streamed. Throws FileChangedException when size or write time moved during the read.</summary>
    public static (string Sha, FileIdentity Id) Sha256(string path, long expectedSize, DateTime expectedMtimeUtc,
        CancellationToken ct, Action<long>? onBytes = null, Action? waitIfPaused = null)
    {
        using var h = OpenRead(path, sequential: true);
        if (RandomAccess.GetLength(h) != expectedSize) throw new FileChangedException(path);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = ArrayPool<byte>.Shared.Rent(StreamBuffer);
        try
        {
            long off = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                waitIfPaused?.Invoke();
                int n = RandomAccess.Read(h, buf.AsSpan(0, StreamBuffer), off);
                if (n <= 0) break;
                sha.AppendData(buf, 0, n);
                off += n;
                onBytes?.Invoke(n);
            }
            if (off != expectedSize || File.GetLastWriteTimeUtc(path) != expectedMtimeUtc) throw new FileChangedException(path);
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
        return (Convert.ToHexString(sha.GetHashAndReset()), GetIdentity(h));
    }

    public static string Sha256Simple(string path, CancellationToken ct = default)
    {
        using var h = OpenRead(path, true);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = ArrayPool<byte>.Shared.Rent(StreamBuffer);
        try
        {
            long off = 0; int n;
            while ((n = RandomAccess.Read(h, buf.AsSpan(0, StreamBuffer), off)) > 0) { ct.ThrowIfCancellationRequested(); sha.AppendData(buf, 0, n); off += n; }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    // ---- file identity (volume serial + file index) for hard-link detection ----
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes; public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle h, out ByHandleFileInformation info);

    [StructLayout(LayoutKind.Sequential)] private struct FileBasicInfo { public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime; public uint FileAttributes; }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int infoClass, out FileBasicInfo info, int size);

    /// <summary>NTFS "change time" of an open file (FileBasicInfo, a metadata query on the read-only handle); 0 when unavailable (FAT/exFAT report 0 or the call fails).</summary>
    public static long ChangeTime(SafeFileHandle h) =>
        GetFileInformationByHandleEx(h, 0 /* FileBasicInfo */, out var b, Marshal.SizeOf<FileBasicInfo>()) ? b.ChangeTime : 0;

    /// <summary>Change time by path, 0 when unavailable. Asks for the file's attributes only, so nothing is read (and an online-only file is not downloaded).</summary>
    public static long ChangeTime(string path)
    {
        path = path.Replace('/', '\\');       // the long-path form takes no forward slashes
        var full = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        using var h = CreateFileW(full, 0x80 /* FILE_READ_ATTRIBUTES */, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, 3 /* open existing */, 0, IntPtr.Zero);
        return h.IsInvalid ? 0 : ChangeTime(h);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);

    public static FileIdentity GetIdentity(SafeFileHandle h) =>
        GetFileInformationByHandle(h, out var i)
            ? new FileIdentity(i.VolumeSerialNumber, ((ulong)i.FileIndexHigh << 32) | i.FileIndexLow)
            : default;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, [Out] char[] buffer, uint length, uint flags);

    /// <summary>
    /// The real location of a file: folder links (junctions, symbolic links) and drive-letter mappings (subst) resolved, like Windows itself does. Two different paths with the same
    /// answer are the SAME directory entry, not two copies (a hard link, by contrast, has its own entry and its own answer). Null when it cannot be determined. Read-only open.
    /// </summary>
    public static string? FinalPath(string path)
    {
        try
        {
            using var h = OpenRead(path);
            var buf = new char[1024];
            uint n = GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, 0);
            if (n > buf.Length) { buf = new char[n + 1]; n = GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, 0); }
            if (n == 0 || n > buf.Length) return null;
            var s = new string(buf, 0, (int)n);
            return s.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + s[8..] : s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s[4..] : s;
        }
        catch { return null; }
    }
}
