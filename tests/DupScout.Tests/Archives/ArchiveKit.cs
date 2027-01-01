using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using DupScout.Tests.Documents;
using SCMode = SharpCompress.Compressors.CompressionMode;

namespace DupScout.Tests.Archives;

public static class ArcGen
{
    /// <summary>Deterministic file set: n files of 400..3000 pseudo-random (incompressible) bytes, names under src/.</summary>
    public static List<(string Name, byte[] Data)> Files(int seed, int n, string prefix = "src/")
    {
        var r = new Random(seed); var l = new List<(string, byte[])>();
        for (int i = 0; i < n; i++) { var b = new byte[r.Next(400, 3000)]; r.NextBytes(b); l.Add(($"{prefix}f{i:D3}.bin", b)); }
        return l;
    }

    public static void Zip(string path, IEnumerable<(string Name, byte[] Data)> files, CompressionLevel lvl = CompressionLevel.Optimal)
    {
        using var fs = File.Create(path); using var z = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (n, d) in files) { using var s = z.CreateEntry(n, lvl).Open(); s.Write(d); }
    }

    public static void Tar(string path, IEnumerable<(string Name, byte[] Data)> files, TarEntryFormat fmt = TarEntryFormat.Pax)
    {
        using var fs = File.Create(path); WriteTar(fs, files, fmt);
    }

    private static void WriteTar(Stream s, IEnumerable<(string Name, byte[] Data)> files, TarEntryFormat fmt)
    {
        using var w = new TarWriter(s, fmt, leaveOpen: true);
        foreach (var (n, d) in files)
        {
            TarEntry e = fmt switch
            {
                TarEntryFormat.Gnu => new GnuTarEntry(TarEntryType.RegularFile, n),
                TarEntryFormat.Ustar => new UstarTarEntry(TarEntryType.RegularFile, n),
                _ => new PaxTarEntry(TarEntryType.RegularFile, n),
            };
            e.DataStream = new MemoryStream(d);
            w.WriteEntry(e);
        }
    }

    public static void TarGz(string path, IEnumerable<(string Name, byte[] Data)> files)
    {
        using var fs = File.Create(path); using var gz = new GZipStream(fs, CompressionLevel.Optimal); WriteTar(gz, files, TarEntryFormat.Pax);
    }

    public static void TarBz2(string path, IEnumerable<(string Name, byte[] Data)> files)
    {
        using var fs = File.Create(path);
        using var bz = SharpCompress.Compressors.BZip2.BZip2Stream.Create(fs, SCMode.Compress, false, true);
        WriteTar(bz, files, TarEntryFormat.Pax);
    }

    public static void SingleGz(string path, byte[] data)
    {
        using var fs = File.Create(path); using var gz = new GZipStream(fs, CompressionLevel.Optimal); gz.Write(data);
    }

    /// <summary>Zip consisting of only a central directory (no entry data): enough for header-only listing. Zip64 end records are always written.</summary>
    public static void CentralDirectoryOnlyZip(string path, int entries)
    {
        using var fs = File.Create(path); using var bw = new BinaryWriter(fs);
        bw.Write(0x04034b50);                                         // looks like a zip (no local entries are ever read)
        var cdStart = 4L;
        for (int i = 0; i < entries; i++)
        {
            var name = Encoding.ASCII.GetBytes($"dir{i % 100}/file{i}.dat");
            bw.Write(0x02014b50); bw.Write((ushort)20); bw.Write((ushort)20); bw.Write((ushort)0); bw.Write((ushort)0); bw.Write(0);
            bw.Write((uint)(i * 2654435761u)); bw.Write(100 + i % 1000); bw.Write(100 + i % 1000);
            bw.Write((ushort)name.Length); bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)0); bw.Write(0); bw.Write(0);
            bw.Write(name);
        }
        long cdEnd = fs.Position, z64 = cdEnd;
        bw.Write(0x06064b50); bw.Write(44L); bw.Write((ushort)45); bw.Write((ushort)45); bw.Write(0); bw.Write(0);
        bw.Write((long)entries); bw.Write((long)entries); bw.Write(cdEnd - cdStart); bw.Write(cdStart);
        bw.Write(0x07064b50); bw.Write(0); bw.Write(z64); bw.Write(1);
        bw.Write(0x06054b50); bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)0xFFFF); bw.Write((ushort)0xFFFF); bw.Write(0xFFFFFFFFu); bw.Write(0xFFFFFFFFu); bw.Write((ushort)0);
    }

    /// <summary>Hand-built single-file stored RAR5 archive (signature, main header, file header + data, end header).</summary>
    public static byte[] StoredRar5(string name, byte[] data)
    {
        static byte[] V(ulong v) { var l = new List<byte>(); while (v >= 0x80) { l.Add((byte)(v | 0x80)); v >>= 7; } l.Add((byte)v); return l.ToArray(); }
        static byte[] Block(byte[] body)      // body = type.. fields (without size/CRC)
        {
            var size = V((ulong)body.Length);
            var crcInput = size.Concat(body).ToArray();
            var crc = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(crc, System.IO.Hashing.Crc32.HashToUInt32(crcInput));
            return crc.Concat(crcInput).ToArray();
        }
        var o = new List<byte>(new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 });
        o.AddRange(Block(V(1).Concat(V(0)).Concat(V(0)).ToArray()));                                   // main: type 1, hflags 0, archive flags 0
        var crcd = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(crcd, System.IO.Hashing.Crc32.HashToUInt32(data));
        var nb = Encoding.UTF8.GetBytes(name);
        var file = V(2).Concat(V(2)).Concat(V((ulong)data.Length))                                     // type 2, hflags 0x02 (data area), data size
            .Concat(V(0x04)).Concat(V((ulong)data.Length)).Concat(V(0)).Concat(crcd)                    // file flags: crc32 present, unpacked size, attrs, crc
            .Concat(V(0)).Concat(V(0)).Concat(V((ulong)nb.Length)).Concat(nb).ToArray();                // compression info (stored), host os, name
        o.AddRange(Block(file)); o.AddRange(data);
        o.AddRange(Block(V(5).Concat(V(0)).Concat(V(0)).ToArray()));                                   // end of archive
        return o.ToArray();
    }
}
