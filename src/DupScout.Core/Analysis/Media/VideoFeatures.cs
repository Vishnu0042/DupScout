using System.Buffers.Binary;
using System.Numerics;

namespace DupScout.Core.Analysis.Media;

/// <summary>
/// One sampled frame: 64-bit DCT pHash (bits in zig-zag frequency order), 64-bit dHash, each with a "strong bit" mask
/// (bits whose underlying value is clearly away from the threshold and hence stable under re-encoding), and mean luma.
/// Flat (near-constant) or missing frames are unusable.
/// </summary>
public readonly record struct VideoFrame(byte Flags, byte Luma, ulong P, ulong PM, ulong D, ulong DM)
{
    public const byte Valid = 1, Flat = 2;
    public bool Usable => (Flags & Valid) != 0 && (Flags & Flat) == 0;
}

/// <summary>
/// Video feature blob (v1), little-endian: [ver u8][durationMs u32][w u16][h u16][n u8] then
/// n x [flags u8][luma u8][pHash u64][pMask u64][dHash u64][dMask u64]. Frame i was sampled at (i+0.5)/n of the duration.
/// 10 + 34*12 = 418 bytes for the default 12 samples.
/// </summary>
public sealed class VideoFeatures
{
    public const byte FormatVersion = 1;
    private const int FrameBytes = 34;
    public uint DurationMs { get; init; }
    public ushort Width { get; init; }
    public ushort Height { get; init; }
    public VideoFrame[] Frames { get; init; } = Array.Empty<VideoFrame>();

    public int UsableCount { get { int c = 0; foreach (var f in Frames) if (f.Usable) c++; return c; } }

    public byte[] Encode()
    {
        var b = new byte[10 + FrameBytes * Frames.Length];
        b[0] = FormatVersion;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(1), DurationMs);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(5), Width);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(7), Height);
        b[9] = (byte)Frames.Length;
        int o = 10;
        foreach (var f in Frames)
        {
            b[o] = f.Flags; b[o + 1] = f.Luma;
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o + 2), f.P);
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o + 10), f.PM);
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o + 18), f.D);
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o + 26), f.DM);
            o += FrameBytes;
        }
        return b;
    }

    public static VideoFeatures? Decode(byte[] b)
    {
        if (b == null || b.Length < 10 || b[0] != FormatVersion) return null;
        int n = b[9];
        if (n == 0 || b.Length != 10 + FrameBytes * n) return null;
        var frames = new VideoFrame[n];
        int o = 10;
        for (int i = 0; i < n; i++, o += FrameBytes)
            frames[i] = new VideoFrame(b[o], b[o + 1],
                BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o + 2)), BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o + 10)),
                BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o + 18)), BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o + 26)));
        return new VideoFeatures
        {
            DurationMs = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(1)),
            Width = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(5)),
            Height = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(7)),
            Frames = frames,
        };
    }
}

/// <summary>Frame hashing on a 32x32 gray raster.</summary>
public static class FrameHasher
{
    public const int Size = 32;
    private const double FlatStdDev = 3.0;
    /// <summary>A pHash bit is "strong" when its DCT coefficient is this far from the median (unnormalised 32x32 DCT: pixel noise s gives ~16*s).</summary>
    private const double StrongDct = 30;
    /// <summary>A dHash bit is "strong" when the neighbouring cell means differ by more than this many gray levels.</summary>
    private const double StrongDiff = 2.0;
    private const int MinStrongBits = 16;

    private static readonly double[,] Cos = BuildCos();
    private static readonly int[] ZigZag = BuildZigZag();   // coefficient index (v*8+u) for bit k, DC excluded

    private static double[,] BuildCos()
    {
        var c = new double[8, Size];
        for (int u = 0; u < 8; u++)
            for (int x = 0; x < Size; x++)
                c[u, x] = Math.Cos((2 * x + 1) * u * Math.PI / (2 * Size));
        return c;
    }

    private static int[] BuildZigZag()
    {
        var l = new List<(int s, int u, int idx)>();
        for (int v = 0; v < 8; v++)
            for (int u = 0; u < 8; u++)
                if (u + v > 0) l.Add((u + v, u, v * 8 + u));
        return l.OrderBy(t => t.s).ThenBy(t => t.u).Select(t => t.idx).ToArray();
    }

    public static VideoFrame Hash(ReadOnlySpan<byte> gray)
    {
        if (gray.Length < Size * Size) return default;
        double sum = 0, sum2 = 0;
        for (int i = 0; i < Size * Size; i++) { sum += gray[i]; sum2 += (double)gray[i] * gray[i]; }
        double mean = sum / (Size * Size), sd = Math.Sqrt(Math.Max(0, sum2 / (Size * Size) - mean * mean));
        byte luma = (byte)Math.Clamp((int)Math.Round(mean), 0, 255);
        const byte flat = VideoFrame.Valid | VideoFrame.Flat;
        if (sd < FlatStdDev) return new VideoFrame(flat, luma, 0, 0, 0, 0);
        var (p, pm) = PHash(gray);
        var (d, dm) = DHash(gray);
        if (BitOperations.PopCount(pm) + BitOperations.PopCount(dm) < MinStrongBits) return new VideoFrame(flat, luma, 0, 0, 0, 0);
        return new VideoFrame(VideoFrame.Valid, luma, p, pm, d, dm);
    }

    private static (ulong h, ulong strong) PHash(ReadOnlySpan<byte> g)
    {
        Span<double> rows = stackalloc double[Size * 8];   // [y, u]
        for (int y = 0; y < Size; y++)
            for (int u = 0; u < 8; u++)
            {
                double s = 0;
                for (int x = 0; x < Size; x++) s += g[y * Size + x] * Cos[u, x];
                rows[y * 8 + u] = s;
            }
        Span<double> coef = stackalloc double[64];
        for (int v = 0; v < 8; v++)
            for (int u = 0; u < 8; u++)
            {
                double s = 0;
                for (int y = 0; y < Size; y++) s += rows[y * 8 + u] * Cos[v, y];
                coef[v * 8 + u] = s;
            }
        Span<double> sorted = stackalloc double[63];
        for (int k = 0; k < 63; k++) sorted[k] = coef[ZigZag[k]];
        var ac = sorted.ToArray();
        sorted.Sort();
        double median = sorted[31];
        ulong h = 0, strong = 0;
        for (int k = 0; k < 63; k++)
        {
            double d = ac[k] - median;
            if (d > 0) h |= 1UL << k;
            if (Math.Abs(d) > StrongDct) strong |= 1UL << k;
        }
        return (h, strong);
    }

    /// <summary>Horizontal-gradient hash on a 9x8 area-averaged raster.</summary>
    private static (ulong h, ulong strong) DHash(ReadOnlySpan<byte> g)
    {
        Span<double> small = stackalloc double[9 * 8];
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 9; x++)
            {
                int x0 = x * Size / 9, x1 = Math.Max(x0 + 1, (x + 1) * Size / 9), y0 = y * 4, y1 = y0 + 4;
                double s = 0; int c = 0;
                for (int yy = y0; yy < y1; yy++) for (int xx = x0; xx < x1; xx++) { s += g[yy * Size + xx]; c++; }
                small[y * 9 + x] = s / c;
            }
        ulong h = 0, strong = 0;
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
            {
                double diff = small[y * 9 + x] - small[y * 9 + x + 1];
                int bit = y * 8 + x;
                if (diff > 0) h |= 1UL << bit;
                if (Math.Abs(diff) > StrongDiff) strong |= 1UL << bit;
            }
        return (h, strong);
    }

    public static int Hamming(ulong a, ulong b) => BitOperations.PopCount(a ^ b);
}
