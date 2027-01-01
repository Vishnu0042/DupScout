using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DupScout.Core.Hardware;

/// <param name="Index">Ordinal as enumerated by DXGI EnumAdapters1 (this is what DirectML's device id means). **Not stable**: on hybrid-graphics laptops the order changes between launches (measured on the RTX 4050 + Intel UHD laptop: NVIDIA #0 / Intel #1 in one launch, Intel #0 / NVIDIA #1 in another), so it must never be saved; use <see cref="StableId"/>. -1 when only the registry fallback worked.</param>
/// <param name="DedicatedVramBytes">0 when unknown (integrated GPUs report a small value; shared memory is not counted).</param>
/// <param name="VendorId">PCI vendor id (0x10DE NVIDIA, 0x8086 Intel, 0x1002 AMD); 0 when unknown.</param>
/// <param name="DeviceId">PCI device id (for the RTX 4050 Laptop: 0x28E1); 0 when unknown.</param>
public sealed record GpuAdapter(int Index, string Name, string Vendor, long DedicatedVramBytes, bool IsSoftware, uint VendorId = 0, uint DeviceId = 0, uint SubSysId = 0, long Luid = 0)
{
    /// <summary>Identity that survives re-ordering and reboots: PCI vendor, device and subsystem id (for example "10DE:28E1:3D0617AA"). Empty when the ids are unknown.</summary>
    public string StableId => VendorId == 0 ? "" : $"{VendorId:X4}:{DeviceId:X4}:{SubSysId:X8}";
    /// <summary>A card with its own video memory (at least 512 MB dedicated), as opposed to an integrated GPU that shares system memory.</summary>
    public bool IsDiscrete => !IsSoftware && DedicatedVramBytes >= 512L * 1048576;
}

public sealed record CpuInfo(string Name, int LogicalCores);

/// <param name="BudgetBytes">Video memory this process may currently use (the OS shrinks it when other programs need the card).</param>
/// <param name="UsedBytes">Video memory this process currently uses.</param>
public sealed record VideoMemory(long BudgetBytes, long UsedBytes) { public long FreeBytes => Math.Max(0, BudgetBytes - UsedBytes); }

/// <summary>Best-effort local hardware facts. Every member swallows its own failures and returns a sane default.</summary>
public static class HardwareInfo
{
    private static readonly object Gate = new();
    private static IReadOnlyList<GpuAdapter>? _gpus, _override;

    /// <summary>Tests only: pretend the machine has exactly these adapters (null = the real ones).</summary>
    public static void SetGpusForTests(IReadOnlyList<GpuAdapter>? gpus) { lock (Gate) _override = gpus; }

    public static CpuInfo GetCpu()
    {
        string name = "";
        try { name = (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string ?? "").Trim(); } catch { }
        if (name.Length == 0) name = RuntimeInformation.ProcessArchitecture + " CPU";
        return new CpuInfo(name, Math.Max(1, Environment.ProcessorCount));
    }

    public static long GetTotalRamBytes()
    {
        try
        {
            var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref m)) return (long)m.ullTotalPhys;
        }
        catch { }
        try { return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; } catch { return 0; }
    }

    public static long GetAvailableRamBytes()
    {
        try { var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() }; if (GlobalMemoryStatusEx(ref m)) return (long)m.ullAvailPhys; } catch { }
        return 0;
    }

    /// <summary>Adapters in DXGI order (cached for the process; pass refresh to re-enumerate).</summary>
    public static IReadOnlyList<GpuAdapter> GetGpus(bool refresh = false)
    {
        lock (Gate)
        {
            if (_override != null) return _override;
            if (_gpus != null && !refresh) return _gpus;
            IReadOnlyList<GpuAdapter> list = Array.Empty<GpuAdapter>();
            try { list = EnumerateDxgi(); } catch { }
            if (list.Count == 0) { try { list = EnumerateRegistry(); } catch { } }
            return _gpus = list;
        }
    }

    /// <summary>Hardware adapter with the most dedicated VRAM (ties: lowest index), or null.</summary>
    public static GpuAdapter? PickBestGpu() =>
        GetGpus().Where(g => !g.IsSoftware && g.Index >= 0).OrderByDescending(g => g.IsDiscrete).ThenByDescending(g => g.DedicatedVramBytes).ThenBy(g => g.Index).FirstOrDefault();

    public static string Describe()
    {
        var cpu = GetCpu();
        var gpus = GetGpus();
        return $"{cpu.Name} ({cpu.LogicalCores} threads), {GetTotalRamBytes() / 1073741824.0:0.#} GB RAM; GPUs: " +
               (gpus.Count == 0 ? "none" : string.Join("; ", gpus.Select(g => $"#{g.Index} {g.Name} {g.DedicatedVramBytes / 1073741824.0:0.#} GB")));
    }

    /// <summary>Video memory of the adapter as Windows accounts it for THIS process: the budget the OS currently grants and what this process already uses (DXGI QueryVideoMemoryInfo, local segment). Null when unavailable.</summary>
    public static VideoMemory? GetVideoMemory(int adapterIndex)
    {
        try { return QueryVideoMemory(adapterIndex); } catch { return null; }
    }

    // ---- DXGI (raw COM vtable calls: no interop assemblies needed) ----
    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIAdapter3 = new("645967a4-1392-4310-a798-8053ce3e93fd");

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_QUERY_VIDEO_MEMORY_INFO { public ulong Budget, CurrentUsage, AvailableForReservation, CurrentReservation; }

    private static unsafe VideoMemory? QueryVideoMemory(int index)
    {
        if (index < 0 || CreateDXGIFactory1(IID_IDXGIFactory1, out var factory) < 0 || factory == IntPtr.Zero) return null;
        try
        {
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)(*(IntPtr**)factory)[12];
            IntPtr adapter;
            if (enumAdapters1(factory, (uint)index, &adapter) < 0 || adapter == IntPtr.Zero) return null;
            try
            {
                var qi = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)(*(IntPtr**)adapter)[0];
                var iid = IID_IDXGIAdapter3; IntPtr a3;
                if (qi(adapter, &iid, &a3) < 0 || a3 == IntPtr.Zero) return null;
                try
                {
                    DXGI_QUERY_VIDEO_MEMORY_INFO info;   // IDXGIAdapter3 slot 14 = QueryVideoMemoryInfo(node 0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL = 0, out info)
                    if (((delegate* unmanaged[Stdcall]<IntPtr, uint, int, DXGI_QUERY_VIDEO_MEMORY_INFO*, int>)(*(IntPtr**)a3)[14])(a3, 0, 0, &info) < 0) return null;
                    return new VideoMemory((long)info.Budget, (long)info.CurrentUsage);
                }
                finally { ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)a3)[2])(a3); }
            }
            finally { ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)adapter)[2])(adapter); }
        }
        finally { ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)factory)[2])(factory); }
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr factory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DXGI_ADAPTER_DESC1
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    private static unsafe IReadOnlyList<GpuAdapter> EnumerateDxgi()
    {
        var result = new List<GpuAdapter>();
        if (CreateDXGIFactory1(IID_IDXGIFactory1, out var factory) < 0 || factory == IntPtr.Zero) return result;
        try
        {
            // IDXGIFactory1 vtable slot 12 = EnumAdapters1; IDXGIAdapter1 slot 10 = GetDesc1; slot 2 = Release.
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)(*(IntPtr**)factory)[12];
            for (uint i = 0; i < 64; i++)
            {
                IntPtr adapter;
                if (enumAdapters1(factory, i, &adapter) < 0 || adapter == IntPtr.Zero) break;
                try
                {
                    var vt = *(IntPtr**)adapter;
                    DXGI_ADAPTER_DESC1 d;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, DXGI_ADAPTER_DESC1*, int>)vt[10])(adapter, &d) < 0) continue;
                    result.Add(new GpuAdapter((int)i, new string(d.Description).Trim('\0', ' '), VendorName(d.VendorId), (long)d.DedicatedVideoMemory, (d.Flags & 2) != 0, d.VendorId, d.DeviceId, d.SubSysId, d.AdapterLuid));
                }
                finally { ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)adapter)[2])(adapter); }
            }
        }
        finally { ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)factory)[2])(factory); }
        return result;
    }

    private static string VendorName(uint id) => id switch
    {
        0x10DE => "NVIDIA", 0x1002 or 0x1022 => "AMD", 0x8086 => "Intel", 0x1414 => "Microsoft", 0x5143 => "Qualcomm", _ => "0x" + id.ToString("X4")
    };

    private static IReadOnlyList<GpuAdapter> EnumerateRegistry()
    {
        var result = new List<GpuAdapter>();
        using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
        if (cls == null) return result;
        foreach (var sub in cls.GetSubKeyNames().Where(s => s.Length == 4 && s.All(char.IsDigit)))
        {
            try
            {
                using var k = cls.OpenSubKey(sub);
                var name = k?.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(name)) continue;
                long vram = k!.GetValue("HardwareInformation.qwMemorySize") switch { long l => l, int i => i, _ => 0 };
                var vendor = name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? "NVIDIA" : name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ? "AMD"
                    : name.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel" : "";
                result.Add(new GpuAdapter(-1, name.Trim(), vendor, vram, name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase)));
            }
            catch { }
        }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);
}
