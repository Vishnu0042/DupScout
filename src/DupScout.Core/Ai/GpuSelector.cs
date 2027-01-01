using DupScout.Core.Hardware;
using DupScout.Core.Models;

namespace DupScout.Core.Ai;

/// <summary>Raised instead of silently continuing on another device when "Dedicated GPU only" cannot be honoured. The message says what to do.</summary>
public sealed class GpuUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Result of resolving a user choice to a physical adapter in the CURRENT process (ordinals are re-read every time; they are not stable).</summary>
public sealed record GpuSelection(GpuAdapter? Adapter, string? Error);

public static class GpuSelector
{
    /// <summary>
    /// Automatic: the discrete card with the most video memory, else the best other hardware adapter, else none (CPU).
    /// Dedicated GPU only (<see cref="AiDevice.Strict"/>): the card with the saved stable id (re-ordering of adapters does not matter), or, when none is saved, the best
    /// discrete card; never an integrated GPU, never "whatever is first"; an error (no silent substitute) when it is missing.
    /// Legacy (<see cref="GpuMode.Manual"/> without id/strict): the DXGI ordinal, kept for tests and old callers.
    /// </summary>
    public static GpuSelection Resolve(AiDevice d, IReadOnlyList<GpuAdapter>? gpus = null)
    {
        gpus ??= HardwareInfo.GetGpus(refresh: true);
        var hw = gpus.Where(g => !g.IsSoftware && g.Index >= 0).ToList();
        if (d.Mode == GpuMode.Off) return new(null, null);
        if (d.Mode == GpuMode.Auto) return new(Best(hw), null);
        if (d.AdapterId == null && !d.Strict) return new(hw.FirstOrDefault(g => g.Index == d.AdapterIndex), null);
        if (d.AdapterId != null)
        {
            var hit = hw.FirstOrDefault(g => string.Equals(g.StableId, d.AdapterId, StringComparison.OrdinalIgnoreCase))
                      ?? hw.FirstOrDefault(g => g.StableId.Length >= 9 && d.AdapterId.Length >= 9 && string.Equals(g.StableId[..9], d.AdapterId[..9], StringComparison.OrdinalIgnoreCase));   // same vendor + device, other board variant
            return hit != null ? new(hit, null)
                : new(null, $"The graphics card you selected ({d.AdapterId}) is not available right now (found: {Names(hw)}). Choose another card in Settings, or switch to Automatic.");
        }
        var discrete = hw.Where(g => g.IsDiscrete).OrderByDescending(g => g.DedicatedVramBytes).FirstOrDefault();
        return discrete != null ? new(discrete, null)
            : new(null, $"No dedicated graphics card was found on this computer (found: {Names(hw)}). Dedicated GPU only needs a card with its own video memory, such as an NVIDIA GeForce or AMD Radeon. Choose Automatic or CPU only in Settings.");
    }

    public static GpuAdapter? Best(IReadOnlyList<GpuAdapter> hw) =>
        hw.OrderByDescending(g => g.IsDiscrete).ThenByDescending(g => g.DedicatedVramBytes).ThenBy(g => g.Index).FirstOrDefault();

    private static string Names(IReadOnlyList<GpuAdapter> hw) => hw.Count == 0 ? "none" : string.Join(", ", hw.Select(g => g.Name));
}
