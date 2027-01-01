using DupScout.Core.Hardware;
using Xunit.Abstractions;

namespace DupScout.Tests.Gpu;

public class HardwareInfoTests
{
    private readonly ITestOutputHelper _out;
    public HardwareInfoTests(ITestOutputHelper o) => _out = o;

    [Fact]
    public void Cpu_and_ram_are_reported_and_never_throw()
    {
        var cpu = HardwareInfo.GetCpu();
        Assert.False(string.IsNullOrWhiteSpace(cpu.Name));
        Assert.True(cpu.LogicalCores >= 1);
        Assert.True(HardwareInfo.GetTotalRamBytes() > 256L * 1024 * 1024);
        _out.WriteLine(HardwareInfo.Describe());
    }

    [Fact]
    public void Gpu_enumeration_never_throws_and_is_consistent()
    {
        var gpus = HardwareInfo.GetGpus(refresh: true);
        foreach (var g in gpus) _out.WriteLine($"#{g.Index} {g.Vendor} '{g.Name}' vram={g.DedicatedVramBytes / 1048576} MB software={g.IsSoftware}");
        Assert.All(gpus, g => Assert.False(string.IsNullOrWhiteSpace(g.Name)));
        Assert.Equal(gpus.Select(g => g.Name), HardwareInfo.GetGpus().Select(g => g.Name));
        var best = HardwareInfo.PickBestGpu();
        if (best != null) Assert.Contains(best, gpus);
        if (gpus.Any(g => !g.IsSoftware && g.Index >= 0)) Assert.NotNull(best);
        for (int i = 0; i < gpus.Count; i++) Assert.True(gpus[i].Index == i || gpus[i].Index == -1);   // DXGI ordinals are the DirectML device ids
    }
}
