using System.Buffers.Binary;
using System.Numerics;

namespace DupScout.Core.Analysis.Images;

/// <summary>
/// Per-image feature set and its binary form (little-endian, 867 bytes + 32 per ORB descriptor, version byte first):
///   [0]      format version (1)
///   [1]      flags: bit0 = flat (near-zero variance; hashes are zero and the image never matches)
///   [2..5]   width  (int32)    [6..9] height (int32)    [10..17] valid-window bitmask (41 bits, int64)
///   [18..25] aHash   [26..33] wavelet(Haar) hash         (canonical orientation only)
///   [34..97] pHash x8   [98..161] dHash x8               index 0 = canonical, 1..3 = rotated 90/180/270 cw,
///                                                         4..7 = mirrored horizontally, then rotated 0/90/180/270
///   [162..209] colour signature: R,G,B planes of 4x4 block means (48 bytes)
///   [210..537] 41 window pHashes   [538..865] 41 window dHashes
///              windows in order: scale 90% on a 3x3 anchor grid, 80% on 4x4, 70% on 4x4 (of each dimension);
///              anchors are evenly spaced over the free range (offset 0 .. 1-scale)
///   [866]    ORB descriptor count n (0..100), then n x 32 bytes (v2)
/// </summary>
public sealed class ImageFeatures
{
    public const byte FormatVersion = 3;
    public const int Orientations = 8, WindowCount = 41, ColorBytes = 48;
    public const int BaseSize = 18 + 16 + 128 + ColorBytes + WindowCount * 16;
    public const int OrbBytes = 32, MaxOrb = 100, MaxOrbFlip = 50;
    /// <summary>Size of a blob without local features (kept for tests); the real size is BaseSize + 1 + 32 per descriptor.</summary>
    public const int SerializedSize = BaseSize + 2;

    public int Width, Height;
    public bool Flat;
    public long WindowMask;
    public ulong AHash, WHash;
    public ulong[] P = new ulong[Orientations], D = new ulong[Orientations];
    public byte[] Color = new byte[ColorBytes];
    public ulong[] WinP = new ulong[WindowCount], WinD = new ulong[WindowCount];
    /// <summary>Up to 100 ORB descriptors (32 bytes each, strongest first) of a 320 px version: used only to *nominate* candidates for geometric verification.</summary>
    public byte[] Orb = Array.Empty<byte>();
    /// <summary>Same for the horizontally mirrored picture (up to 50 descriptors): lets a mirrored copy be found by the same retrieval.</summary>
    public byte[] OrbFlip = Array.Empty<byte>();
    public int OrbFlipCount => OrbFlip.Length / OrbBytes;
    public int OrbCount => Orb.Length / OrbBytes;

    public bool WindowValid(int i) => (WindowMask >> i & 1) != 0;

    public byte[] Serialize()
    {
        var b = new byte[BaseSize + 1 + Orb.Length + 1 + OrbFlip.Length];
        b[0] = FormatVersion; b[1] = (byte)(Flat ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(2), Width);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(6), Height);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(10), WindowMask);
        int o = 18;
        void U(ulong v) { BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o), v); o += 8; }
        U(AHash); U(WHash);
        foreach (var v in P) U(v);
        foreach (var v in D) U(v);
        Color.CopyTo(b.AsSpan(o)); o += ColorBytes;
        foreach (var v in WinP) U(v);
        foreach (var v in WinD) U(v);
        b[o++] = (byte)OrbCount; Orb.CopyTo(b.AsSpan(o)); o += Orb.Length;
        b[o++] = (byte)OrbFlipCount; OrbFlip.CopyTo(b.AsSpan(o));
        return b;
    }

    public static ImageFeatures? Parse(byte[] s)
    {
        if (s.Length < BaseSize + 2 || s[0] != FormatVersion) return null;
        int nOrb = s[BaseSize]; if (s.Length < BaseSize + 2 + nOrb * OrbBytes) return null;
        int nFlip = s[BaseSize + 1 + nOrb * OrbBytes]; if (s.Length != BaseSize + 2 + (nOrb + nFlip) * OrbBytes) return null;
        var f = new ImageFeatures
        {
            Flat = (s[1] & 1) != 0,
            Width = BinaryPrimitives.ReadInt32LittleEndian(s.AsSpan(2)),
            Height = BinaryPrimitives.ReadInt32LittleEndian(s.AsSpan(6)),
            WindowMask = BinaryPrimitives.ReadInt64LittleEndian(s.AsSpan(10)),
        };
        int o = 18;
        ulong U() { var v = BinaryPrimitives.ReadUInt64LittleEndian(s.AsSpan(o)); o += 8; return v; }
        f.AHash = U(); f.WHash = U();
        for (int i = 0; i < Orientations; i++) f.P[i] = U();
        for (int i = 0; i < Orientations; i++) f.D[i] = U();
        s.AsSpan(o, ColorBytes).CopyTo(f.Color); o += ColorBytes;
        for (int i = 0; i < WindowCount; i++) f.WinP[i] = U();
        for (int i = 0; i < WindowCount; i++) f.WinD[i] = U();
        o++; f.Orb = nOrb == 0 ? Array.Empty<byte>() : s.AsSpan(o, nOrb * OrbBytes).ToArray(); o += nOrb * OrbBytes;
        o++; f.OrbFlip = nFlip == 0 ? Array.Empty<byte>() : s.AsSpan(o, nFlip * OrbBytes).ToArray();
        return f;
    }

    public static int Hamming(ulong a, ulong b) => BitOperations.PopCount(a ^ b);
}
