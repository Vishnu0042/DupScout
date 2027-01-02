using System.Text.Json;
using DupScout.Core.Models;

namespace DupScout.Core.Infrastructure;

public sealed class ScheduledScan
{
    public string Name { get; set; } = "Scheduled scan";
    public bool Enabled { get; set; } = true;
    public int EveryHours { get; set; } = 24;
    public DateTime? LastRunUtc { get; set; }
    public ScanOptions Options { get; set; } = new();
}

public sealed class AppSettings
{
    public string Theme { get; set; } = "System";                // System | Light | Dark
    public string? QuarantineRoot { get; set; }                  // default: %USERPROFILE%\DuplicateReview
    public string? ToolsDir { get; set; }                        // folder holding ffmpeg.exe / ffprobe.exe (optional)
    public string? OnnxModelPath { get; set; }                   // optional user-imported image-embedding model (.onnx)
    public ScanOptions LastScan { get; set; } = new();
    public List<ScheduledScan> Schedules { get; set; } = new();
    public bool HasSeenWelcome { get; set; }

    // ---- Photo Intelligence (all optional, all local) ----
    public string AiDevice { get; set; } = "Auto";               // Auto | Cpu | Dedicated   (4.0.0 wrote "Gpu" + an adapter ordinal; see Load)
    public string? AiAdapterId { get; set; }                     // stable id of the card for Dedicated (PCI vendor:device:subsystem); null = the best discrete card
    public int AiAdapterIndex { get; set; }                      // LEGACY (4.0.0): a DXGI ordinal. Ordinals change between launches on hybrid-graphics laptops, so it is no longer used; kept so old files still load.
    public bool PeopleFeaturesEnabled { get; set; }              // face boxes and person labels exist only after the user turns this on
    public List<string> PhotoFolders { get; set; } = new();      // folders last indexed for Photo Intelligence
    public List<string> FormerReviewFolders { get; set; } = new(); // review folders chosen before: files held there can still be put back

    public string EffectiveQuarantineRoot => string.IsNullOrWhiteSpace(QuarantineRoot)
        ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DuplicateReview")
        : QuarantineRoot;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load(string? path = null)
    {
        path ??= AppPaths.SettingsPath;
        try { if (File.Exists(path)) return Migrate(JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new()); }
        catch { /* corrupt settings => defaults; never block startup */ }
        return new AppSettings();
    }

    /// <summary>4.0.0 saved "Gpu" with a DXGI ordinal that pointed at a different card in a later launch (the Intel GPU got the work although NVIDIA was chosen). The ordinal is discarded: "Gpu" becomes Dedicated GPU only with the best discrete card.</summary>
    public static AppSettings Migrate(AppSettings s)
    {
        if (string.Equals(s.AiDevice, "Gpu", StringComparison.OrdinalIgnoreCase)) { s.AiDevice = "Dedicated"; s.AiAdapterId = null; s.AiAdapterIndex = 0; }
        return s;
    }

    public void Save(string? path = null)
    {
        path ??= AppPaths.SettingsPath;
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
