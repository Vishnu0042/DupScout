using DupScout.Core.Hardware;

namespace DupScout.Core.Ai;

/// <summary>
/// Keeps AI models from exhausting video memory: before a model is put on the GPU the guard checks how much video memory Windows still grants this
/// process; if the model would not fit it unloads the least recently used GPU model(s) first, and if it still would not fit the caller uses the CPU
/// for that model. Amounts are the measured VRAM of each model (<see cref="ModelInfo.VramMb"/>) plus a safety margin.
/// </summary>
public sealed class GpuMemoryGuard
{
    private sealed class Entry(string id, long bytes, Action unload) { public string Id = id; public long Bytes = bytes; public Action Unload = unload; public long Last; }
    private readonly List<Entry> _loaded = new();
    private readonly Func<long> _freeBytes;
    private readonly object _gate = new();
    private long _tick;
    public const double Margin = 1.25;

    /// <param name="freeBytes">Current free video memory for this process (see <see cref="ForAdapter"/>).</param>
    public GpuMemoryGuard(Func<long> freeBytes) { _freeBytes = freeBytes; }

    /// <summary>Guard for a real adapter: free = what Windows grants this process minus what it already uses; when that cannot be read, a conservative share of dedicated memory minus the registered models.</summary>
    public static GpuMemoryGuard ForAdapter(int adapterIndex, long? limitBytes = null)
    {
        GpuMemoryGuard? g = null;
        g = new GpuMemoryGuard(() =>
        {
            var vm = HardwareInfo.GetVideoMemory(adapterIndex);
            long cap = limitBytes == null ? long.MaxValue : Math.Max(0, limitBytes.Value - g!.RegisteredBytes);   // an optional ceiling (tests, or a user who wants to leave video memory to games)
            if (vm != null && vm.BudgetBytes > 0) return Math.Min(vm.FreeBytes, cap);
            var gpu = HardwareInfo.GetGpus().FirstOrDefault(x => x.Index == adapterIndex);
            return Math.Min(cap, Math.Max(0, (long)((gpu?.DedicatedVramBytes ?? 0) * 0.7) - g!.RegisteredBytes));
        });
        return g;
    }

    public long RegisteredBytes { get { lock (_gate) return _loaded.Sum(e => e.Bytes); } }
    public IReadOnlyList<string> LoadedIds { get { lock (_gate) return _loaded.Select(e => e.Id).ToList(); } }

    /// <summary>
    /// True when <paramref name="needBytes"/> (times the margin) fits, after unloading least-recently-used models if necessary; the model is then registered.
    /// False when it cannot fit even with everything else unloaded: use the CPU. Unloading happens through the callbacks given at registration.
    /// </summary>
    public bool TryReserve(string id, long needBytes, Action unload)
    {
        lock (_gate)
        {
            _loaded.RemoveAll(e => e.Id == id);
            long need = (long)(needBytes * Margin);
            while (_freeBytes() < need)
            {
                var victim = _loaded.OrderBy(e => e.Last).FirstOrDefault();
                if (victim == null) return false;
                _loaded.Remove(victim);
                try { victim.Unload(); } catch { }
            }
            _loaded.Add(new Entry(id, needBytes, unload) { Last = ++_tick });
            return true;
        }
    }

    public void Touch(string id) { lock (_gate) { var e = _loaded.FirstOrDefault(x => x.Id == id); if (e != null) e.Last = ++_tick; } }
    public void Release(string id) { lock (_gate) _loaded.RemoveAll(e => e.Id == id); }
}
