using DupScout.Core.Analysis.Media;
using DupScout.Core.Models;
using Xunit.Abstractions;

namespace DupScout.Tests.Media;

public class AudioAnalyzerTests : IClassFixture<AudioFixture>
{
    private readonly AudioFixture _fx;
    private readonly ITestOutputHelper _out;
    private readonly AudioAnalyzer _an = new();

    public AudioAnalyzerTests(AudioFixture fx, ITestOutputHelper o) { _fx = fx; _out = o; }

    private (List<FeatureItem> items, Dictionary<long, string> names) Load(params string[] keys)
    {
        var items = new List<FeatureItem>(); var names = new Dictionary<long, string>();
        long id = 1;
        foreach (var k in keys)
        {
            items.Add(MediaEnv.Extract(_an, _fx.Files[k], id).item);
            names[id] = k; id++;
        }
        return (items, names);
    }

    private List<SimilarPair> Run(List<FeatureItem> items, Dictionary<long, string> names)
    {
        var pairs = _an.Match(items, MediaEnv.Ctx(), CancellationToken.None).ToList();
        foreach (var p in pairs) _out.WriteLine($"{names[p.A]} ~ {names[p.B]}  score={p.Score:F3} {p.Relation}");
        return pairs;
    }

    [Fact]
    public void Supports_AudioExtensionsOnly()
    {
        Assert.True(_an.Supports(".mp3")); Assert.True(_an.Supports(".flac")); Assert.True(_an.Supports(".opus"));
        Assert.False(_an.Supports(".mp4")); Assert.False(_an.Supports(".txt"));
        Assert.Equal("audio", _an.Kind); Assert.Equal(FileCategory.Audio, _an.Category);
    }

    [SkippableFact]
    public void Extract_MetaAndBlobSize()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var (res, _) = MediaEnv.Extract(_an, _fx.Files["0|mp3"], 1);
        Assert.InRange(res.Meta.DurationMs!.Value, 29000, 31500);
        Assert.StartsWith("mp3", res.Meta.Format); Assert.Contains("kbps", res.Meta.Format);
        Assert.Equal("Tester - Song 0", res.Meta.Info);
        Assert.InRange(res.Data.Length, 2000, 8000);
        var f = AudioFeatures.Decode(res.Data)!;
        Assert.True(f.ValidCount > 500);
        Assert.NotEqual(0u, f.TagHash);
        var (wav, _) = MediaEnv.Extract(_an, _fx.Files["0|wav"], 2);
        Assert.Null(wav.Meta.Info);
        Assert.Equal(0u, AudioFeatures.Decode(wav.Data)!.TagHash);
    }

    [SkippableFact]
    public void Match_SameSignalAsWavMp3FlacOggAac_AllPairsFound()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var variants = new[] { "wav", "mp3", "mp3lo", "flac", "ogg", "aac" };
        var (items, names) = Load(variants.Select(v => "0|" + v).ToArray());
        var pairs = Run(items, names);
        Assert.Equal(variants.Length * (variants.Length - 1) / 2, pairs.Count);
        Assert.All(pairs, p => Assert.InRange(p.Score!.Value, 0.80, 1.0));
        string Rel(string a, string b) => pairs.Single(p => (names[p.A], names[p.B]) is var t && (t == ("0|" + a, "0|" + b) || t == ("0|" + b, "0|" + a))).Relation;
        Assert.Equal("Re-encoded", Rel("wav", "flac"));
        Assert.Equal("Different quality", Rel("wav", "mp3"));
        Assert.Equal("Different quality", Rel("flac", "ogg"));
    }

    [SkippableFact]
    public void Match_GainChange_Matched()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var (items, names) = Load("1|wav", "1|quiet", "1|loud_mp3");
        var pairs = Run(items, names);
        Assert.Equal(3, pairs.Count);
        var wq = pairs.Single(p => names[p.A] == "1|wav" && names[p.B] == "1|quiet");
        Assert.True(wq.Score > 0.98); Assert.Equal("Re-encoded", wq.Relation);   // same tags, gain only
    }

    [SkippableFact]
    public void Match_TwelveUnrelatedSongs_NoPair_WithWideMargin()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var (items, names) = Load(Enumerable.Range(0, AudioFixture.Songs).Select(s => $"{s}|wav").ToArray());
        // Margin: even at an absurdly permissive threshold (60 % bit agreement, chance level is 50 %) nothing may match.
        var loose = new SimilaritySettings { AudioMinSimilarity = 0.60 };
        var pairs = _an.Match(items, MediaEnv.Ctx(loose), CancellationToken.None);
        Assert.Empty(pairs);
        Assert.Empty(_an.Match(items, MediaEnv.Ctx(), CancellationToken.None));
    }

    [SkippableFact]
    public void Match_SameAudioDifferentTags_LabelledMetadata()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var (items, names) = Load("2|mp3", "2|retag");
        Assert.NotEqual(AudioFeatures.Decode(items[0].Data)!.TagHash, AudioFeatures.Decode(items[1].Data)!.TagHash);
        var pairs = Run(items, names);
        var p = Assert.Single(pairs);
        Assert.Equal("Same audio, different metadata", p.Relation);
        Assert.True(p.Score > 0.99);
    }

    [SkippableFact]
    public void Match_PrefixCutAndShiftedStart_LabelledTrimmed()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var (items, names) = Load("0|wav", "0|first15", "0|from6", "5|wav");
        var pairs = Run(items, names);
        Assert.Equal(3, pairs.Count);   // 0|wav~first15, 0|wav~from6, first15~from6 (overlap 9 s)
        Assert.All(pairs, p => Assert.Equal("Trimmed", p.Relation));
        Assert.DoesNotContain(pairs, p => names[p.A] == "5|wav" || names[p.B] == "5|wav");
    }

    [SkippableFact]
    public void Match_SkipsIdenticalSha256()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var (items, _) = Load("0|wav", "0|flac");
        var same = items.Select(i => new FeatureItem(i.FileId, new FileRecord { Id = i.FileId, Path = i.File.Path, Sha256 = "AA" }, i.Data)).ToList();
        Assert.Empty(_an.Match(same, MediaEnv.Ctx(), CancellationToken.None));
    }

    [SkippableFact]
    public void Extract_BadInputs_ReturnNullWithoutThrowingOrHanging()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var dir = MediaEnv.NewTempDir("audbad");
        try
        {
            var zero = Path.Combine(dir, "zero.mp3"); File.WriteAllBytes(zero, Array.Empty<byte>());
            var text = Path.Combine(dir, "text.mp3"); File.WriteAllText(text, new string('x', 5000));
            var junk = Path.Combine(dir, "junk.flac"); var rnd = new byte[100_000]; new Random(1).NextBytes(rnd); File.WriteAllBytes(junk, rnd);
            var missing = Path.Combine(dir, "missing.wav");
            var silent = Path.Combine(dir, "silent.wav"); Synth.WriteWav(silent, new short[44100 * 5]);
            var truncated = Path.Combine(dir, "cut.mp3"); File.WriteAllBytes(truncated, File.ReadAllBytes(_fx.Files["0|mp3"]).Take(40).ToArray());
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var p in new[] { zero, text, junk, missing, silent, truncated })
                Assert.Null(_an.Extract(MediaEnv.Input(p, 1), CancellationToken.None));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(40), "took " + sw.Elapsed);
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
            Assert.Null(_an.Extract(MediaEnv.Input(f, 1), @"C:\definitely\not\here\ffmpeg.exe", @"C:\definitely\not\here\ffprobe.exe", CancellationToken.None));
        }
        finally { File.Delete(f); }
    }

    [SkippableFact]
    public void Extract_HonoursCancellation()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => _an.Extract(MediaEnv.Input(_fx.Files["0|wav"], 1), cts.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => _an.Match(new[] { MediaEnv.Extract(_an, _fx.Files["0|wav"], 1).item, MediaEnv.Extract(_an, _fx.Files["0|mp3"], 2).item }, MediaEnv.Ctx(), cts.Token));
    }
}
