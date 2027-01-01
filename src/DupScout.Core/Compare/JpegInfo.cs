using System.Text;

namespace DupScout.Core.Compare;

/// <summary>EXIF facts read without a metadata library (tiny TIFF/IFD walker). Every field is optional.</summary>
public sealed record ExifData(string? DateTaken, string? Make, string? Model, string? Software, int? Orientation, bool HasGps,
    string? Lens, bool HasExposure, string? Original = null, string? SubSec = null)
{
    /// <summary>Original = DateTimeOriginal only (when the shutter was pressed; DateTaken falls back to the file's modification date), SubSec = SubSecTimeOriginal (fraction of the second, digits).</summary>
    public static readonly ExifData Empty = new(null, null, null, null, null, false, null, false);

    /// <summary>0..1: date taken 0.35, camera make/model 0.30, GPS 0.15, exposure settings 0.10, orientation 0.05, lens 0.05.</summary>
    public double Completeness =>
        (DateTaken != null ? 0.35 : 0) + (Make != null && Model != null ? 0.30 : Make != null || Model != null ? 0.15 : 0) + (HasGps ? 0.15 : 0)
        + (HasExposure ? 0.10 : 0) + (Orientation != null ? 0.05 : 0) + (Lens != null ? 0.05 : 0);

    public bool IsEmpty => DateTaken == null && Make == null && Model == null && !HasGps && Orientation == null && Software == null;

    /// <summary>"camera, date, GPS" or "none".</summary>
    public string Present
    {
        get
        {
            var l = new List<string>();
            if (Make != null || Model != null) l.Add("camera");
            if (DateTaken != null) l.Add("date");
            if (HasGps) l.Add("GPS");
            if (HasExposure) l.Add("exposure");
            if (Orientation != null) l.Add("orientation");
            return l.Count == 0 ? "none" : string.Join(", ", l);
        }
    }
}

/// <summary>What the JPEG container says, from a read of the first and last bytes only (no pixel decode).</summary>
public sealed record JpegStructure(bool IsJpeg, bool HasEndMarker, int[]? LumaTable, int[]? ChromaTable, bool Progressive, int Width, int Height,
    ExifData Exif, int? Quality, bool QualityExact)
{
    public static readonly JpegStructure NotJpeg = new(false, true, null, null, false, 0, 0, ExifData.Empty, null, false);
}

/// <summary>JPEG marker walker: quantisation tables (-> quality estimate), EXIF, SOF size, and the EOI check used for truncation detection.</summary>
public static class JpegReader
{
    const int HeadBytes = 512 * 1024, TailBytes = 64 * 1024;

    static readonly int[] Zigzag =
    {
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    };
    // ITU T.81 Annex K luminance table, natural order
    static readonly int[] StdLuma =
    {
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99
    };

    public static JpegStructure Read(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.None);
            long len = fs.Length;
            if (len < 4) return JpegStructure.NotJpeg;
            var head = new byte[Math.Min(len, HeadBytes)];
            int got = 0; while (got < head.Length) { int n = fs.Read(head, got, head.Length - got); if (n <= 0) break; got += n; }
            if (got < 4 || head[0] != 0xFF || head[1] != 0xD8) return JpegStructure.NotJpeg;
            bool eoi;
            if (len <= head.Length) eoi = HasEoi(head, got);
            else
            {
                var tail = new byte[TailBytes]; fs.Position = len - TailBytes;
                int tg = 0; while (tg < tail.Length) { int n = fs.Read(tail, tg, tail.Length - tg); if (n <= 0) break; tg += n; }
                eoi = HasEoi(tail, tg);
            }
            return Parse(head, got, eoi);
        }
        catch { return JpegStructure.NotJpeg; }
    }

    static bool HasEoi(byte[] b, int n)
    {
        for (int i = n - 2; i >= 0 && i > n - 65536; i--) if (b[i] == 0xFF && b[i + 1] == 0xD9) return true;
        return false;
    }

    static JpegStructure Parse(byte[] b, int n, bool eoi)
    {
        int[]? luma = null, chroma = null; bool prog = false; int w = 0, h = 0; ExifData exif = ExifData.Empty;
        int p = 2;
        while (p + 4 <= n)
        {
            if (b[p] != 0xFF) { p++; continue; }
            int m = b[p + 1];
            if (m == 0xFF) { p++; continue; }
            if (m == 0xD8 || m == 0x01 || (m >= 0xD0 && m <= 0xD7)) { p += 2; continue; }
            if (m == 0xD9) break;
            int segLen = (b[p + 2] << 8) | b[p + 3];
            if (segLen < 2) break;
            int s = p + 4, end = Math.Min(n, p + 2 + segLen);
            if (m == 0xDB)   // DQT
            {
                while (s < end)
                {
                    int pq = b[s] >> 4, tq = b[s] & 15; s++;
                    var t = new int[64]; bool ok = true;
                    for (int i = 0; i < 64; i++)
                    {
                        if (pq == 0) { if (s >= end) { ok = false; break; } t[i] = b[s++]; }
                        else { if (s + 1 >= end) { ok = false; break; } t[i] = (b[s] << 8) | b[s + 1]; s += 2; }
                    }
                    if (!ok) break;
                    if (tq == 0) luma ??= t; else if (tq == 1) chroma ??= t;
                }
            }
            else if (m is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                if (end - s >= 5) { h = (b[s + 1] << 8) | b[s + 2]; w = (b[s + 3] << 8) | b[s + 4]; }
                if (m == 0xC2 || m == 0xCA) prog = true;
            }
            else if (m == 0xE1 && end - s > 6 && b[s] == 'E' && b[s + 1] == 'x' && b[s + 2] == 'i' && b[s + 3] == 'f' && exif.IsEmpty)
                exif = ExifReader.Read(b, s + 6, end);
            else if (m == 0xDA) break;   // start of scan: all tables seen
            p = p + 2 + segLen;
        }
        int? q = null; bool exact = false;
        if (luma != null) (q, exact) = EstimateQuality(luma);
        return new JpegStructure(true, eoi, luma, chroma, prog, w, h, exif, q, exact);
    }

    /// <summary>
    /// Quality 1..100 by matching the luminance quantisation table (zigzag order) against the libjpeg-scaled standard table.
    /// Exact when the table is a standard scaled one (most encoders); otherwise an approximation from the overall scale (camera/Photoshop tables).
    /// </summary>
    public static (int Quality, bool Exact) EstimateQuality(int[] lumaZigzag)
    {
        int bestQ = 50; double bestErr = double.MaxValue;
        for (int q = 1; q <= 100; q++)
        {
            int scale = q < 50 ? 5000 / q : 200 - 2 * q;
            double err = 0;
            for (int k = 0; k < 64; k++)
            {
                int e = Math.Clamp((StdLuma[Zigzag[k]] * scale + 50) / 100, 1, 255);
                err += Math.Abs(e - lumaZigzag[k]);
            }
            if (err < bestErr) { bestErr = err; bestQ = q; }
        }
        return (bestQ, bestErr <= 64 * 0.75);
    }
}

internal static class ExifReader
{
    public static ExifData Read(byte[] b, int start, int end)
    {
        try
        {
            if (end - start < 8) return ExifData.Empty;
            bool le = b[start] == 'I' && b[start + 1] == 'I';
            if (!le && !(b[start] == 'M' && b[start + 1] == 'M')) return ExifData.Empty;
            uint U16(int o) => o < start || o + 2 > end ? 0 : le ? (uint)(b[o] | b[o + 1] << 8) : (uint)(b[o] << 8 | b[o + 1]);
            uint U32(int o) => o < start || o + 4 > end ? 0 : le ? (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24) : (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]);
            if (U16(start + 2) != 42) return ExifData.Empty;

            string? make = null, model = null, software = null, date = null, lens = null, original = null, subsec = null; int? orient = null; bool gps = false, exposure = false;

            string? Str(int entry, uint type, uint count)
            {
                if (type != 2 || count == 0 || count > 256) return null;
                int off = count <= 4 ? entry + 8 : start + (int)U32(entry + 8);
                if (off < start || off + (int)count > end) return null;
                var s = Encoding.ASCII.GetString(b, off, (int)count).Trim('\0', ' ', '\r', '\n');
                return s.Length == 0 ? null : s;
            }

            void Ifd(int ifdOff, int kind, int depth)
            {
                if (depth > 3) return;
                int o = start + ifdOff;
                if (o < start || o + 2 > end) return;
                int cnt = (int)U16(o);
                if (cnt > 512) return;
                for (int i = 0; i < cnt; i++)
                {
                    int e = o + 2 + i * 12;
                    if (e + 12 > end) break;
                    uint tag = U16(e), type = U16(e + 2), count = U32(e + 4);
                    if (kind == 0)           // IFD0
                    {
                        switch (tag)
                        {
                            case 0x010F: make = Str(e, type, count); break;
                            case 0x0110: model = Str(e, type, count); break;
                            case 0x0131: software = Str(e, type, count); break;
                            case 0x0132: date ??= Str(e, type, count); break;
                            case 0x0112: if (type == 3) { int v = (int)U16(e + 8); if (v is >= 1 and <= 8) orient = v; } break;
                            case 0x8769: Ifd((int)U32(e + 8), 1, depth + 1); break;
                            case 0x8825: Ifd((int)U32(e + 8), 2, depth + 1); break;
                        }
                    }
                    else if (kind == 1)      // Exif IFD
                    {
                        switch (tag)
                        {
                            case 0x9003: original = Str(e, type, count); date = original ?? date; break;
                            case 0x9291: subsec = Str(e, type, count); break;
                            case 0x9004: date ??= Str(e, type, count); break;
                            case 0xA434: lens = Str(e, type, count); break;
                            case 0x829A: case 0x829D: case 0x8827: exposure = true; break;
                        }
                    }
                    else if (kind == 2)      // GPS IFD: latitude/longitude values present
                    {
                        if (tag == 0x0002 || tag == 0x0004) gps = true;
                    }
                }
            }
            Ifd((int)U32(start + 4), 0, 0);
            if (date != null && date.StartsWith("0000", StringComparison.Ordinal)) date = null;
            return new ExifData(date, make, model, software, orient, gps, lens, exposure, original, subsec);
        }
        catch { return ExifData.Empty; }
    }
}
