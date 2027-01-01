using System.Diagnostics;
using System.Text;

namespace DupScout.Core.Analysis.Media;

/// <summary>Outcome of one external tool run. Started=false means the binary could not be launched at all.</summary>
public sealed record RunResult(bool Started, int ExitCode, byte[] Stdout, bool TimedOut, bool Truncated, string Stderr)
{
    public bool Ok => Started && !TimedOut && ExitCode == 0;
    public static readonly RunResult NotStarted = new(false, -1, Array.Empty<byte>(), false, false, "");
}

/// <summary>
/// Minimal ffmpeg/ffprobe process wrapper: argument list (no shell), hidden window, stdout captured as bytes with a hard cap
/// (process is killed once the cap is hit), stderr drained (and truncated), kill on timeout / cancellation, and a wait on the
/// global external-process gate around the whole run.
/// </summary>
public static class FfmpegRunner
{
    private const int StderrCap = 8192;

    /// <summary>Multiplier for every ffmpeg/ffprobe wall-clock limit. ffmpeg runs at below-normal priority, so on a saturated CPU it can be starved for
    /// longer than a fixed limit and be killed (measured: 24 busy processes on 20 threads made every decode time out). Production uses 1; the test
    /// suite raises it because it runs next to builds and other tests.</summary>
    public static double TimeoutScale { get; set; } = 1.0;

    public static RunResult Run(string? exe, IEnumerable<string> args, int maxStdoutBytes, TimeSpan timeout,
        SemaphoreSlim? gate, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(exe)) return RunResult.NotStarted;
        timeout = TimeSpan.FromTicks((long)(timeout.Ticks * Math.Max(1.0, TimeoutScale)));
        ct.ThrowIfCancellationRequested();
        if (gate != null) gate.Wait(ct);
        try { return RunCore(exe, args, maxStdoutBytes, timeout, ct); }
        finally { gate?.Release(); }
    }

    private static RunResult RunCore(string exe, IEnumerable<string> args, int cap, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        Process? p;
        try { p = Process.Start(psi); }
        catch (Exception) { return RunResult.NotStarted; }   // missing binary, access denied, bad path...
        if (p == null) return RunResult.NotStarted;

        using (p)
        {
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* best effort */ }
            try { p.StandardInput.Close(); } catch { }

            bool truncated = false;
            var ms = new MemoryStream(Math.Min(cap, 1 << 16));
            var outTask = Task.Run(() =>
            {
                var buf = new byte[1 << 16];
                var s = p.StandardOutput.BaseStream;
                try
                {
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        int room = cap - (int)ms.Length;
                        if (n > room) { ms.Write(buf, 0, Math.Max(0, room)); truncated = true; Kill(p); break; }
                        ms.Write(buf, 0, n);
                    }
                }
                catch { /* pipe closed by kill */ }
            });
            var err = new StringBuilder();
            var errTask = Task.Run(() =>
            {
                var buf = new char[2048];
                try
                {
                    int n;
                    while ((n = p.StandardError.Read(buf, 0, buf.Length)) > 0)
                        if (err.Length < StderrCap) err.Append(buf, 0, Math.Min(n, StderrCap - err.Length));
                }
                catch { }
            });

            bool timedOut = false;
            using (ct.Register(() => Kill(p)))
            {
                if (!p.WaitForExit(timeout)) { timedOut = true; Kill(p); }
                try { p.WaitForExit(); } catch { }
                Task.WaitAll(new[] { outTask, errTask }, 5000);
            }
            ct.ThrowIfCancellationRequested();

            int code = -1;
            try { code = p.ExitCode; } catch { }
            return new RunResult(true, code, ms.ToArray(), timedOut, truncated, err.ToString());
        }
    }

    private static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* already gone */ }
    }
}
