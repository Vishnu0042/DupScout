using System.Text;

namespace DupScout.Tests.Compare;

/// <summary>Writes a minimal little-endian EXIF APP1 segment into an existing JPEG (tests only).</summary>
public static class ExifBuilder
{
    public static byte[] Segment(string? make, string? model, string? date, bool gps, int orientation = 1)
    {
        var ms = new MemoryStream();
        void W16(int v) { ms.WriteByte((byte)v); ms.WriteByte((byte)(v >> 8)); }
        void W32(int v) { W16(v & 0xFFFF); W16((v >> 16) & 0xFFFF); }

        // layout: [tiff hdr 8][IFD0][data...][ExifIFD][GPS IFD]
        var entries = new List<(int Tag, int Type, int Count, byte[]? Data, int Value)>();
        byte[] Asc(string s) => Encoding.ASCII.GetBytes(s + "\0");
        if (make != null) entries.Add((0x010F, 2, make.Length + 1, Asc(make), 0));
        if (model != null) entries.Add((0x0110, 2, model.Length + 1, Asc(model), 0));
        entries.Add((0x0112, 3, 1, null, orientation));
        if (date != null) entries.Add((0x8769, 4, 1, null, -1));       // pointer fixed up below
        if (gps) entries.Add((0x8825, 4, 1, null, -2));
        entries.Sort((a, b) => a.Tag.CompareTo(b.Tag));

        int ifd0Size = 2 + entries.Count * 12 + 4;
        int dataOff = 8 + ifd0Size;
        var dataBlocks = new List<byte[]>(); var offsets = new Dictionary<int, int>();
        foreach (var e in entries) if (e.Data != null && e.Data.Length > 4) { offsets[e.Tag] = dataOff; dataBlocks.Add(e.Data); dataOff += e.Data.Length + (e.Data.Length & 1); }
        int exifIfdOff = dataOff;
        int exifSize = date != null ? 2 + 12 + 4 + 20 : 0;
        dataOff += exifSize;
        int gpsIfdOff = dataOff;

        ms.WriteByte((byte)'I'); ms.WriteByte((byte)'I'); W16(42); W32(8);
        W16(entries.Count);
        foreach (var e in entries)
        {
            W16(e.Tag); W16(e.Type); W32(e.Count);
            if (e.Tag == 0x8769) W32(exifIfdOff);
            else if (e.Tag == 0x8825) W32(gpsIfdOff);
            else if (e.Data != null && e.Data.Length > 4) W32(offsets[e.Tag]);
            else if (e.Data != null) { var d = new byte[4]; Array.Copy(e.Data, d, e.Data.Length); ms.Write(d); }
            else W32(e.Value);
        }
        W32(0);
        foreach (var d in dataBlocks) { ms.Write(d); if ((d.Length & 1) == 1) ms.WriteByte(0); }
        if (date != null)
        {
            W16(1); W16(0x9003); W16(2); W32(20); W32(exifIfdOff + 18);
            W32(0);
            ms.Write(Encoding.ASCII.GetBytes(date.PadRight(19).Substring(0, 19) + "\0"));
        }
        if (gps)
        {
            // GPS IFD with GPSLatitudeRef + GPSLatitude (3 rationals) + GPSLongitudeRef + GPSLongitude
            int n = 4; int hdr = 2 + n * 12 + 4; int baseOff = gpsIfdOff + hdr;
            void W16b(int v) { ms.WriteByte((byte)v); ms.WriteByte((byte)(v >> 8)); }
            void W32b(int v) { W16b(v & 0xFFFF); W16b((v >> 16) & 0xFFFF); }
            W16b(n);
            W16b(1); W16b(2); W32b(2); ms.Write(new byte[] { (byte)'N', 0, 0, 0 });
            W16b(2); W16b(5); W32b(3); W32b(baseOff);
            W16b(3); W16b(2); W32b(2); ms.Write(new byte[] { (byte)'E', 0, 0, 0 });
            W16b(4); W16b(5); W32b(3); W32b(baseOff + 24);
            W32b(0);
            for (int i = 0; i < 6; i++) { W32b(10 + i); W32b(1); }
        }
        var tiff = ms.ToArray();
        var payload = new byte[6 + tiff.Length];
        Encoding.ASCII.GetBytes("Exif\0\0").CopyTo(payload, 0); tiff.CopyTo(payload, 6);
        var seg = new byte[4 + payload.Length];
        seg[0] = 0xFF; seg[1] = 0xE1; int len = payload.Length + 2; seg[2] = (byte)(len >> 8); seg[3] = (byte)len;
        payload.CopyTo(seg, 4);
        return seg;
    }

    /// <summary>Copy of a JPEG with the EXIF segment inserted right after SOI.</summary>
    public static byte[] WithExif(byte[] jpeg, byte[] segment)
    {
        var o = new byte[jpeg.Length + segment.Length];
        o[0] = jpeg[0]; o[1] = jpeg[1];
        segment.CopyTo(o, 2);
        Array.Copy(jpeg, 2, o, 2 + segment.Length, jpeg.Length - 2);
        return o;
    }
}
