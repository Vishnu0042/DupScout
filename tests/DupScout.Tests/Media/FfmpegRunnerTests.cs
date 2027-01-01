using System.Diagnostics;
using DupScout.Core.Analysis.Media;

namespace DupScout.Tests.Media;

public class FfmpegRunnerTests
{
    [Fact]
    public void MissingBinary_ReportsNotStarted_NoThrow()
    {
        var r = FfmpegRunner.Run(@"C:\definitely\not\here\ffmpeg.exe", new[] { "-version" }, 1024, TimeSpan.FromSeconds(5), null, CancellationToken.None);
        Assert.False(r.Started); Assert.False(r.Ok);
        Assert.False(FfmpegRunner.Run(null, new[] { "-version" }, 1024, TimeSpan.FromSeconds(5), null, CancellationToken.None).Started);
        Assert.False(FfmpegRunner.Run("", new[] { "-version" }, 1024, TimeSpan.FromSeconds(5), null, CancellationToken.None).Started);
    }

    [Fact]
    public void ToolLocator_PointingAtEmptyDir_StillBehavesWithoutTools()
    {
        // ToolLocator also scans PATH, so tools may legitimately be found here; either way the analyzers must cope.
        var empty = MediaEnv.NewTempDir("emptytools");
        try
        {
            var tl = new DupScout.Core.Infrastructure.ToolLocator(empty);
            var f = Path.Combine(empty, "x.mp4"); File.WriteAllBytes(f, new byte[] { 1, 2, 3 });
            var input = new DupScout.Core.Analysis.AnalysisInput
            {
                File = MediaEnv.Record(f, 1), Tools = tl, Log = DupScout.Core.Infrastructure.NullLog.Instance,
                Limits = new DupScout.Core.Models.PerformanceSettings().Resolve(), ExternalProcessGate = new SemaphoreSlim(1),
            };
            Assert.Null(new VideoAnalyzer().Extract(input, CancellationToken.None));   // garbage file or no tools: null either way
            Assert.Null(new AudioAnalyzer().Extract(input, CancellationToken.None));
        }
        finally { Directory.Delete(empty, true); }
    }

    [SkippableFact]
    public void StdoutCap_TruncatesAndKillsProcess()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var sw = Stopwatch.StartNew();
        var r = FfmpegRunner.Run(MediaEnv.Tools.Ffmpeg, new[] { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "sine=d=600", "-f", "s16le", "pipe:1" },
            4096, TimeSpan.FromSeconds(30), null, CancellationToken.None);
        Assert.True(r.Started); Assert.True(r.Truncated);
        Assert.Equal(4096, r.Stdout.Length);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15 * FfmpegRunner.TimeoutScale), "took " + sw.Elapsed);
    }

    [SkippableFact]
    public void Timeout_KillsProcess()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var sw = Stopwatch.StartNew();
        // -re paces output in real time, so this would run 300 s without the kill.
        var r = FfmpegRunner.Run(MediaEnv.Tools.Ffmpeg, new[] { "-nostdin", "-v", "error", "-re", "-f", "lavfi", "-i", "sine=d=300", "-f", "null", "-" },
            1024, TimeSpan.FromMilliseconds(800), null, CancellationToken.None);
        Assert.True(r.Started); Assert.True(r.TimedOut); Assert.False(r.Ok);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "took " + sw.Elapsed);
    }

    [SkippableFact]
    public void Cancellation_KillsProcessAndThrows()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        var sw = Stopwatch.StartNew();
        Assert.ThrowsAny<OperationCanceledException>(() => FfmpegRunner.Run(MediaEnv.Tools.Ffmpeg,
            new[] { "-nostdin", "-v", "error", "-re", "-f", "lavfi", "-i", "sine=d=300", "-f", "null", "-" }, 1024, TimeSpan.FromMinutes(5), null, cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "took " + sw.Elapsed);
    }

    [SkippableFact]
    public void Gate_IsWaitedOnAndReleased()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var gate = new SemaphoreSlim(0);
        var task = Task.Run(() => FfmpegRunner.Run(MediaEnv.Tools.Ffmpeg, new[] { "-version" }, 1 << 16, TimeSpan.FromSeconds(10), gate, CancellationToken.None));
        Assert.False(task.Wait(600));            // blocked on the gate
        gate.Release();
        Assert.True(task.Wait((int)(10000 * FfmpegRunner.TimeoutScale)));   // scaled: ffmpeg is below-normal priority and can be starved on a busy CPU
        Assert.True(task.Result.Ok);
        Assert.Equal(1, gate.CurrentCount);       // released after the run
        using var cts = new CancellationTokenSource(300);
        var blocked = new SemaphoreSlim(0);
        Assert.ThrowsAny<OperationCanceledException>(() => FfmpegRunner.Run(MediaEnv.Tools.Ffmpeg, new[] { "-version" }, 1 << 16, TimeSpan.FromSeconds(10), blocked, cts.Token));
    }

    [SkippableFact]
    public void ArgumentsArePassedWithoutShellInterpretation()
    {
        Skip.IfNot(MediaEnv.ToolsPresent);
        var dir = MediaEnv.NewTempDir("weird");
        try
        {
            // spaces, ampersand, unicode and quotes in the path must survive
            var name = Path.Combine(dir, "my song & \u00e9\u00e8 \u65e5\u672c 'x'.wav");
            Synth.WriteWav(name, Synth.Song(3, 5));
            var res = new AudioAnalyzer().Extract(MediaEnv.Input(name, 1), CancellationToken.None);
            Assert.NotNull(res);
        }
        finally { Directory.Delete(dir, true); }
    }
}
