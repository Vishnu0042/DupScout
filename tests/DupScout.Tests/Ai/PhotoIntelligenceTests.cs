using DupScout.Core.Ai;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Ai;

/// <summary>End-to-end: index public sample photos with the real optional models, then query. Skips itself when models or samples are absent.</summary>
[Collection("EmbeddingConfig")]
public class PhotoIntelligenceTests : IDisposable
{
    private readonly TestEnv _e = new(); private readonly string _models = Path.Combine(Path.GetTempPath(), "dupscout-pi-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { _e.Dispose(); try { Directory.Delete(_models, true); } catch { } }

    [SkippableFact]
    public async Task Index_then_search_describe_browse_and_reindex_from_cache()
    {
        Skip.IfNot(new[] { "dinov2-small", "siglip2-b16", "yolox-m" }.All(AiTestData.HasModel) && Directory.Exists(AiTestData.Sources), "models or samples not available");
        var store = AiTestData.InstallInto(_models, "dinov2-small", "siglip2-b16", "yolox-m");
        var roots = new[] { "lighthouse", "windmill", "tabby-cat" }.Select(s => Path.Combine(AiTestData.Sources, "commons-similar-looking", s)).Where(Directory.Exists).ToList();
        Skip.If(roots.Count < 3, "sample folders missing");
        using var pi = new PhotoIntelligence(_e.Store, store, NullLog.Instance, new ToolLocator(null)) { Device = AiDevice.Cpu };
        var perf = new PerformanceSettings { Mode = PerformanceMode.Custom, Threads = 4 };
        var what = new IndexOptions(Similar: true, Text: true, Objects: true, Faces: false);

        var first = await pi.IndexAsync(roots, what, perf, null, CancellationToken.None);
        Assert.True(first.Photos >= 12, $"{first.Photos} photos"); Assert.Equal(0, first.Failed); Assert.Equal(first.Photos * 3, first.NewlyAnalysed);
        Assert.Contains(first.Engines, x => x.StartsWith("Similar photos: CPU"));

        var cat = Directory.GetFiles(roots[2]).First(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase));
        var similar = pi.SimilarTo(cat, roots, top: 5);
        Assert.NotEmpty(similar); Assert.True(similar.Count(h => h.Path.Contains("tabby-cat")) >= 3, "the nearest photos of a cat photo are mostly cat photos");
        Assert.DoesNotContain(similar, h => h.Path == cat);

        var hits = pi.Search("a lighthouse", roots, top: 5);
        Assert.True(hits.Take(3).Any(h => h.Path.Contains("lighthouse")), "a lighthouse photo ranks in the top 3 for 'a lighthouse'");
        var cats = pi.WithObjects(new[] { "cat" }, roots);
        Assert.True(cats.Count(h => h.Path.Contains("tabby-cat")) >= 3);
        Assert.Empty(pi.PhotosWithFaces(roots));                                                  // faces were never requested: nothing about faces exists

        var second = await pi.IndexAsync(roots, what, perf, null, CancellationToken.None);
        Assert.Equal(0, second.NewlyAnalysed); Assert.Equal(first.Photos * 3, second.FromCache);   // second pass is served entirely from the cache
        var cls = pi.Classify(roots);
        Assert.NotEmpty(cls["Pets and animals"]);
    }

    [Fact]
    public async Task Missing_models_are_reported_not_fatal_and_nothing_is_created()
    {
        var store = new ModelStore(_models);
        using var pi = new PhotoIntelligence(_e.Store, store, NullLog.Instance, new ToolLocator(null)) { Device = AiDevice.Auto };
        _e.Write("a.jpg", new byte[] { 1, 2, 3 });
        var sum = await pi.IndexAsync(new[] { _e.Files }, new IndexOptions(true, true, true, true), new PerformanceSettings(), null, CancellationToken.None);
        Assert.Equal(0, sum.NewlyAnalysed); Assert.Equal(4, sum.Notes.Count(n => n.Contains("needs")));
        Assert.Empty(pi.Search("anything", new[] { _e.Files })); Assert.Empty(pi.WithObjects(new[] { "person" }, Array.Empty<string>()));
        Assert.Empty(Directory.Exists(_models) ? Directory.GetFileSystemEntries(_models) : Array.Empty<string>());
    }
}
