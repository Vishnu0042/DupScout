using System.Runtime.InteropServices;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Scanning;

namespace DupScout.Accuracy;

/// <summary>iomicro --file F : bytes this process reads for each step the scan does on one picture (header, decode at the analysis size, quick fingerprint).</summary>
public static class IoMicro
{
    [StructLayout(LayoutKind.Sequential)] struct Io { public ulong R, W, O, RB, WB, OB; }
    [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(IntPtr p, out Io c);
    static (ulong Ops, ulong Bytes) Now() { GetProcessIoCounters(System.Diagnostics.Process.GetCurrentProcess().Handle, out var c); return (c.R, c.RB); }
    public static int Run(string[] a)
    {
        var f = Cli.Opt(a, "--file")!; long len = new FileInfo(f).Length;
        void M(string name, Action act) { act(); var b = Now(); act(); var e = Now(); Console.WriteLine($"{name}: {e.Bytes - b.Bytes:N0} bytes in {e.Ops - b.Ops} reads ({(e.Bytes - b.Bytes) / (double)len:F2} x file of {len:N0})"); }
        M("WicDecoder.ReadHeader", () => WicDecoder.ReadHeader(f));
        M("WicDecoder.Load at 64-128 px (analysis)", () => WicDecoder.Load(f, h => (Math.Clamp(h.Width, 64, 128), Math.Clamp(h.Height, 64, 128)), out _));
        M("Hasher.QuickHash", () => Hasher.QuickHash(f, len));
        M("GeometricVerifier.Extract (640 px)", () => GeometricVerifier.Extract(f)?.Dispose());
        M("ImageAnalyzer.Extract (whole analysis step)", () => new ImageAnalyzer().Extract(new DupScout.Core.Analysis.AnalysisInput { File = new DupScout.Core.Models.FileRecord { Path = f, Size = len, Extension = Path.GetExtension(f).ToLowerInvariant() }, Tools = new DupScout.Core.Infrastructure.ToolLocator(), Log = DupScout.Core.Infrastructure.NullLog.Instance, Limits = new DupScout.Core.Models.PerformanceSettings().Resolve(), ExternalProcessGate = new SemaphoreSlim(1) }, CancellationToken.None));
        return 0;
    }
}
