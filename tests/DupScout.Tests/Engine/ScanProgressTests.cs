using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Models;
using DupScout.Tests.Images;

namespace DupScout.Tests.Engine;

/// <summary>Progress contract (4.0): phased plan, exact per-step progress, overall never 100% before the scan is finished, cancel works in every step.</summary>
public class ScanProgressTests
{
    /// <summary>Synchronous sink: Progress&lt;T&gt; posts to the thread pool and would reorder reports.</summary>
    private sealed class Sink : IProgress<ScanProgress>
    {
        public readonly List<ScanProgress> All = new(); public Action<ScanProgress>? OnReport;
        public void Report(ScanProgress p) { lock (All) All.Add(p); OnReport?.Invoke(p); }
    }

    // exact duplicates (>1 file with same size) + near-duplicate pictures, so every phase of the plan has work
    private static TestEnv MakeLibrary()
    {
        var e = new TestEnv(new IContentAnalyzer[] { new ImageAnalyzer() });
        var data = TestEnv.Bytes(1, 20_000);
        e.Write("a/x.bin", data); e.Write("b/y.bin", data); e.Write("c/z.bin", TestEnv.Bytes(2, 20_000));
        for (int i = 0; i < 6; i++)
        {
            var img = ImageFactory.Render(100 + i, 400, 300);
            ImageFactory.Save(img, Path.Combine(e.Files, $"p{i}.jpg"), 92);
            ImageFactory.Save(ImageFactory.Resize(img, 200, 150), Path.Combine(e.Files, $"p{i}_small.jpg"), 80);
        }
        return e;
    }

    [Fact]
    public async Task Overall_progress_is_monotonic_and_reaches_100_only_in_the_Done_report()
    {
        using var e = MakeLibrary();
        var sink = new Sink();
        var (summary, _) = await e.Scan(progress: sink);
        List<ScanProgress> all; lock (sink.All) all = sink.All.ToList();

        Assert.False(summary.Cancelled);
        double prev = 0;
        foreach (var p in all)
        {
            Assert.True(p.Overall >= prev - 1e-9, $"overall went backwards: {prev} -> {p.Overall} in {p.PhaseTitle}");
            prev = p.Overall;
            if (p.Stage != ScanStage.Done) Assert.True(p.Overall < 1.0, $"overall reached {p.Overall:P1} in step '{p.PhaseTitle}' ({p.Stage}) before the scan was done");
            foreach (var ph in p.Phases.Where(x => x.State == PhaseState.Active)) Assert.True(ph.Fraction < 1.0, $"active step '{ph.Title}' shows 100%");
        }
        var last = all[^1];
        Assert.Equal(ScanStage.Done, last.Stage);
        Assert.Equal(1.0, last.Overall);
        Assert.All(last.Phases, ph => Assert.NotEqual(PhaseState.Active, ph.State));
        Assert.All(last.Phases.Where(x => x.State == PhaseState.Done), ph => Assert.Equal(1.0, ph.Fraction));
    }

    [Fact]
    public async Task Plan_lists_the_real_steps_including_image_verification_and_each_step_runs_in_order()
    {
        using var e = MakeLibrary();
        var sink = new Sink();
        await e.Scan(progress: sink);
        List<ScanProgress> all; lock (sink.All) all = sink.All.ToList();

        // discovery is indeterminate and the overall bar is "unknown" until the plan exists
        var discover = all.Where(p => p.Stage == ScanStage.Enumerating).ToList();
        Assert.NotEmpty(discover);
        Assert.All(discover, p => { Assert.False(p.PhaseDeterminate); Assert.False(p.OverallKnown); });

        var finalPlan = all[^1].Phases.Select(p => p.Title).ToList();
        Assert.Contains("Finding files", finalPlan);
        Assert.Contains(finalPlan, t => t.StartsWith("Reading image"));
        Assert.Contains("Finding candidate pairs", finalPlan);
        Assert.Contains("Verifying candidate matches", finalPlan);
        Assert.Contains("Saving results", finalPlan);

        // the verification step is its own step (the 3.1 bug: 100% was shown before it began); its fraction is exercised by the larger accuracy runs
        var verify = all.Where(p => p.PhaseTitle == "Verifying candidate matches").ToList();
        Assert.NotEmpty(verify);

        // steps never run backwards: the active index only increases
        int idx = -1;
        foreach (var p in all.Where(p => p.PhaseIndex >= 0)) { Assert.True(p.PhaseIndex >= idx); idx = p.PhaseIndex; }
    }

    [Fact]
    public async Task Steps_with_no_work_are_skipped_not_faked()
    {
        using var e = new TestEnv(new IContentAnalyzer[] { new ImageAnalyzer() });
        e.Write("only.bin", TestEnv.Bytes(1, 500));
        e.Write("other.bin", TestEnv.Bytes(2, 700));          // no same-size files: no fingerprinting/hashing, no image family
        var sink = new Sink();
        await e.Scan(progress: sink);
        var last = sink.All[^1];
        Assert.Equal(PhaseState.Skipped, last.Phases.Single(p => p.Title == "Quick fingerprints").State);
        Assert.Equal(PhaseState.Skipped, last.Phases.Single(p => p.Title == "Comparing file contents").State);
        Assert.DoesNotContain(last.Phases, p => p.Title.StartsWith("Reading image"));
        Assert.Equal(1.0, last.Overall);
    }

    [Theory]
    [InlineData("Finding files")]
    [InlineData("Quick fingerprints")]
    [InlineData("Comparing file contents")]
    [InlineData("Reading images")]
    [InlineData("Finding candidate pairs")]
    [InlineData("Verifying candidate matches")]
    public async Task Cancel_works_when_requested_during_each_step(string step)
    {
        using var e = MakeLibrary();
        using var cts = new CancellationTokenSource();
        var sink = new Sink { OnReport = p => { if (p.PhaseTitle == step) cts.Cancel(); } };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (summary, _) = await e.Scan(ct: cts.Token, progress: sink);
        Assert.True(summary.Cancelled, $"scan was not cancelled when cancel was requested in step '{step}'");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"cancel in '{step}' took {sw.Elapsed}");
        Assert.Equal(ScanStage.Cancelled, sink.All[^1].Stage);
        Assert.True(sink.All[^1].Overall < 1.0);
    }
}
