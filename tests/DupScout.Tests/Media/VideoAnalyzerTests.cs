using DupScout.Core.Analysis.Media;
using DupScout.Core.Models;
using Xunit.Abstractions;

namespace DupScout.Tests.Media;

[Collection("VideoMedia")]
public class VideoAnalyzerTests
{
    private readonly VideoFixture _fx;
    private readonly ITestOutputHelper _out;
    private readonly VideoAnalyzer _an = new();

    public VideoAnalyzerTests(VideoFixture fx, ITestOutputHelper o) { _fx = fx; _out = o; }

    private (List<FeatureItem> items, Dictionary<long, string> names) Load(params string[] keys)
    {
        var items = new List<FeatureItem>(); var names = new Dictionary<long, string>();
        long id = 1;
        foreach (var k in keys)
        {
            var (_, item) = MediaEnv.Extract(_an, _fx.Files[k], id);
            items.Add(item); names[id] = k; id++;
        }
        return (items, names);
    }

    [Fact]
    public void Supports_VideoExtensionsOnly()
    {
        Assert.True(_an.Supports(".mp4")); Assert.True(_an.Supports(".mkv"));
        Assert.False(_an.Supports(".mp3")); Assert.False(_an.Supports(".jpg"));
        Assert.Equal("video", _an.Kind); Assert.Equal(FileCategory.Video, _an.Category);
    }

    [SkippableFact]
    public void Extract_ProducesSmallBlobAndMeta()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var (res, _) = MediaEnv.Extract(_an, _fx.Files["testsrc2|orig"], 1);
        Assert.InRange(res.Data.Length, 50, 500);
        Assert.Equal(320, res.Meta.Width); Assert.Equal(240, res.Meta.Height);
        Assert.InRange(res.Meta.DurationMs!.Value, 11500, 12500);
        Assert.StartsWith("h264 320x240", res.Meta.Format);
        Assert.Contains("fps", res.Meta.Info);
        var f = VideoFeatures.Decode(res.Data)!;
        Assert.Equal(12, f.Frames.Length);
        Assert.True(f.UsableCount >= 10);
    }

    [SkippableFact]
    public void Match_SameSourceDifferentCodecBitrateResolution_Grouped_AndDistinctSourcesNeverMatch()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var variants = new[] { "orig", "small", "big", "lowq" };
        var keys = VideoFixture.Sources.SelectMany(s => variants.Select(v => s.name + "|" + v)).ToArray();
        var (items, names) = Load(keys);
        var pairs = _an.Match(items, MediaEnv.Ctx(), CancellationToken.None);
        foreach (var p in pairs) _out.WriteLine($"{names[p.A]} ~ {names[p.B]}  score={p.Score:F2} {p.Relation}");

        var found = pairs.ToDictionary(p => (Math.Min(p.A, p.B), Math.Max(p.A, p.B)));
        var cross = pairs.Where(p => names[p.A].Split('|')[0] != names[p.B].Split('|')[0]).ToList();
        Assert.Empty(cross);   // 10 distinct sources: no false positive

        var missing = new List<string>();
        foreach (var s in VideoFixture.Sources)
            for (int i = 0; i < variants.Length; i++)
                for (int j = i + 1; j < variants.Length; j++)
                {
                    long a = Array.IndexOf(keys, s.name + "|" + variants[i]) + 1, b = Array.IndexOf(keys, s.name + "|" + variants[j]) + 1;
                    if (!found.TryGetValue((a, b), out var p)) { missing.Add($"{names[a]} ~ {names[b]}"); continue; }
                    bool sameDims = variants[i] is "orig" or "lowq" && variants[j] is "orig" or "lowq";
                    string expect = sameDims ? "Re-encoded|Similar" : "Resized";
                    Assert.Contains(p.Relation, expect.Split('|'));
                    Assert.InRange(p.Score!.Value, 0.85, 1.0);
                }
        Assert.True(missing.Count == 0, "missed pairs: " + string.Join("; ", missing));
    }

    [SkippableFact]
    public void Match_TrimmedToFirst70Percent_BestEffort()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        // Documented behaviour: samples are spaced duration/12 apart, so a trimmed copy rarely lands on identical instants.
        // The shifted-window path still finds trims on slowly changing content; this asserts it on the smooth sources and
        // reports (without failing) the fast-changing ones, which are known limits.
        var smooth = new[] { "geqA", "geqB", "geqC", "geqD", "geqE", "mandel2", "mandel" };
        int hit = 0, total = 0;
        foreach (var name in VideoFixture.Sources.Select(s => s.name))
        {
            var (items, names) = Load(name + "|orig", name + "|trim70");
            var pairs = _an.Match(items, MediaEnv.Ctx(), CancellationToken.None);
            bool found = pairs.Count == 1 && pairs[0].Relation == "Trimmed/edited";
            _out.WriteLine($"{name}: trimmed copy {(found ? "FOUND score=" + pairs[0].Score!.Value.ToString("F2") : "not found")}");
            if (smooth.Contains(name)) { total++; if (found) hit++; }
        }
        Assert.True(hit >= total - 1, $"trim detection on smooth content {hit}/{total}");
    }
}
