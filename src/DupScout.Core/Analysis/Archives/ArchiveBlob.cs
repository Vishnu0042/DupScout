using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text;
using DupScout.Core.Analysis.Documents;

namespace DupScout.Core.Analysis.Archives;

/// <summary>
/// Archive feature blob v1 (little endian): [0]=version [1]=flags(1=has MinHash) [2..6)=file entries [6..14)=total uncompressed bytes
/// [14..30)=content hash (order- and name-independent multiset of size+CRC32) [30..46)=name+content hash [46..558)=128 x uint32 MinHash.
/// </summary>
public sealed record ArchiveFeatures(int Files, long TotalSize, UInt128 ContentHash, UInt128 NameContentHash, uint[]? Signature);

public static class ArchiveBlob
{
    public const byte Version = 1;
    private const int HeaderLen = 46;

    public static byte[] Write(ArchiveFeatures f)
    {
        var b = new byte[HeaderLen + (f.Signature != null ? SimilarityKit.SigLen * 4 : 0)];
        b[0] = Version; b[1] = (byte)(f.Signature != null ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(2), f.Files);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(6), f.TotalSize);
        BinaryPrimitives.WriteUInt128LittleEndian(b.AsSpan(14), f.ContentHash);
        BinaryPrimitives.WriteUInt128LittleEndian(b.AsSpan(30), f.NameContentHash);
        if (f.Signature != null) SimilarityKit.ToBytes(f.Signature).CopyTo(b, HeaderLen);
        return b;
    }

    public static ArchiveFeatures? TryRead(byte[]? b)
    {
        if (b == null || b.Length < HeaderLen || b[0] != Version) return null;
        bool sig = (b[1] & 1) != 0;
        if (sig && b.Length < HeaderLen + SimilarityKit.SigLen * 4) return null;
        return new ArchiveFeatures(BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(2)), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(6)),
            BinaryPrimitives.ReadUInt128LittleEndian(b.AsSpan(14)), BinaryPrimitives.ReadUInt128LittleEndian(b.AsSpan(30)),
            sig ? SimilarityKit.FromBytes(b.AsSpan(HeaderLen)) : null);
    }
}

/// <summary>One listed archive member. Names are plain strings: never used as paths.</summary>
internal readonly record struct ArchEntry(string Name, long Size, uint Crc, bool IsDir, byte[]? Sha = null);   // Sha: only when asked for, TAR and single streams

internal static class ArchiveFeatureBuilder
{
    /// <summary>Null when there is nothing to compare (no non-empty file entries).</summary>
    public static ArchiveFeatures? Build(List<ArchEntry> entries)
    {
        var files = entries.Where(e => !e.IsDir).ToList();
        if (!files.Any(f => f.Size > 0)) return null;
        var keys = files.Select(f => (f.Size, f.Crc)).ToArray();
        Array.Sort(keys);
        var content = new XxHash128();
        Span<byte> rec = stackalloc byte[12];
        var items = new List<ulong>(keys.Length);
        long total = 0; int dup = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(rec, keys[i].Size); BinaryPrimitives.WriteUInt32LittleEndian(rec[8..], keys[i].Crc);
            content.Append(rec);
            total += keys[i].Size;
            dup = i > 0 && keys[i] == keys[i - 1] ? dup + 1 : 0;       // multiset: k-th duplicate is a distinct item
            if (keys[i].Size > 0) items.Add(XxHash64.HashToUInt64(rec, (long)dup * 0x9E3779B1L));
        }
        var nameHashes = new ulong[files.Count];
        for (int i = 0; i < files.Count; i++)
        {
            var h = new XxHash64();
            h.Append(Encoding.UTF8.GetBytes(NormalizeName(files[i].Name)));
            BinaryPrimitives.WriteInt64LittleEndian(rec, files[i].Size); BinaryPrimitives.WriteUInt32LittleEndian(rec[8..], files[i].Crc);
            h.Append(rec);
            nameHashes[i] = h.GetCurrentHashAsUInt64();
        }
        Array.Sort(nameHashes);
        var full = new XxHash128(); full.Append(MemoryMarshal.AsBytes(nameHashes.AsSpan()));
        return new ArchiveFeatures(files.Count, total, content.GetCurrentHashAsUInt128(), full.GetCurrentHashAsUInt128(), SimilarityKit.MinHash(items.ToArray()));
    }

    private static string NormalizeName(string n)
    {
        n = n.Replace('\\', '/');
        int skip = 0;      // one cut at the end: cutting the name once per "./" copied a long name hundreds of thousands of times
        while (n.AsSpan(skip).StartsWith("./")) skip += 2;
        return n[skip..].TrimStart('/').ToLowerInvariant();
    }
}
