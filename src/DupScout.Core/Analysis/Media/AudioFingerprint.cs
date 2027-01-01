using System.Buffers.Binary;
using System.Text;

namespace DupScout.Core.Analysis.Media;

/// <summary>
/// Haitsma-Kalker style audio fingerprint: mono 5512 Hz PCM, 2048-sample Hann frames every 256 samples (~46 ms, 8x overlap),
/// 33 log-spaced bands over 300-2000 Hz, bit m of a frame word = sign of the time+frequency double difference of band energies.
/// Frames following/within near-silence are masked out (digital silence otherwise "matches" everything).
/// </summary>
public static class AudioFingerprinter
{
    public const int SampleRate = 5512, FrameLen = 2048, Hop = 256, BandCount = 33;
    public const double LowHz = 300, HighHz = 2000, MsPerFrame = Hop * 1000.0 / SampleRate;
    /// <summary>RMS (int16 units) below which a frame is "silent".</summary>
    private const double SilenceRms = 8;

    private static readonly Fft Fft = new(FrameLen);
    private static readonly double[] Window = BuildWindow();
    private static readonly int[] Edges = BuildEdges();

    private static double[] BuildWindow()
    {
        var w = new double[FrameLen];
        for (int i = 0; i < FrameLen; i++) w[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FrameLen - 1));
        return w;
    }

    private static int[] BuildEdges()
    {
        var e = new int[BandCount + 1];
        double binHz = (double)SampleRate / FrameLen;
        for (int k = 0; k <= BandCount; k++)
            e[k] = (int)Math.Round(LowHz * Math.Pow(HighHz / LowHz, (double)k / BandCount) / binHz);
        for (int k = 1; k <= BandCount; k++) if (e[k] <= e[k - 1]) e[k] = e[k - 1] + 1;
        return e;
    }

    /// <summary>Returns one word per frame transition (first frame only seeds the differences).</summary>
    public static (uint[] words, bool[] valid) Compute(ReadOnlySpan<short> pcm)
    {
        int frames = pcm.Length < FrameLen ? 0 : (pcm.Length - FrameLen) / Hop + 1;
        if (frames < 2) return (Array.Empty<uint>(), Array.Empty<bool>());
        var words = new uint[frames - 1];
        var valid = new bool[frames - 1];
        var re = new double[FrameLen]; var im = new double[FrameLen];
        var prev = new double[BandCount]; var cur = new double[BandCount];
        bool prevOk = false;
        for (int f = 0; f < frames; f++)
        {
            int off = f * Hop;
            double sq = 0;
            for (int i = 0; i < FrameLen; i++) { double s = pcm[off + i]; sq += s * s; re[i] = s * Window[i]; im[i] = 0; }
            bool ok = Math.Sqrt(sq / FrameLen) >= SilenceRms;
            if (ok)
            {
                Fft.Transform(re, im);
                for (int b = 0; b < BandCount; b++)
                {
                    double e = 0;
                    for (int k = Edges[b]; k < Edges[b + 1]; k++) e += re[k] * re[k] + im[k] * im[k];
                    cur[b] = e;
                }
            }
            if (f > 0)
            {
                uint w = 0;
                if (ok && prevOk)
                    for (int m = 0; m < 32; m++)
                        if ((cur[m] - cur[m + 1]) - (prev[m] - prev[m + 1]) > 0) w |= 1u << m;
                words[f - 1] = w; valid[f - 1] = ok && prevOk;
            }
            (prev, cur) = (cur, prev); prevOk = ok;
        }
        return (words, valid);
    }
}

/// <summary>
/// Audio feature blob (v1), little-endian: [ver u8][durationMs u32][bitrateKbps u16][tagHash u32][codecLen u8][codec ascii]
/// [n u16][n x word u32][ceil(n/8) bytes validity bitmap]. About 5.5 KB for the 60 s window.
/// </summary>
public sealed class AudioFeatures
{
    public const byte FormatVersion = 1;
    public uint DurationMs { get; init; }
    public ushort BitrateKbps { get; init; }
    public uint TagHash { get; init; }          // 0 = no tags
    public string Codec { get; init; } = "";
    public uint[] Words { get; init; } = Array.Empty<uint>();
    public bool[] Valid { get; init; } = Array.Empty<bool>();

    public int ValidCount { get { int c = 0; foreach (var v in Valid) if (v) c++; return c; } }

    public byte[] Encode()
    {
        var codec = Encoding.ASCII.GetBytes(Codec.Length > 15 ? Codec[..15] : Codec);
        int n = Words.Length;
        var b = new byte[1 + 4 + 2 + 4 + 1 + codec.Length + 2 + 4 * n + (n + 7) / 8];
        int o = 0;
        b[o++] = FormatVersion;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), DurationMs); o += 4;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), BitrateKbps); o += 2;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), TagHash); o += 4;
        b[o++] = (byte)codec.Length; codec.CopyTo(b, o); o += codec.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), (ushort)n); o += 2;
        foreach (var w in Words) { BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), w); o += 4; }
        for (int i = 0; i < n; i++) if (Valid[i]) b[o + (i >> 3)] |= (byte)(1 << (i & 7));
        return b;
    }

    public static AudioFeatures? Decode(byte[] b)
    {
        if (b == null || b.Length < 14 || b[0] != FormatVersion) return null;
        int o = 1;
        uint dur = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o)); o += 4;
        ushort br = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o)); o += 2;
        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o)); o += 4;
        int cl = b[o++];
        if (o + cl + 2 > b.Length) return null;
        var codec = Encoding.ASCII.GetString(b, o, cl); o += cl;
        int n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o)); o += 2;
        if (b.Length != o + 4 * n + (n + 7) / 8) return null;
        var words = new uint[n]; var valid = new bool[n];
        for (int i = 0; i < n; i++, o += 4) words[i] = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
        for (int i = 0; i < n; i++) valid[i] = (b[o + (i >> 3)] & (1 << (i & 7))) != 0;
        return new AudioFeatures { DurationMs = dur, BitrateKbps = br, TagHash = tag, Codec = codec, Words = words, Valid = valid };
    }
}
