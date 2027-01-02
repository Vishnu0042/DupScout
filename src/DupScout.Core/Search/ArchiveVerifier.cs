using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Hashing;
using System.Security.Cryptography;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Archives;
using DupScout.Core.Models;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace DupScout.Core.Search;

/// <summary>
/// ZIP/7z/RAR listings only record each member's size and CRC32 in the archive's directory; the member data itself is never
/// read by the analyzer, so a damaged or tampered archive can still "list" the same members as the reference. And a CRC32 is
/// not proof: four chosen bytes give different data the same size and CRC32.
/// Before two archives are reported as "same contents" their member data is therefore decompressed in memory (never written
/// to disk, nothing executed), checked against the listing, and compared by SHA-256.
/// </summary>
public static class ArchiveVerifier
{
    /// <summary>Unpacked bytes of one ZIP/7z/RAR that are read to confirm it. Larger ones stay "possible matches".</summary>
    private const long MaxVerifyBytes = 4L << 30;

    /// <returns>true = every member matches its listed size+CRC32; false = mismatch or corrupt data; null = could not be checked (unsupported, encrypted, over the size/time cap).</returns>
    public static bool? VerifyMembers(string path, CancellationToken ct) => Inspect(path, false, ct).Ok;

    /// <summary>
    /// <c>Ok</c> as <see cref="VerifyMembers"/>; when true, <c>Digest</c> identifies the data of all non-empty members (SHA-256, whatever
    /// their names and order), for any supported archive format.
    /// </summary>
    public static (bool? Ok, string? Digest) DataDigest(string path, CancellationToken ct) => Inspect(path, true, ct);

    private static (bool? Ok, string? Digest) Inspect(string path, bool digest, CancellationToken ct)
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
            // TAR and single compressed streams: the listing is computed from the data itself, so only the digest needs another read
            if (!zip && !sevenZ && !rar && !digest) return (true, null);

            var listing = ArchiveReaders.Read(fs, System.IO.Path.GetFileName(path), ct, hash: digest);
            if (listing == null) return (null, null);
            var data = new List<(long Size, byte[] Sha)>();
            if (!zip && !sevenZ && !rar)
            {
                foreach (var e in listing.Value.Entries)
                    if (!e.IsDir && e.Size > 0) { if (e.Sha == null) return (null, null); data.Add((e.Size, e.Sha)); }
                return (true, Combine(data));
            }

            var expected = new Dictionary<(long, uint), int>(); long total = 0;
            foreach (var e in listing.Value.Entries)
            {
                if (e.IsDir || e.Size == 0) continue;
                if (e.Size < 0 || e.Size > MaxVerifyBytes - total) return (null, null);     // declared sizes are not trusted to add up
                expected[(e.Size, e.Crc)] = expected.GetValueOrDefault((e.Size, e.Crc)) + 1;
                total += e.Size;
            }
            fs.Position = 0;

            var clock = Stopwatch.StartNew(); var buf = new byte[81920];
            using var sha = digest ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            using var archive = ArchiveFactory.OpenArchive(fs, new ReaderOptions { LeaveStreamOpen = true });

            // returns false when this member does not match its listing, null when out of time
            bool? Check(Stream es, long declared)
            {
                var crc = new Crc32();
                var ok = ReadMember(es, declared, buf, count => { crc.Append(buf.AsSpan(0, count)); sha?.AppendData(buf, 0, count); },
                    ArchLimits.Deadline - clock.Elapsed, ct, out long size);
                var hashed = sha?.GetHashAndReset();
                if (ok != true || size == 0) return ok;
                var key = (size, crc.GetCurrentHashAsUInt32());
                if (!expected.TryGetValue(key, out int c) || c == 0) return false;
                expected[key] = c - 1;
                if (hashed != null) data.Add((size, hashed));
                return true;
            }

            if (sevenZ || archive.IsSolid)       // solid archives must be decoded sequentially
            {
                using var reader = archive.ExtractAllEntries();
                while (reader.MoveToNextEntry())
                {
                    if (reader.Entry.IsDirectory) continue;
                    using var es = reader.OpenEntryStream();
                    var ok = Check(es, reader.Entry.Size); if (ok != true) return (ok, null);
                }
            }
            else
            {
                foreach (var entry in archive.Entries)
                {
                    if (entry.IsDirectory) continue;
                    using var es = entry.OpenEntryStream();
                    var ok = Check(es, entry.Size); if (ok != true) return (ok, null);
                }
            }
            if (!expected.Values.All(v => v == 0)) return (false, null);
            return (true, digest ? Combine(data) : null);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (false, null); }       // corrupt data / CRC error thrown by the decompressor
    }

    /// <summary>
    /// Reads one member to its end, but never past the size it declares (a few kilobytes can expand to hundreds of gigabytes), checking
    /// for cancellation and time as it goes. True = read completely; false = longer than declared; null = out of time.
    /// </summary>
    public static bool? ReadMember(Stream member, long declared, byte[] buffer, Action<int> chunk, TimeSpan timeLeft, CancellationToken ct, out long size)
    {
        var clock = Stopwatch.StartNew(); size = 0; int r;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (clock.Elapsed > timeLeft) return null;
            if ((r = member.Read(buffer, 0, buffer.Length)) <= 0) return true;
            size += r;
            if (size > declared) return false;
            chunk(r);
        }
    }

    private static string Combine(List<(long Size, byte[] Sha)> members)
    {
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var length = new byte[8];
        foreach (var (size, sha) in members.OrderBy(m => Convert.ToHexString(m.Sha), StringComparer.Ordinal).ThenBy(m => m.Size))
        {
            BinaryPrimitives.WriteInt64LittleEndian(length, size);
            all.AppendData(length); all.AppendData(sha);
        }
        return Convert.ToHexString(all.GetHashAndReset());
    }

    /// <summary>
    /// <see cref="ArchiveAnalyzer"/> compares listings only. This reads the data behind every "same contents" pair it found: archives whose
    /// data really is the same stay "same contents"; the others (different data, or not checkable) become possible matches to review.
    /// </summary>
    public static IReadOnlyList<SimilarPair> ConfirmSameContents(IReadOnlyList<SimilarPair> pairs, IReadOnlyDictionary<long, FileRecord> files,
        Action<FileRecord> beforeEach, CancellationToken ct)
    {
        if (!pairs.Any(p => p.Relation == ArchiveAnalyzer.RelSame)) return pairs;
        // archives with the same listing, joined into sets (one of them may be the odd one out, so each is read and regrouped by its data)
        var parent = new Dictionary<long, long>();
        long Root(long x) { while (parent.TryGetValue(x, out var p) && p != x) x = parent[x] = parent.GetValueOrDefault(p, p); return x; }
        var ids = new SortedSet<long>();
        foreach (var p in pairs.Where(p => p.Relation == ArchiveAnalyzer.RelSame))
        {
            ids.Add(p.A); ids.Add(p.B);
            long a = Root(p.A), b = Root(p.B);
            if (a != b) parent[b] = a;
        }
        var result = pairs.Where(p => p.Relation != ArchiveAnalyzer.RelSame).ToList();
        foreach (var set in ids.GroupBy(Root))
        {
            var byData = set.Select(id =>
            {
                ct.ThrowIfCancellationRequested();
                beforeEach(files[id]);
                var (ok, digest) = DataDigest(files[id].Path, ct);
                return (Id: id, Digest: ok == true ? digest : null);
            }).ToList().GroupBy(m => m.Digest ?? "unchecked " + m.Id).Select(g => (Checked: g.First().Digest != null, Ids: g.Select(m => m.Id).ToList())).ToList();

            foreach (var group in byData)
                foreach (var other in group.Ids.Skip(1)) result.Add(new SimilarPair(group.Ids[0], other, 1.0, ArchiveAnalyzer.RelSame, "archive-data-sha256"));
            // ids are ascending, so the first of each group is the smaller one of the pair
            var first = byData.Select(g => g.Ids[0]).OrderBy(id => id).ToList();
            foreach (var other in first.Skip(1)) result.Add(new SimilarPair(first[0], other, 1.0, "Similar", "archive-listing-unverified"));
        }
        return result;
    }
}
