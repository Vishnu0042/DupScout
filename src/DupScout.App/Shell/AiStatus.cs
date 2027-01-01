using DupScout.Core.Ai;
using DupScout.Core.Models;
using CoreHw = DupScout.Core.Hardware.HardwareInfo;

namespace DupScout.App.Shell;

/// <summary>Read-only snapshot of the optional AI features, built only from existing services (settings, model store, hardware probe).</summary>
public sealed record AiStatusInfo(int Installed, int Total, string DeviceMode, string DeviceText, string GpuName, long VramBytes, string Headline, string Detail)
{
    public bool AnyInstalled => Installed > 0;
}

public static class AiStatus
{
    public static AiStatusInfo Get()
    {
        var svc = AppState.Services;
        int installed = 0, total = ModelCatalog.All.Count;
        try { foreach (var m in ModelCatalog.All) if (svc.Models.State(m.Id).Installed) installed++; } catch { }

        string mode = svc.Settings.AiDevice ?? "Auto";
        var dev = DupScout.Core.AppServices.DeviceFromSettings(svc.Settings);
        var sel = GpuSelector.Resolve(dev);
        var chosen = sel.Adapter;
        // what is really running is read from the loaded models, never from the setting
        var live = svc.Photos.EngineStatuses().Where(e => !e.CpuByDesign).ToList();
        bool verifiedGpu = live.Count > 0 && live.All(e => e.OnGpu && e.Binding == BindingState.Verified);
        string device = verifiedGpu ? "GPU" : live.Count > 0 && live.Any(e => !e.OnGpu) ? "CPU" : "idle";
        string deviceText = dev.Mode == GpuMode.Off ? "CPU only (your choice)"
            : sel.Adapter == null ? (dev.IsDedicated ? "Dedicated GPU unavailable: " + sel.Error : "CPU (no usable graphics card found)")
            : verifiedGpu ? $"GPU: {sel.Adapter.Name} (verified)"
            : live.Count > 0 ? $"CPU (a model fell back; selected {sel.Adapter.Name})"
            : $"{(dev.IsDedicated ? "Dedicated GPU" : "GPU")}: {sel.Adapter.Name} selected (verified when a model runs)";
        string headline = installed == 0 ? "No AI models installed" : installed == total ? "All AI models installed" : $"{installed} of {total} AI models installed";
        string detail = installed == 0
            ? "Optional. DupScout finds exact and edited copies without any model."
            : dev.Mode == GpuMode.Off ? "Models run on this PC, on the CPU, as you chose." : $"Models run on this PC. Settings > AI and graphics shows what each model really ran on.";
        return new AiStatusInfo(installed, total, mode, deviceText, chosen?.Name ?? "", chosen?.DedicatedVramBytes ?? 0, headline, detail);
    }
}
