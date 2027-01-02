using DupScout.Core.Infrastructure;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;

namespace DupScout.Core;

/// <summary>Composition root: one instance per process (the UI) or per test.</summary>
public sealed class AppServices : IDisposable
{
    public ILog Log { get; }
    public AppSettings Settings { get; }
    public Database Database { get; }
    public Store Store { get; }
    public ToolLocator Tools { get; }
    public ScanEngine Engine { get; }
    public Search.ReferenceSearchService ReferenceSearch { get; }
    public QuarantineService Quarantine { get; private set; }
    public Ai.ModelStore Models { get; }
    public Triage.TriageStore Triage { get; }
    public Ai.PhotoIntelligence Photos { get; }

    public AppServices(string? dataDir = null, AppSettings? settings = null, ILog? log = null)
    {
        if (dataDir != null) { _dataDirSet = dataDir; _dataDirBefore = Environment.GetEnvironmentVariable("DUPSCOUT_DATA"); Environment.SetEnvironmentVariable("DUPSCOUT_DATA", dataDir); }
        Log = log ?? new FileLog();
        Settings = settings ?? AppSettings.Load();
        Database = new Database(AppPaths.DbPath, Log);
        Store = new Store(Database);
        Triage = new Triage.TriageStore(Database);
        Tools = new ToolLocator(Settings.ToolsDir);
        Engine = new ScanEngine(Store, Log, Tools);
        ReferenceSearch = new Search.ReferenceSearchService(Store, Log, Tools);
        Quarantine = new QuarantineService(Store, Settings.EffectiveQuarantineRoot, Log, Settings.FormerReviewFolders);
        Models = new Ai.ModelStore(AppPaths.ModelDir);
        Photos = new Ai.PhotoIntelligence(Store, Models, Log, Tools) { Device = DeviceFromSettings(Settings) };
        // 5.1: abandoned half-downloads do not live forever; results of a model that is no longer the installed one are dropped (never mixed); damaged-looking models are logged
        try
        {
            Models.CleanStale(TimeSpan.FromDays(14));
            FileLog.PruneOld(AppPaths.LogDir, 30);
            foreach (var c in Photos.ReconcileModels()) Log.Info("Model results dropped: " + c.Reason);
            foreach (var (id, problem) in Models.QuickCheckAll()) Log.Warn($"Model {id}: {problem}");
        }
        catch (Exception ex) { Log.Warn("Model housekeeping failed: " + ex.Message); }
        if (Database.RecoveredFromCorruption) Quarantine.ReimportManifests();
        Quarantine.RecoverInterrupted();
    }

    /// <summary>Re-reads settings that affect services (quarantine folder, tools folder).</summary>
    public void ApplySettings()
    {
        Tools.Configure(Settings.ToolsDir);
        Quarantine = new QuarantineService(Store, Settings.EffectiveQuarantineRoot, Log, Settings.FormerReviewFolders);
    }

    public static Ai.AiDevice DeviceFromSettings(AppSettings s) => s.AiDevice switch
    {
        "Cpu" => Ai.AiDevice.Cpu, "Dedicated" or "Gpu" => Ai.AiDevice.Dedicated(s.AiAdapterId), _ => Ai.AiDevice.Auto
    };

    private readonly string? _dataDirSet, _dataDirBefore;
    /// <summary>Releases the database and models. A data folder this object put into DUPSCOUT_DATA is taken out again (when nobody changed it meanwhile), so one scratch instance cannot redirect everything that runs after it in the same process (a test run, a tool).</summary>
    /// <summary>
    /// Releases what outlives an <see cref="AppServices"/> instance: native model sessions and pooled database connections (closing the last one folds the
    /// write-ahead log back into the database). For the application's own shutdown, which skips the runtime's exit handlers.
    /// </summary>
    public static void ReleaseForExit()
    {
        try { Analysis.Embeddings.EmbeddingRuntime.Shutdown(); } catch { }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    public void Dispose()
    {
        Photos.Dispose(); Store.Dispose();
        if (_dataDirSet != null && string.Equals(Environment.GetEnvironmentVariable("DUPSCOUT_DATA"), _dataDirSet, StringComparison.Ordinal)) Environment.SetEnvironmentVariable("DUPSCOUT_DATA", _dataDirBefore);
    }
}
