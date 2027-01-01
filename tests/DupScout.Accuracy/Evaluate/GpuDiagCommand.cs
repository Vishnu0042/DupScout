using DupScout.Core.Ai;
using DupScout.Core.Hardware;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Accuracy;

/// <summary>
/// gpudiag                      : which physical GPU does DirectML device id N use (video memory of this process per adapter)?
/// gpudiag --full [--mode dedicated|auto|cpu] [--adapter 10DE:28E1:...] [--models dir] : the per-model GPU test the Settings page runs.
/// </summary>
public static class GpuDiagCommand
{
    public static int Run(string[] a)
    {
        if (Cli.Flag(a, "--full")) return Full(a);
        var model = Cli.Opt(a, "--model") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DupScout", "models", "dinov2-small", "model.onnx");
        foreach (var l in GpuDiagnostics.ProbeOrdinals(model)) Console.WriteLine(l);
        return 0;
    }

    private static int Full(string[] a)
    {
        var mode = (Cli.Opt(a, "--mode") ?? "dedicated").ToLowerInvariant();
        var dev = mode switch { "cpu" => AiDevice.Cpu, "auto" => AiDevice.Auto, _ => AiDevice.Dedicated(Cli.Opt(a, "--adapter")) };
        var store = new ModelStore(Cli.Opt(a, "--models") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DupScout", "models"));
        var r = GpuTest.Run(store, dev, NullLog.Instance, Console.WriteLine);
        Console.WriteLine($"mode: {r.Mode}; selected: {r.SelectedAdapter ?? "none"} ({r.SelectedAdapterId}, {r.SelectedVramMb} MB); backend: {r.Backend}; error: {r.ModeError ?? "none"}; driver: {r.NvidiaSmi ?? "n/a"}");
        foreach (var m in r.Models)
        {
            Console.WriteLine($"* {m.Task} [{m.ModelId}]: {m.Device}; binding {m.Binding}: {m.BindingDetail}");
            Console.WriteLine($"    nodes DirectML {m.NodesGpu} / CPU {m.NodesCpu} (DirectML share of kernel time {m.GpuTimeShare:P0}); VRAM +{m.VramChosenMb} MB selected card, +{m.VramOtherMb} MB other cards; {m.MsPerRunGpu:0.0} ms/run vs CPU {m.MsPerRunCpu:0.0} ms; NVIDIA peak {m.NvidiaPeakUtilPercent:0}%");
            Console.WriteLine($"    {m.RepeatNote}");
            Console.WriteLine($"    {m.BatchNote}");
            Console.WriteLine($"    {m.CleanupNote}");
            if (m.Limitation != null) Console.WriteLine("    LIMITATION: " + m.Limitation);
            if (m.Error != null) Console.WriteLine("    ERROR: " + m.Error);
        }
        foreach (var g in r.Adapters) Console.WriteLine($"adapter #{g.Index} {g.Name} luid_0x{(g.Luid >> 32):X8}_0x{(g.Luid & 0xFFFFFFFF):X8}");
        Console.WriteLine("ALL VERIFIED: " + r.AllVerified);
        return r.AllVerified ? 0 : 1;
    }
}
