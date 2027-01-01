using System.Diagnostics;
using System.IO.Hashing;
using DupScout.Core.Analysis.Archives;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace DupScout.Core.Search;

/// <summary>
/// ZIP/7z/RAR listings only record each member's size and CRC32 in the archive's directory; the member data itself is never
/// read by the analyzer, so a damaged or tampered archive can still "list" the same members as the reference.
/// Before an archive is reported as "same contents, different archive" the member data is decompressed in memory (never written
/// to disk, nothing executed) and checked against the listed size and CRC32.
/// TAR/GZ/BZ2/XZ listings are computed from the decompressed data already, so they need no extra check.
/// </summary>
public static class ArchiveVerifier
{
    /// <returns>true = every member matches its listed size+CRC32; false = mismatch or corrupt data; null = could not be checked (unsupported, encrypted, over the size/time cap).</returns>
    public static bool? VerifyMembers(string path, CancellationToken ct)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            var head = new byte[6];
            int n = fs.ReadAtLeast(head, 6, throwOnEndOfStream: false);
            fs.Position = 0;
            bool zip = n >= 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] is 3 or 5 && head[3] is 4 or 6;
            bool sevenZ = n >= 6 && head[0] == 0x37 && head[1] == 0x7A && head[2] == 0xBC && head[3] == 0xAF && head[4] == 0x27 && head[5] == 0x1C;
            bool rar = n >= 6 && head[0] == 0x52 && head[1] == 0x61 && head[2] == 0x72 && head[3] == 0x21 && head[4] == 0x1A && head[5] == 0x07;
            if (!zip && !sevenZ && !rar) return true;

            var listing = ArchiveReaders.Read(fs, System.IO.Path.GetFileName(path), ct);
            if (listing == null) return null;
            var expected = new Dictionary<(long, uint), int>(); long total = 0;
            foreach (var e in listing.Value.Entries)
            {
                if (e.IsDir || e.Size == 0) continue;
                expected[(e.Size, e.Crc)] = expected.GetValueOrDefault((e.Size, e.Crc)) + 1;
                total += e.Size;
            }
            if (total > ArchLimits.MaxStreamBytes) return null;
            fs.Position = 0;

            var clock = Stopwatch.StartNew(); var buf = new byte[81920];
            using var archive = ArchiveFactory.OpenArchive(fs, new ReaderOptions { LeaveStreamOpen = true });

            // returns false when this member does not match its listing, null when out of time
            bool? Check(Stream es)
            {
                ct.ThrowIfCancellationRequested();
                if (clock.Elapsed > ArchLimits.Deadline) return null;
                var crc = new Crc32(); long size = 0; int r;
                while ((r = es.Read(buf, 0, buf.Length)) > 0) { crc.Append(buf.AsSpan(0, r)); size += r; }
                if (size == 0) return true;
                var key = (size, crc.GetCurrentHashAsUInt32());
                if (!expected.TryGetValue(key, out int c) || c == 0) return false;
                expected[key] = c - 1;
                return true;
            }

            if (sevenZ || archive.IsSolid)       // solid archives must be decoded sequentially
            {
                using var reader = archive.ExtractAllEntries();
                while (reader.MoveToNextEntry())
                {
                    if (reader.Entry.IsDirectory) continue;
                    using var es = reader.OpenEntryStream();
                    var ok = Check(es); if (ok != true) return ok;
                }
            }
            else
            {
                foreach (var entry in archive.Entries)
                {
                    if (entry.IsDirectory) continue;
                    using var es = entry.OpenEntryStream();
                    var ok = Check(es); if (ok != true) return ok;
                }
            }
            return expected.Values.All(v => v == 0);
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }       // corrupt data / CRC error thrown by the decompressor
    }
}
