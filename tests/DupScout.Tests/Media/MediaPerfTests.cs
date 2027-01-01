using System.Diagnostics;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Media;
using DupScout.Core.Models;
using Xunit.Abstractions;

namespace DupScout.Tests.Media;

/// <summary>Timing measurements (printed) plus scale tests over synthetic feature blobs.</summary>
public class MediaPerfTests
{
    private readonly ITestOutputHelper _out;
    public MediaPerfTests(ITestOutputHelper o) { _out = o; }

    private static FeatureItem Item(long id, byte[] data) => new(id, new FileRecord { Id = id, Path = $"f{id}", Size = 1000 + id }, data);

    [SkippableFact]
    public void Timing_OneMinute720pH264_Extract()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var dir = MediaEnv.NewTempDir("perfv");
        try
        {
            var path = Path.Combine(dir, "min720.mp4");
            MediaEnv.Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30", "-f", "lavfi", "-i", "sine=f=440", "-t", "60",
                "-c:v", "libx264", "-preset", "veryfast", "-b:v", "3M", "-c:a", "aac", "-pix_fmt", "yuv420p", path);
            var an = new VideoAnalyzer();
            var times = new List<double>();
            for (int i = 0; i < 5; i++)
            {
                FeatureResult? r = null;
                times.Add(MediaEnv.Time(() => r = an.Extract(MediaEnv.Input(path, 1), CancellationToken.None)));
                Assert.NotNull(r);
            }
            times.Sort();
            _out.WriteLine($"VIDEO 1-min 720p H.264 ({new FileInfo(path).Length / 1e6:F1} MB) Extract ms: median {times[2]:F0}, min {times[0]:F0}, max {times[4]:F0}");
            Assert.True(times[2] < 20000);
        }
        finally { Directory.Delete(dir, true); }
    }

    [SkippableFact]
    public void Timing_FourMinuteMp3_Extract()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var dir = MediaEnv.NewTempDir("perfa");
        try
        {
            var wav = Path.Combine(dir, "long.wav");
            Synth.WriteWav(wav, Synth.Song(42, 240));
            var mp3 = Path.Combine(dir, "long.mp3");
            MediaEnv.Ffmpeg("-i", wav, "-c:a", "libmp3lame", "-b:a", "192k", mp3);
            File.Delete(wav);
            var an = new AudioAnalyzer();
            var times = new List<double>();
            for (int i = 0; i < 5; i++)
            {
                FeatureResult? r = null;
                times.Add(MediaEnv.Time(() => r = an.Extract(MediaEnv.Input(mp3, 1), CancellationToken.None)));
                Assert.NotNull(r);
                if (i == 0) _out.WriteLine($"blob bytes: {r!.Data.Length}");
            }
            times.Sort();
            _out.WriteLine($"AUDIO 4-min MP3 ({new FileInfo(mp3).Length / 1e6:F1} MB) Extract ms: median {times[2]:F0}, min {times[0]:F0}, max {times[4]:F0}");
            Assert.True(times[2] < 10000 * FfmpegRunner.TimeoutScale, $"median {times[2]:F0} ms");   // order-of-magnitude guard; the real numbers are printed above
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Scale_20kAudioBlobs_Match()
    {
        const int N = 20000, Planted = 300, Frames = 1290;
        var rng = new Random(7);
        var items = new List<FeatureItem>(N);
        var allValid = Enumerable.Repeat(true, Frames).ToArray();
        for (int i = 0; i < N - Planted; i++)
        {
            var w = new uint[Frames];
            for (int k = 0; k < Frames; k++) w[k] = (uint)rng.NextInt64(0, 1L << 32);
            items.Add(Item(i + 1, new AudioFeatures { DurationMs = (uint)rng.Next(120_000, 300_000), BitrateKbps = 128, Codec = "mp3", Words = w, Valid = allValid }.Encode()));
        }
        // planted near-duplicates: copy of an earlier file, ~8 % bit errors and a 0-40 frame shifted start
        var expected = new HashSet<(long, long)>();
        var sources = Enumerable.Range(0, N - Planted).OrderBy(_ => rng.Next()).Take(Planted).ToArray();
        for (int p = 0; p < Planted; p++)
        {
            int srcIdx = sources[p];
            var src = AudioFeatures.Decode(items[srcIdx].Data)!;
            int shift = rng.Next(0, 41);
            var w = new uint[Frames - shift];
            for (int k = 0; k < w.Length; k++)
            {
                uint x = src.Words[k + shift];
                for (int b = 0; b < 32; b++) if (rng.NextDouble() < 0.08) x ^= 1u << b;
                w[k] = x;
            }
            long id = N - Planted + p + 1;
            items.Add(Item(id, new AudioFeatures { DurationMs = src.DurationMs - (uint)(shift * 46), BitrateKbps = 64, Codec = "ogg", Words = w, Valid = new bool[w.Length].Select(_ => true).ToArray() }.Encode()));
            expected.Add((srcIdx + 1, id));
        }

        var sw = Stopwatch.StartNew();
        var pairs = new AudioAnalyzer().Match(items, MediaEnv.Ctx(), CancellationToken.None);
        sw.Stop();
        int found = pairs.Count(p => expected.Contains((p.A, p.B)));
        _out.WriteLine($"AUDIO Match N={N}: {sw.ElapsedMilliseconds} ms, planted found {found}/{Planted}, extra pairs {pairs.Count - found}");
        Assert.True(found >= Planted * 0.98, $"found {found}");
        Assert.Equal(0, pairs.Count - found);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), "match took " + sw.Elapsed);
    }

    private static VideoFrame RandomFrame(Random rng)
    {
        ulong P = (ulong)rng.NextInt64() >> 1, D = (ulong)rng.NextInt64();
        ulong pm = 0, dm = 0;
        for (int b = 0; b < 63; b++) if (rng.NextDouble() < 0.8) pm |= 1UL << b;
        for (int b = 0; b < 64; b++) if (rng.NextDouble() < 0.85) dm |= 1UL << b;
        return new VideoFrame(VideoFrame.Valid, (byte)rng.Next(40, 200), P, pm, D, dm);
    }

    private static List<FeatureItem> VideoSet(int n, int planted, Random rng, Func<Random, uint> duration, out HashSet<(long, long)> expected)
    {
        var items = new List<FeatureItem>(n);
        for (int i = 0; i < n - planted; i++)
        {
            var fr = Enumerable.Range(0, 12).Select(_ => RandomFrame(rng)).ToArray();
            items.Add(Item(i + 1, new VideoFeatures { DurationMs = duration(rng), Width = 1280, Height = 720, Frames = fr }.Encode()));
        }
        expected = new HashSet<(long, long)>();
        var sources = Enumerable.Range(0, n - planted).OrderBy(_ => rng.Next()).Take(planted).ToArray();
        for (int p = 0; p < planted; p++)
        {
            int srcIdx = sources[p];
            var src = VideoFeatures.Decode(items[srcIdx].Data)!;
            var fr = src.Frames.Select(f =>
            {
                ulong flipP = 0, flipD = 0;
                for (int k = 0; k < 3; k++) { flipP |= 1UL << rng.Next(63); flipD |= 1UL << rng.Next(64); }
                return f with { P = f.P ^ flipP, D = f.D ^ flipD };
            }).ToArray();
            long id = n - planted + p + 1;
            items.Add(Item(id, new VideoFeatures { DurationMs = src.DurationMs + (uint)(src.DurationMs / 1000), Width = (ushort)(p % 2 == 0 ? 640 : 1280), Height = (ushort)(p % 2 == 0 ? 360 : 720), Frames = fr }.Encode()));
            expected.Add((srcIdx + 1, id));
        }
        return items;
    }

    [Fact]
    public void Scale_20kVideoBlobs_Match_RealisticDurationSpread()
    {
        const int N = 20000, Planted = 300;
        var rng = new Random(11);
        var items = VideoSet(N, Planted, rng, r => (uint)(Math.Exp(r.NextDouble() * Math.Log(7200.0 / 5)) * 5000), out var expected);
        var sw = Stopwatch.StartNew();
        var pairs = new VideoAnalyzer().Match(items, MediaEnv.Ctx(), CancellationToken.None);
        sw.Stop();
        int found = pairs.Count(p => expected.Contains((p.A, p.B)));
        _out.WriteLine($"VIDEO Match N={N} (log-uniform durations 5 s..2 h): {sw.ElapsedMilliseconds} ms, planted found {found}/{Planted}, extra pairs {pairs.Count - found}");
        Assert.True(found >= Planted * 0.98, $"found {found}");
        Assert.Equal(0, pairs.Count - found);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Scale_20kVideoBlobs_Match_WorstCase_AllWithinOneDurationWindow()
    {
        const int N = 20000, Planted = 100;
        var rng = new Random(13);
        // 20k clips whose lengths all lie within 3 % of each other (25 min +- 1.5 %): the brute-force window must be narrowed.
        var items = VideoSet(N, Planted, rng, r => (uint)(1_500_000 + r.Next(0, 45_000)), out var expected);
        var sw = Stopwatch.StartNew();
        var pairs = new VideoAnalyzer().Match(items, MediaEnv.Ctx(), CancellationToken.None);
        sw.Stop();
        int found = pairs.Count(p => expected.Contains((p.A, p.B)));
        _out.WriteLine($"VIDEO Match N={N} (WORST CASE: all lengths within one 3% window): {sw.ElapsedMilliseconds} ms, planted found {found}/{Planted}, extra {pairs.Count - found}");
        Assert.True(found >= Planted * 0.95, $"found {found}");
        Assert.Equal(0, pairs.Count - found);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Scale_20kVideoBlobs_Match_AllIdenticalDuration_FallsBackToLsh()
    {
        const int N = 20000, Planted = 100;
        var rng = new Random(17);
        var items = VideoSet(N, Planted, rng, _ => 1_500_000, out var expected);   // >3000 clips with the very same length
        var sw = Stopwatch.StartNew();
        var pairs = new VideoAnalyzer().Match(items, MediaEnv.Ctx(), CancellationToken.None);
        sw.Stop();
        int found = pairs.Count(p => expected.Contains((p.A, p.B)));
        _out.WriteLine($"VIDEO Match N={N} (all exactly one duration => LSH only, synthetic masks ~80% strong): {sw.ElapsedMilliseconds} ms, planted found {found}/{Planted}, extra {pairs.Count - found}");
        Assert.True(found >= Planted * 0.5);   // LSH recall is lower than brute force; documented limit
        Assert.Equal(0, pairs.Count - found);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30));
    }
}
