using DupScout.Core.Ai;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Ai;

/// <summary>Stopping an analysis keeps what was finished and the next run continues with the rest. Skips itself when the model or samples are absent.</summary>
[Collection("EmbeddingConfig")]
public class PhotoIndexCancelTests : IDisposable
{
    private readonly TestEnv _e = new(); private readonly string _models = Path.Combine(Path.GetTempPath(), "dupscout-pic-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { _e.Dispose(); try { Directory.Delete(_models, true); } catch { } }

    private sealed class Probe(Action<IndexProgress> f) : IProgress<IndexProgress> { public void Report(IndexProgress v) => f(v); }

    [SkippableFact]
    public async Task Cancelled_run_keeps_finished_photos_and_the_next_run_resumes()
    {
        Skip.IfNot(AiTestData.HasModel("dinov2-small") && Directory.Exists(AiTestData.Sources), "model or samples not available");
        var store = AiTestData.InstallInto(_models, "dinov2-small");
        var roots = new[] { "lighthouse", "windmill", "tabby-cat", "snowy-mountains" }.Select(s => Path.Combine(AiTestData.Sources, "commons-similar-looking", s)).Where(Directory.Exists).ToList();
        Skip.If(roots.Count < 2, "sample folders missing");
        using var pi = new PhotoIntelligence(_e.Store, store, NullLog.Instance, new ToolLocator(null)) { Device = AiDevice.Cpu };
        var perf = new PerformanceSettings { Mode = PerformanceMode.Custom, Threads = 2 };
        var what = new IndexOptions(Similar: true, Text: false, Objects: false, Faces: false);

        using var cts = new CancellationTokenSource(); int total = 0; var steps = new List<(int Step, int Steps, int Total)>();
        var probe = new Probe(p => { if (p.Stage == "Similar photos") { total = p.Total; steps.Add((p.Step, p.Steps, p.Total)); if (p.Done >= 6) cts.Cancel(); } });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pi.IndexAsync(roots, what, perf, probe, cts.Token));
        Skip.If(total < 12, "not enough photos in the samples");
        Assert.All(steps, s => { Assert.Equal(1, s.Step); Assert.Equal(1, s.Steps); Assert.Equal(total, s.Total); });      // every report knows the size of the step, so a progress bar can be exact
        int saved = _e.Store.FeatureCount(AiKinds.Dino);
        Assert.InRange(saved, 6, total - 1);                                                                                // what was finished is saved even though the run was cancelled

        var second = await pi.IndexAsync(roots, what, perf, null, CancellationToken.None);
        Assert.Equal(saved, second.FromCache); Assert.Equal(total - saved, second.NewlyAnalysed);                           // resumed: nothing is done twice
        Assert.Equal(total, _e.Store.FeatureCount(AiKinds.Dino));
    }
}
