using Microsoft.Win32;

namespace DupScout.App.Services;

/// <summary>Lightweight, offline hardware detection (registry + runtime only, no WMI).</summary>
public sealed record HardwareSummary(string CpuName, int LogicalCores, long TotalRamBytes, IReadOnlyList<string> GpuAdapters);

public static class HardwareInfo
{
    private static HardwareSummary? _cached;
    public static HardwareSummary Get() => _cached ??= Detect();

    private static HardwareSummary Detect()
    {
        string cpu = "Unknown processor";
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (k?.GetValue("ProcessorNameString") is string s && s.Trim().Length > 0) cpu = string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
        catch { }
        long ram = 0;
        try { ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; } catch { }
        return new HardwareSummary(cpu, Environment.ProcessorCount, ram, DetectGpus());
    }

    private static List<string> DetectGpus()
    {
        var list = new List<string>();
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls != null)
            {
                foreach (var name in cls.GetSubKeyNames().OrderBy(n => n))
                {
                    if (name.Length != 4 || !name.All(char.IsDigit)) continue;
                    try
                    {
                        using var k = cls.OpenSubKey(name);
                        if (k?.GetValue("DriverDesc") is string d && d.Trim().Length > 0 && !list.Contains(d.Trim())) list.Add(d.Trim());
                    }
                    catch { /* some adapter keys are not readable without admin */ }
                }
            }
        }
        catch { }
        return list;
    }
}
