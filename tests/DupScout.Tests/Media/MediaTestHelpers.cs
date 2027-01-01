using System.Diagnostics;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Media;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Tests.Media;

/// <summary>Shared helpers: tool discovery, ffmpeg invocation for generating fixtures, FileRecord/AnalysisInput builders.</summary>
internal static class MediaEnv
{
    public static readonly ToolLocator Tools = new();
    public static bool ToolsPresent => Tools.Ffmpeg != null && Tools.Ffprobe != null;
    public static readonly SemaphoreSlim Gate = new(4);

    public static string NewTempDir(string prefix)
    {
        var d = Path.Combine(Path.GetTempPath(), $"dupscout-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(d);
        return d;
    }

    /// <summary>Runs ffmpeg for fixture generation; throws on failure so tests fail loudly.</summary>
    public static void Ffmpeg(params string[] args)
    {
        var all = new List<string> { "-nostdin", "-v", "error", "-y" };
        all.AddRange(args);
        var r = FfmpegRunner.Run(Tools.Ffmpeg, all, 1 << 20, TimeSpan.FromMinutes(3), null, CancellationToken.None);
        if (!r.Ok) throw new InvalidOperationException($"ffmpeg failed ({r.ExitCode}): {r.Stderr}\nargs: {string.Join(' ', args)}");
    }

    public static FileRecord Record(string path, long id = 0, string? sha = null) => new()
    {
        Id = id, Path = path, Size = File.Exists(path) ? new FileInfo(path).Length : 0,
        Extension = Path.GetExtension(path).ToLowerInvariant(), Sha256 = sha,
    };

    public static AnalysisInput Input(string path, long id = 0) => new()
    {
        File = Record(path, id), Tools = Tools, Log = NullLog.Instance,
        Limits = new PerformanceSettings().Resolve(), ExternalProcessGate = Gate,
    };

    public static MatchContext Ctx(SimilaritySettings? s = null) => new() { Settings = s ?? new SimilaritySettings(), Log = NullLog.Instance };

    public static (FeatureResult res, FeatureItem item) Extract(IContentAnalyzer a, string path, long id)
    {
        var res = a.Extract(Input(path, id), CancellationToken.None) ?? throw new InvalidOperationException("Extract returned null for " + path);
        return (res, new FeatureItem(id, Record(path, id), res.Data));
    }

    public static double Time(Action a) { var sw = Stopwatch.StartNew(); a(); return sw.Elapsed.TotalMilliseconds; }
}

/// <summary>Deterministic synthetic "music": random-walk melodies with harmonics, bass, hi-hat noise and a noise floor.</summary>
internal static class Synth
{
    public static short[] Song(int seed, double seconds, int sampleRate = 44100)
    {
        var rng = new Random(seed * 7919 + 13);
        int n = (int)(seconds * sampleRate);
        var buf = new float[n];
        double bpm = 70 + rng.NextDouble() * 90, beat = 60.0 / bpm;
        double root = 110 * Math.Pow(2, rng.NextDouble() * 2);
        int[][] scales = { new[] { 0, 2, 4, 7, 9 }, new[] { 0, 3, 5, 7, 10 }, new[] { 0, 2, 3, 5, 7, 8, 10 }, new[] { 0, 2, 4, 5, 7, 9, 11 } };
        var scale = scales[rng.Next(scales.Length)];
        int nh = 2 + rng.Next(4);
        var harm = Enumerable.Range(0, nh).Select(h => (rng.NextDouble() * 0.8 + 0.2) / (h + 1)).ToArray();
        double vibRate = 3 + rng.NextDouble() * 4, vibDepth = 0.002 + rng.NextDouble() * 0.006;

        int degree = rng.Next(scale.Length), octave = 1;
        double t = 0;
        while (t < seconds)
        {
            double len = beat * (rng.Next(3) == 0 ? 1 : 0.5) * (rng.Next(5) == 0 ? 2 : 1);
            degree = Math.Clamp(degree + rng.Next(-2, 3), 0, scale.Length * 2 - 1);
            int semis = scale[degree % scale.Length] + 12 * (degree / scale.Length) + 12 * octave;
            double f = root * Math.Pow(2, semis / 12.0);
            AddNote(buf, sampleRate, t, len * 0.95, f, harm, 0.35, vibRate, vibDepth);
            if (rng.Next(3) == 0) AddNote(buf, sampleRate, t, len * 0.9, f * 1.5, harm, 0.12, vibRate, vibDepth);
            t += len;
        }
        for (double bt = 0; bt < seconds; bt += beat * 2)
            AddNote(buf, sampleRate, bt, beat * 1.9, root * Math.Pow(2, scale[rng.Next(scale.Length)] / 12.0) / 2, new[] { 1.0, 0.4 }, 0.3, 0, 0);
        for (double ht = 0; ht < seconds; ht += beat / 2)
            if (rng.Next(4) != 0) AddNoise(buf, sampleRate, ht, 0.06 + rng.NextDouble() * 0.05, 0.12 * rng.NextDouble() + 0.04, rng);
        for (int i = 0; i < n; i++) buf[i] += (float)((rng.NextDouble() - 0.5) * 0.004);

        float peak = 1e-6f;
        foreach (var s in buf) peak = Math.Max(peak, Math.Abs(s));
        var pcm = new short[n];
        for (int i = 0; i < n; i++) pcm[i] = (short)Math.Clamp(buf[i] / peak * 0.8 * 32767, -32768, 32767);
        return pcm;
    }

    private static void AddNote(float[] buf, int sr, double start, double len, double f, double[] harm, double amp, double vibRate, double vibDepth)
    {
        int i0 = (int)(start * sr), cnt = (int)(len * sr);
        double phase = 0;
        for (int k = 0; k < cnt && i0 + k < buf.Length; k++)
        {
            double tt = (double)k / sr;
            double env = Math.Min(1, tt / 0.01) * Math.Exp(-tt * 3.0 / Math.Max(len, 0.05)) * Math.Min(1, (len - tt) / 0.02 + 0.0);
            double ff = f * (1 + vibDepth * Math.Sin(2 * Math.PI * vibRate * tt));
            phase += 2 * Math.PI * ff / sr;
            double s = 0;
            for (int h = 0; h < harm.Length; h++) s += harm[h] * Math.Sin(phase * (h + 1));
            buf[i0 + k] += (float)(s * env * amp);
        }
    }

    private static void AddNoise(float[] buf, int sr, double start, double len, double amp, Random rng)
    {
        int i0 = (int)(start * sr), cnt = (int)(len * sr);
        for (int k = 0; k < cnt && i0 + k < buf.Length; k++)
            buf[i0 + k] += (float)((rng.NextDouble() * 2 - 1) * amp * Math.Exp(-8.0 * k / cnt));
    }

    public static void WriteWav(string path, short[] pcm, int sampleRate = 44100)
    {
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        int bytes = pcm.Length * 2;
        w.Write("RIFF"u8.ToArray()); w.Write(36 + bytes); w.Write("WAVEfmt "u8.ToArray());
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(sampleRate); w.Write(sampleRate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(bytes);
        var b = new byte[bytes];
        Buffer.BlockCopy(pcm, 0, b, 0, bytes);
        w.Write(b);
    }
}
