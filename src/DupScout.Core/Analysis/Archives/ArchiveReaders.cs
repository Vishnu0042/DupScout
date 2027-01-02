using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Hashing;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DupScout.Core.Analysis.Documents;
using SharpCompress.Archives;
using SharpCompress.Readers;
using SCMode = SharpCompress.Compressors.CompressionMode;

namespace DupScout.Core.Analysis.Archives;

internal static class ArchLimits
{
    public const int MaxEntries = 200_000;
    public const int MaxHeaderBytes = 64 << 20;        // zip central directory / 7z next header
    public const long MaxStreamBytes = 1L << 30;       // decompressed (or tar) bytes streamed through for CRC32 / tar header walking
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(90);
}

/// <summary>
/// Lists archive members (name, size, CRC32) without ever writing to disk. ZIP: own central-directory parser (no data read).
/// 7Z/RAR: SharpCompress header listing (no data read). TAR family and single-stream GZ/BZ2/XZ: the decompressed stream is
/// read once with a hard byte cap so CRC32 can be computed (tar headers carry none); beyond the cap => unsupported.
/// </summary>
internal static class ArchiveReaders
{
    /// <param name="hash">Also compute the SHA-256 of each member of a TAR or single compressed stream (their data is read anyway).</param>
    public static (string Format, List<ArchEntry> Entries)? Read(Stream fs, string fileName, CancellationToken ct, bool hash = false)
    {
        var clock = Stopwatch.StartNew();
        var head = new byte[512];
        int n = fs.ReadAtLeast(head, 512, throwOnEndOfStream: false);
        fs.Position = 0;
        if (n < 4) return null;
        if (Starts(head, 0x50, 0x4B, 0x03, 0x04) || Starts(head, 0x50, 0x4B, 0x05, 0x06)) return Wrap("zip", ReadZip(fs, ct));
        if (Starts(head, 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C)) return Wrap("7z", ReadSharpCompress(fs, sevenZip: true, ct));
        if (Starts(head, 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07)) return Wrap("rar", ReadSharpCompress(fs, sevenZip: false, ct));
        if (Starts(head, 0x1F, 0x8B))
        {
            // BCL GZipStream silently accepts truncated input: remember the trailer (CRC32, ISIZE) to verify single-member files
            (uint, uint)? trailer = null;
            if (fs.Length >= 18) { var tr = new byte[8]; fs.Position = fs.Length - 8; fs.ReadExactly(tr); fs.Position = 0; trailer = (BinaryPrimitives.ReadUInt32LittleEndian(tr), BinaryPrimitives.ReadUInt32LittleEndian(tr.AsSpan(4))); }
            return Compressed(new GZipStream(fs, CompressionMode.Decompress, true), "gz", fileName, clock, ct, hash, trailer);
        }
        if (Starts(head, (byte)'B', (byte)'Z', (byte)'h'))
            return Compressed(SharpCompress.Compressors.BZip2.BZip2Stream.Create(fs, SCMode.Decompress, true, true), "bz2", fileName, clock, ct, hash);
        if (Starts(head, 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00)) return Compressed(new SharpCompress.Compressors.Xz.XZStream(fs), "xz", fileName, clock, ct, hash);
        if (n == 512 && IsTarHeader(head)) return Wrap("tar", WalkTar(new Rd(new LimitedStream(fs, ArchLimits.MaxStreamBytes), null, 0), clock, ct, hash));
        return null;
    }

    private static (string, List<ArchEntry>)? Wrap(string f, List<ArchEntry>? l) => l == null ? null : (f, l);
    private static bool Starts(byte[] b, params byte[] m) { for (int i = 0; i < m.Length; i++) if (b[i] != m[i]) return false; return true; }

    // ---------------- ZIP ----------------
    private static List<ArchEntry>? ReadZip(Stream s, CancellationToken ct)
    {
        long len = s.Length;
        if (len < 22) return null;
        int tailLen = (int)Math.Min(len, 65535 + 22 + 20);
        var tail = new byte[tailLen];
        s.Position = len - tailLen; s.ReadExactly(tail);
        int e = -1;
        for (int i = tailLen - 22; i >= 0; i--)
            if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 5 && tail[i + 3] == 6) { e = i; break; }
        if (e < 0) return null;
        long count = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(e + 10));
        long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(e + 12));
        long cdOff = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(e + 16));
        if (count == 0xFFFF || cdSize == 0xFFFFFFFF || cdOff == 0xFFFFFFFF)
        {
            long eocdPos = len - tailLen + e;
            if (eocdPos < 20) return null;
            var loc = new byte[20]; s.Position = eocdPos - 20; s.ReadExactly(loc);
            if (BinaryPrimitives.ReadUInt32LittleEndian(loc) != 0x07064b50) return null;
            long z64 = BinaryPrimitives.ReadInt64LittleEndian(loc.AsSpan(8));
            if (z64 < 0 || z64 + 56 > len) return null;
            var z = new byte[56]; s.Position = z64; s.ReadExactly(z);
            if (BinaryPrimitives.ReadUInt32LittleEndian(z) != 0x06064b50) return null;
            count = BinaryPrimitives.ReadInt64LittleEndian(z.AsSpan(32));
            cdSize = BinaryPrimitives.ReadInt64LittleEndian(z.AsSpan(40));
            cdOff = BinaryPrimitives.ReadInt64LittleEndian(z.AsSpan(48));
        }
        if (count < 0 || count > ArchLimits.MaxEntries || cdSize < 0 || cdSize > ArchLimits.MaxHeaderBytes || cdOff < 0 || cdOff + cdSize > len) return null;
        var cd = new byte[cdSize]; s.Position = cdOff; s.ReadExactly(cd);
        var res = new List<ArchEntry>((int)count);
        int p = 0;
        for (long i = 0; i < count; i++)
        {
            if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            if (p + 46 > cd.Length || BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p)) != 0x02014b50) return null;
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 8));
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 16));
            long usize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 24));
            int nl = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 28)), xl = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 30)),
                cl = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 32));
            if (p + 46 + nl + xl + cl > cd.Length) return null;
            if ((flags & 1) != 0) return null;                                  // encrypted entry => unsupported
            var name = ((flags & 0x800) != 0 ? Encoding.UTF8 : Encoding.Latin1).GetString(cd, p + 46, nl);
            if (usize == 0xFFFFFFFF)                                            // zip64 extra field: usize first
            {
                int x = p + 46 + nl, xend = x + xl;
                while (x + 4 <= xend)
                {
                    int id = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(x)), sz = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(x + 2));
                    if (id == 1 && sz >= 8 && x + 12 <= xend) { usize = BinaryPrimitives.ReadInt64LittleEndian(cd.AsSpan(x + 4)); break; }
                    x += 4 + sz;
                }
            }
            res.Add(new ArchEntry(name, usize, crc, name.EndsWith('/') || name.EndsWith('\\')));
            p += 46 + nl + xl + cl;
        }
        return res;
    }

    // ---------------- 7Z / RAR (headers only) ----------------
    private static List<ArchEntry>? ReadSharpCompress(Stream fs, bool sevenZip, CancellationToken ct)
    {
        if (sevenZip)
        {
            var h = new byte[32]; fs.ReadExactly(h); fs.Position = 0;
            long nextSize = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(20));
            if (nextSize < 0 || nextSize > ArchLimits.MaxHeaderBytes) return null;
        }
        var opts = new ReaderOptions { LeaveStreamOpen = true };
        using var a = sevenZip ? SharpCompress.Archives.SevenZip.SevenZipArchive.OpenArchive(fs, opts) : SharpCompress.Archives.Rar.RarArchive.OpenArchive(fs, opts);
        if (a.IsEncrypted) return null;
        var res = new List<ArchEntry>();
        foreach (var en in a.Entries)
        {
            if ((res.Count & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            if (res.Count >= ArchLimits.MaxEntries || en.IsEncrypted) return null;
            res.Add(new ArchEntry(en.Key ?? "", en.Size, (uint)en.Crc, en.IsDirectory));
        }
        return res;
    }

    // ---------------- TAR family / single stream ----------------
    private static (string, List<ArchEntry>)? Compressed(Stream decomp, string kind, string fileName, Stopwatch clock, CancellationToken ct, bool hash, (uint Crc, uint Size)? gzTrailer = null)
    {
        using var d = decomp;
        using var lim = new LimitedStream(d, ArchLimits.MaxStreamBytes);
        var pfx = new byte[512];
        int n = lim.ReadAtLeast(pfx, 512, throwOnEndOfStream: false);
        var rd = new Rd(lim, pfx, n);
        if (n == 512 && IsTarHeader(pfx))
        {
            var l = WalkTar(rd, clock, ct, hash);
            return l == null ? null : ("tar." + kind, l);
        }
        // single compressed file: one member, name = file name without the compression extension
        var crc = new Crc32(); long size = 0; var buf = new byte[81920]; int r;
        using var sha = hash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        while ((r = rd.Read(buf)) > 0)
        {
            crc.Append(buf.AsSpan(0, r)); size += r; sha?.AppendData(buf, 0, r);
            if ((size & 0xFFFFF) < r) { ct.ThrowIfCancellationRequested(); if (clock.Elapsed > ArchLimits.Deadline) return null; }
        }
        if (size == 0) return null;
        if (gzTrailer is { } g && (g.Crc != crc.GetCurrentHashAsUInt32() || g.Size != (uint)size)) return null;   // truncated / corrupt (multi-member gz is not supported)
        return (kind, new List<ArchEntry> { new(System.IO.Path.GetFileNameWithoutExtension(fileName), size, crc.GetCurrentHashAsUInt32(), false, sha?.GetHashAndReset()) });
    }

    /// <summary>Prefix-then-stream reader (the first 512 bytes were read to sniff tar).</summary>
    private sealed class Rd
    {
        private readonly Stream _s; private readonly byte[]? _p; private readonly int _pl; private int _pp;
        public Rd(Stream s, byte[]? prefix, int prefixLen) { _s = s; _p = prefix; _pl = prefixLen; }
        public int Read(Span<byte> b)
        {
            if (_p != null && _pp < _pl) { int c = Math.Min(b.Length, _pl - _pp); _p.AsSpan(_pp, c).CopyTo(b); _pp += c; return c; }
            return _s.Read(b);
        }
        public int ReadFull(Span<byte> b) { int t = 0; while (t < b.Length) { int r = Read(b[t..]); if (r <= 0) break; t += r; } return t; }
    }

    private static bool IsTarHeader(byte[] h)
    {
        long stored = ParseOctal(h, 148, 8);
        if (stored < 0) return false;
        long sum = 0;
        for (int i = 0; i < 512; i++) sum += i is >= 148 and < 156 ? 32 : h[i];
        return sum == stored;
    }

    private static long ParseOctal(byte[] b, int off, int len)
    {
        if ((b[off] & 0x80) != 0)                                  // GNU base-256
        {
            long v = b[off] & 0x7F;
            for (int i = 1; i < len; i++) { if (v > long.MaxValue >> 9) return -1; v = (v << 8) | b[off + i]; }
            return v;
        }
        long r = 0; int k = off, end = off + len;
        while (k < end && (b[k] == ' ' || b[k] == 0)) k++;
        if (k == end) return 0;
        for (; k < end && b[k] is >= (byte)'0' and <= (byte)'7'; k++) r = (r << 3) | (long)(b[k] - '0');
        while (k < end && (b[k] == ' ' || b[k] == 0)) k++;
        return k == end ? r : -1;
    }

    private static string CString(byte[] b, int off, int len)
    {
        int e = off; while (e < off + len && b[e] != 0) e++;
        return Encoding.UTF8.GetString(b, off, e - off);
    }

    private static List<ArchEntry>? WalkTar(Rd rd, Stopwatch clock, CancellationToken ct, bool hash)
    {
        var res = new List<ArchEntry>(); var h = new byte[512]; var buf = new byte[81920];
        string? longName = null, paxPath = null; long paxSize = -1; int zeros = 0; long nameChars = 0; bool sparse = false;
        using var sha = hash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (clock.Elapsed > ArchLimits.Deadline) return null;
            int got = rd.ReadFull(h);
            if (got == 0) { if (zeros > 0) break; return null; }       // EOF without an end-of-archive block: truncated at an entry boundary
            if (got < 512) return null;                                 // truncated
            if (h.All(x => x == 0)) { if (++zeros >= 2) break; continue; }
            zeros = 0;
            if (!IsTarHeader(h)) return null;                           // corrupt
            long size = ParseOctal(h, 124, 12);
            if (size < 0) return null;
            byte type = h[156];
            string name = CString(h, 0, 100);
            if (CString(h, 257, 5) == "ustar" && h[345] != 0) name = CString(h, 345, 155) + "/" + name;
            if (type is (byte)'L' or (byte)'x' or (byte)'g' or (byte)'K' or (byte)'X')
            {
                if (size > (1 << 20)) return null;
                var meta = new byte[size]; if (rd.ReadFull(meta) < size) return null;
                if (!Skip(rd, Pad(size), buf)) return null;
                if (type == (byte)'L') longName = CString(meta, 0, meta.Length);
                else if (type is (byte)'x' or (byte)'X') ParsePax(meta, ref paxPath, ref paxSize, ref sparse);
                continue;
            }
            // a sparse member or the rest of one from another volume: its content cannot be told from the stored bytes, so the archive is not compared
            if (sparse || type is (byte)'S' or (byte)'M') return null;
            if (paxSize >= 0) size = paxSize;
            if (paxPath != null) name = paxPath; else if (longName != null) name = longName;
            longName = null; paxPath = null; paxSize = -1;
            // every name is kept, and long-name records compress a thousandfold: a small file could otherwise fill the memory
            if (name.Length > 32_768 || (nameChars += name.Length) > 32_000_000) return null;
            // links, devices, folders and volume labels; every other type is an ordinary file, as POSIX requires (nothing may be left out unseen)
            if (type is >= (byte)'1' and <= (byte)'6' or (byte)'D' or (byte)'V')
            {
                bool folder = type is (byte)'5' or (byte)'D';
                if (type != (byte)'V') res.Add(new ArchEntry(name, 0, 0, folder));
                if (type != (byte)'5' && !Skip(rd, size + Pad(size), buf)) return null;
                if (res.Count > ArchLimits.MaxEntries) return null;
                continue;
            }
            var crc = new Crc32(); long left = size;
            while (left > 0)
            {
                int r = rd.Read(buf.AsSpan(0, (int)Math.Min(buf.Length, left)));
                if (r <= 0) return null;                                // truncated
                crc.Append(buf.AsSpan(0, r)); left -= r; sha?.AppendData(buf, 0, r);
            }
            if (!Skip(rd, Pad(size), buf)) return null;
            res.Add(new ArchEntry(name, size, crc.GetCurrentHashAsUInt32(), size == 0 && name.EndsWith('/'), sha?.GetHashAndReset()));
            if (res.Count > ArchLimits.MaxEntries) return null;
        }
        return res;
    }

    private static long Pad(long size) => (512 - size % 512) % 512;
    private static bool Skip(Rd rd, long n, byte[] buf)
    {
        while (n > 0) { int r = rd.Read(buf.AsSpan(0, (int)Math.Min(buf.Length, n))); if (r <= 0) return false; n -= r; }
        return true;
    }

    private static void ParsePax(byte[] m, ref string? path, ref long size, ref bool sparse)
    {
        int p = 0;
        while (p < m.Length)
        {
            int sp = Array.IndexOf(m, (byte)' ', p); if (sp < 0) return;
            if (!int.TryParse(Encoding.ASCII.GetString(m, p, sp - p), out int recLen) || recLen <= 0 || p + recLen > m.Length) return;
            var rec = Encoding.UTF8.GetString(m, sp + 1, p + recLen - sp - 2);      // "key=value" without trailing \n
            int eq = rec.IndexOf('=');
            if (eq > 0)
            {
                var k = rec[..eq]; var v = rec[(eq + 1)..];
                if (k == "path") path = v; else if (k == "size" && long.TryParse(v, out var sz)) size = sz;
                if (k.StartsWith("GNU.sparse.", StringComparison.Ordinal)) sparse = true;
            }
            p += recLen;
        }
    }
}
