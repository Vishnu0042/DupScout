using DupScout.Core.Analysis.Media;
using DupScout.Core.Models;

namespace DupScout.Tests.Media;

[Collection("VideoMedia")]
public class VideoRobustnessTests
{
    private readonly VideoFixture _fx;
    private readonly VideoAnalyzer _an = new();
    public VideoRobustnessTests(VideoFixture fx) { _fx = fx; }

    [SkippableFact]
    public void Extract_BadInputs_ReturnNullWithoutThrowingOrHanging()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var dir = MediaEnv.NewTempDir("vidbad");
        try
        {
            var zero = Path.Combine(dir, "zero.mp4"); File.WriteAllBytes(zero, Array.Empty<byte>());
            var text = Path.Combine(dir, "text.mkv"); File.WriteAllText(text, new string('y', 8000));
            var junk = Path.Combine(dir, "junk.avi"); var rnd = new byte[200_000]; new Random(2).NextBytes(rnd); File.WriteAllBytes(junk, rnd);
            var missing = Path.Combine(dir, "missing.mp4");
            var audioOnly = _fx.Files.Count > 0 ? Path.Combine(dir, "audio.mp4") : "";
            MediaEnv.Ffmpeg("-f", "lavfi", "-i", "sine=d=3", "-c:a", "aac", audioOnly);   // valid container without a video stream
            var head = Path.Combine(dir, "head.mp4"); File.WriteAllBytes(head, File.ReadAllBytes(_fx.Files["mandel|orig"]).Take(30).ToArray());
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var p in new[] { zero, text, junk, missing, audioOnly, head })
                Assert.Null(_an.Extract(MediaEnv.Input(p, 1), CancellationToken.None));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(40), "took " + sw.Elapsed);
        }
        finally { Directory.Delete(dir, true); }
    }

    [SkippableFact]
    public void Extract_TruncatedFile_NoThrow_NoHang()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var dir = MediaEnv.NewTempDir("vidcut");
        try
        {
            var src = File.ReadAllBytes(_fx.Files["life|orig"]);
            var cut = Path.Combine(dir, "half.mp4"); File.WriteAllBytes(cut, src.Take(src.Length / 2).ToArray());
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = _an.Extract(MediaEnv.Input(cut, 1), CancellationToken.None);   // may be null (moov missing) or a partial result
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30));
            if (r != null) Assert.NotNull(VideoFeatures.Decode(r.Data));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Extract_ToolsMissing_ReturnsNull()
    {
        var f = Path.GetTempFileName();
        try
        {
            Assert.Null(_an.Extract(MediaEnv.Input(f, 1), null, null, CancellationToken.None));
            Assert.Null(_an.Extract(MediaEnv.Input(f, 1), @"C:\nope\ffmpeg.exe", @"C:\nope\ffprobe.exe", CancellationToken.None));
        }
        finally { File.Delete(f); }
    }

    [SkippableFact]
    public void Extract_HonoursCancellation()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => _an.Extract(MediaEnv.Input(_fx.Files["life|orig"], 1), cts.Token));
    }

    [SkippableFact]
    public void Match_SkipsIdenticalSha256_AndHonoursCancellation()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var a = MediaEnv.Extract(_an, _fx.Files["life|orig"], 1).item;
        var b = MediaEnv.Extract(_an, _fx.Files["life|lowq"], 2).item;
        Assert.Single(_an.Match(new[] { a, b }, MediaEnv.Ctx(), CancellationToken.None));
        var sameSha = new[] { a, b }.Select(i => new FeatureItem(i.FileId, new FileRecord { Id = i.FileId, Path = i.File.Path, Sha256 = "ab" }, i.Data)).ToList();
        Assert.Empty(_an.Match(sameSha, MediaEnv.Ctx(), CancellationToken.None));
        // 300 items so the periodic cancellation check fires
        var many = Enumerable.Range(0, 300).Select(i => new FeatureItem(i, new FileRecord { Id = i }, a.Data)).ToList();
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => _an.Match(many, MediaEnv.Ctx(), cts.Token));
    }

    [Fact]
    public void Match_CorruptOrForeignBlobs_AreIgnored()
    {
        var junk = new FeatureItem(1, new FileRecord { Id = 1 }, new byte[] { 9, 9, 9 });
        var empty = new FeatureItem(2, new FileRecord { Id = 2 }, Array.Empty<byte>());
        Assert.Empty(_an.Match(new[] { junk, empty }, MediaEnv.Ctx(), CancellationToken.None));
        Assert.Empty(new AudioAnalyzer().Match(new[] { junk, empty }, MediaEnv.Ctx(), CancellationToken.None));
    }
}
