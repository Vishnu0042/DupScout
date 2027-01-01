using System.Security.Cryptography;
using DupScout.Core.Ai;
using DupScout.Core.Models;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Ai;

/// <summary>Damage detection, outdated versions and the rule that results of different models are never mixed.</summary>
public class ModelIntegrityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-integrity-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly TestEnv _e = new();
    public void Dispose() { _e.Dispose(); try { Directory.Delete(_dir, true); } catch { } }

    static byte[] Data(int size, int seed) { var b = new byte[size]; new Random(seed).NextBytes(b); return b; }
    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    static ModelInfo Fake(string id, byte[] data, string version = "v1") => new(id, "Fake", ModelRole.Faces, "x", "x", version, "MIT", "", "local", 1, 0, "", new[] { new ModelFile("m.onnx", "https://huggingface.co/x", data.Length, Sha(data)) });

    /// <summary>Installs <paramref name="m"/> from a folder holding its file (the import path writes the same receipt as a download).</summary>
    ModelStore Installed(ModelInfo m, byte[] data)
    {
        var src = Path.Combine(_dir + "-src", m.Id); Directory.CreateDirectory(src); File.WriteAllBytes(Path.Combine(src, "m.onnx"), data);
        var store = new ModelStore(_dir); store.Import(m, src); return store;
    }

    [Fact]
    public void A_flipped_byte_with_the_same_size_is_found_by_Verify_and_named()
    {
        var data = Data(100_000, 1); var m = Fake("fake-flip", data); var store = Installed(m, data);
        Assert.True(store.Verify(m).Ok);
        var p = store.PathOf(m.Id, "m.onnx"); var b = File.ReadAllBytes(p); b[5000] ^= 0xFF;
        var written = File.GetLastWriteTimeUtc(p); File.WriteAllBytes(p, b); File.SetLastWriteTimeUtc(p, written);    // same size, same time stamp: only the hash can tell
        Assert.True(store.State(m).Installed);                                        // the cheap check cannot see it...
        var v = store.Verify(m);
        Assert.False(v.Ok); Assert.Contains("m.onnx", v.Summary); Assert.Contains("damaged", v.Summary);
        Assert.False(store.State(m, verifyHash: true).Installed);
    }

    [Fact]
    public void A_truncated_or_missing_file_is_a_problem_the_cheap_startup_check_reports()
    {
        var data = Data(80_000, 2); var m = Fake("fake-trunc", data); var store = Installed(m, data);
        var p = store.PathOf(m.Id, "m.onnx");
        using (var fs = new FileStream(p, FileMode.Open)) fs.SetLength(1000);
        var s = store.State(m); Assert.False(s.Installed); Assert.Contains("wrong size", s.Problem);
        var v = store.Verify(m); Assert.False(v.Ok); Assert.Contains("wrong size", v.Summary);
    }

    [Fact]
    public void A_file_changed_after_it_was_verified_is_flagged_unverified_and_a_new_Verify_clears_it()
    {
        var data = Data(60_000, 3); var m = Fake("fake-touch", data); var store = Installed(m, data);
        Assert.False(store.State(m).Unverified);
        File.SetLastWriteTimeUtc(store.PathOf(m.Id, "m.onnx"), DateTime.UtcNow.AddDays(-3));
        Assert.True(store.State(m).Unverified);
        Assert.True(store.Verify(m).Ok); Assert.False(store.State(m).Unverified); Assert.NotNull(store.State(m).LastVerifiedUtc);
    }

    [Fact]
    public void A_model_installed_before_receipts_existed_is_installed_but_unverified_and_adopts_the_catalogue_identity()
    {
        var data = Data(60_000, 4); var m = Fake("fake-legacy", data);
        var dir = Path.Combine(_dir, m.Id); Directory.CreateDirectory(dir); File.WriteAllBytes(Path.Combine(dir, "m.onnx"), data);      // like a 5.0 install: no receipt
        var store = new ModelStore(_dir);
        var s = store.State(m); Assert.True(s.Installed); Assert.True(s.Unverified); Assert.False(s.Outdated);
        Assert.Equal(m.Fingerprint, store.InstalledFingerprint(m));
        Assert.True(store.Verify(m).Ok); Assert.False(store.State(m).Unverified);
    }

    [Fact]
    public void A_newer_catalogue_entry_makes_the_installed_model_outdated_and_a_reinstall_replaces_it_atomically()
    {
        var v1 = Data(50_000, 5); var m1 = Fake("fake-upd", v1, "v1"); var store = Installed(m1, v1);
        var v2 = Data(70_000, 6); var m2 = Fake("fake-upd", v2, "v2");
        var s = store.State(m2);
        Assert.False(s.Installed); Assert.True(s.Outdated); Assert.Contains("older version", s.Problem);          // an update is due, not a damaged model
        Assert.Equal(m1.Fingerprint, store.InstalledFingerprint(m1)); Assert.NotEqual(m1.Fingerprint, m2.Fingerprint);
        var src = Path.Combine(_dir + "-src2"); Directory.CreateDirectory(src); File.WriteAllBytes(Path.Combine(src, "m.onnx"), v2);
        store.Import(m2, src);
        Assert.True(store.State(m2).Installed); Assert.False(store.State(m2).Outdated); Assert.Equal(m2.Fingerprint, store.InstalledFingerprint(m2));
        Assert.False(Directory.Exists(store.DirOf(m2.Id) + ".old"));
        Assert.Equal(v2, File.ReadAllBytes(store.PathOf(m2.Id, "m.onnx")));
    }

    [Fact]
    public void A_failed_reinstall_leaves_the_working_model_in_place()
    {
        var v1 = Data(50_000, 7); var m1 = Fake("fake-keep", v1); var store = Installed(m1, v1);
        var bad = Path.Combine(_dir + "-src3"); Directory.CreateDirectory(bad); File.WriteAllBytes(Path.Combine(bad, "m.onnx"), Data(50_000, 8));      // right size, wrong hash
        Assert.Throws<InvalidDataException>(() => store.Import(m1, bad));
        Assert.True(store.State(m1).Installed); Assert.True(store.Verify(m1).Ok);
    }

    [Fact]
    public void Abandoned_partial_downloads_are_cleaned_after_the_age_limit_and_nothing_else_is()
    {
        var store = new ModelStore(_dir); Directory.CreateDirectory(_dir);
        var stale = store.StagingOf("old-model"); Directory.CreateDirectory(stale); File.WriteAllBytes(Path.Combine(stale, "x.part"), new byte[10]);
        File.SetLastWriteTimeUtc(Path.Combine(stale, "x.part"), DateTime.UtcNow.AddDays(-30)); Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-30));
        var fresh = store.StagingOf("new-model"); Directory.CreateDirectory(fresh); File.WriteAllBytes(Path.Combine(fresh, "x.part"), new byte[10]);
        var installed = store.DirOf("kept"); Directory.CreateDirectory(installed); File.WriteAllBytes(Path.Combine(installed, "m.onnx"), new byte[10]); Directory.SetLastWriteTimeUtc(installed, DateTime.UtcNow.AddDays(-90));
        Assert.Equal(1, store.CleanStale(TimeSpan.FromDays(14)));
        Assert.False(Directory.Exists(stale)); Assert.True(Directory.Exists(fresh)); Assert.True(Directory.Exists(installed));
    }

    // ---------------- provenance ----------------
    static void PutFeature(Store s, long fileId, string kind) =>
        s.PutFeatures(new[] { (fileId, kind, 1, 1L, 1L, (string?)null, new byte[] { 1, 0, 0 }, (FileMeta?)null) });

    long OneFile()
    {
        var f = new FileRecord { Path = @"C:\p\a.jpg", Size = 1, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow };
        _e.Store.UpsertFiles(new[] { f }, 0, touchScan: false); return f.Id;
    }

    IReadOnlyList<ProvenanceChange> Reconcile(Dictionary<string, string?> installed, List<string>? dropped = null) =>
        ModelProvenance.Reconcile(_e.Store, new ModelStore(_dir), null, k => { dropped?.Add(k); _e.Store.ClearFeatureKinds(k); }, id => installed.GetValueOrDefault(id));

    [Fact]
    public void Results_saved_before_provenance_existed_are_adopted_not_dropped()
    {
        long id = OneFile(); PutFeature(_e.Store, id, AiKinds.Dino);
        Assert.Null(_e.Store.GetModelKey(AiKinds.Dino));
        var ch = Reconcile(new() { ["dinov2-small"] = "fpA" });
        Assert.Empty(ch); Assert.True(_e.Store.HasFeatureKind(AiKinds.Dino));
        Assert.Equal("dinov2-small:fpA", _e.Store.GetModelKey(AiKinds.Dino));
    }

    [Fact]
    public void A_changed_model_drops_only_the_results_of_that_model_and_records_the_new_one()
    {
        long id = OneFile(); foreach (var k in new[] { AiKinds.Dino, AiKinds.Clip, AiKinds.Objects }) PutFeature(_e.Store, id, k);
        var inst = new Dictionary<string, string?> { ["dinov2-small"] = "A", ["siglip2-b16"] = "A", ["yolox-m"] = "A" };
        Reconcile(inst);
        inst["siglip2-b16"] = "B";                                                      // a new SigLIP file was installed
        var dropped = new List<string>(); var ch = Reconcile(inst, dropped);
        Assert.Equal(new[] { AiKinds.Clip }, ch.Select(c => c.Kind)); Assert.Equal(new[] { AiKinds.Clip }, dropped);
        Assert.False(_e.Store.HasFeatureKind(AiKinds.Clip)); Assert.True(_e.Store.HasFeatureKind(AiKinds.Dino)); Assert.True(_e.Store.HasFeatureKind(AiKinds.Objects));
        Assert.Equal("siglip2-b16:B", _e.Store.GetModelKey(AiKinds.Clip));
        Assert.Empty(Reconcile(inst));                                                  // stable afterwards
    }

    [Fact]
    public void Face_templates_depend_on_both_face_models_and_the_face_boxes_only_on_the_finder()
    {
        long id = OneFile(); PutFeature(_e.Store, id, AiKinds.Faces); PutFeature(_e.Store, id, AiKinds.People);
        var inst = new Dictionary<string, string?> { ["yunet"] = "Y1", ["sface"] = "S1" }; Reconcile(inst);
        inst["sface"] = "S2";
        Assert.Equal(new[] { AiKinds.People }, Reconcile(inst).Select(c => c.Kind)); Assert.True(_e.Store.HasFeatureKind(AiKinds.Faces)); Assert.False(_e.Store.HasFeatureKind(AiKinds.People));
        PutFeature(_e.Store, id, AiKinds.People); inst["yunet"] = "Y2";
        Assert.Equal(new[] { AiKinds.Faces, AiKinds.People }, Reconcile(inst).Select(c => c.Kind).OrderBy(x => x));
        Assert.False(_e.Store.HasFeatureKind(AiKinds.Faces)); Assert.False(_e.Store.HasFeatureKind(AiKinds.People));
    }

    [Fact]
    public void A_missing_model_changes_nothing_and_a_reinstalled_identical_model_keeps_its_results()
    {
        long id = OneFile(); PutFeature(_e.Store, id, AiKinds.Dino);
        Reconcile(new() { ["dinov2-small"] = "A" });
        Assert.Empty(Reconcile(new() { ["dinov2-small"] = null }));                    // removed or damaged: results stay until a model is installed again
        Assert.True(_e.Store.HasFeatureKind(AiKinds.Dino));
        Assert.Empty(Reconcile(new() { ["dinov2-small"] = "A" }));                      // same files again: nothing is recomputed
        Assert.True(_e.Store.HasFeatureKind(AiKinds.Dino));
        Assert.Single(Reconcile(new() { ["dinov2-small"] = "C" })); Assert.False(_e.Store.HasFeatureKind(AiKinds.Dino));
    }

    [Fact]
    public void The_provenance_table_is_additive_and_created_on_demand_without_a_schema_version_change()
    {
        using var c = _e.Db.Open(); long v;
        using (var cmd = c.CreateCommand()) { cmd.CommandText = "PRAGMA user_version"; v = (long)cmd.ExecuteScalar()!; }
        _e.Store.SetModelKey(AiKinds.Dino, "x:y");
        using (var cmd = c.CreateCommand()) { cmd.CommandText = "PRAGMA user_version"; Assert.Equal(v, (long)cmd.ExecuteScalar()!); }
        Assert.Equal("x:y", Assert.Single(_e.Store.ListModelUse()).ModelKey);
        // opening an existing database that never had the table works (5.0.0 databases)
        using (var cmd = c.CreateCommand()) { cmd.CommandText = "DROP TABLE ai_model_use"; cmd.ExecuteNonQuery(); }
        var db2 = new Database(Path.Combine(_e.Root, "data", "t.db")); using var s2 = new Store(db2);
        Assert.Null(s2.GetModelKey(AiKinds.Dino)); s2.SetModelKey(AiKinds.Dino, "z"); Assert.Equal("z", s2.GetModelKey(AiKinds.Dino));
    }

    [SkippableFact]
    public void PhotoIntelligence_drops_results_of_another_model_for_real_catalogue_models_and_remove_forgets_the_record()
    {
        Skip.IfNot(AiTestData.HasModel("yunet"), "YuNet test file not available");
        var models = AiTestData.InstallInto(_dir, "yunet");
        using var pi = new PhotoIntelligence(_e.Store, models, DupScout.Core.Infrastructure.NullLog.Instance, new DupScout.Core.Infrastructure.ToolLocator());
        long id = OneFile(); PutFeature(_e.Store, id, AiKinds.Faces);
        _e.Store.SetModelKey(AiKinds.Faces, "yunet:00000000deadbeef");                                           // results of some other YuNet build
        var ch = pi.ReconcileModels();
        Assert.Contains(ch, c => c.Kind == AiKinds.Faces); Assert.False(_e.Store.HasFeatureKind(AiKinds.Faces));
        Assert.Equal(ModelProvenance.CatalogueKey(AiKinds.Faces), _e.Store.GetModelKey(AiKinds.Faces));
        PutFeature(_e.Store, id, AiKinds.Faces); Assert.Empty(pi.ReconcileModels()); Assert.True(_e.Store.HasFeatureKind(AiKinds.Faces));   // current model: kept
        pi.RemoveResultsOf(ModelRole.Faces);
        Assert.False(_e.Store.HasFeatureKind(AiKinds.Faces)); Assert.Null(_e.Store.GetModelKey(AiKinds.Faces));
    }

    [SkippableFact]
    public void A_model_whose_bytes_were_damaged_is_switched_off_for_the_session_and_back_on_after_it_is_repaired()
    {
        Skip.IfNot(AiTestData.HasModel("yunet"), "YuNet test file not available");
        var models = AiTestData.InstallInto(_dir, "yunet");
        var p = models.PathOf("yunet", ModelCatalog.Find("yunet")!.Files[0].Name);
        using var pi = new PhotoIntelligence(_e.Store, models, DupScout.Core.Infrastructure.NullLog.Instance, new DupScout.Core.Infrastructure.ToolLocator());
        Assert.True(pi.Has(ModelRole.Faces));
        var good = File.ReadAllBytes(p); var bad = (byte[])good.Clone(); bad[1000] ^= 0xFF;
        var written = File.GetLastWriteTimeUtc(p); File.WriteAllBytes(p, bad); File.SetLastWriteTimeUtc(p, written.AddSeconds(5));   // looks fine by size; the time stamp no longer matches the receipt
        var failures = pi.VerifyPendingModels();
        Assert.Single(failures); Assert.False(pi.Has(ModelRole.Faces)); Assert.Equal(new[] { "yunet" }, pi.DamagedModels());
        File.WriteAllBytes(p, good);
        pi.NoteVerification(models.Verify("yunet")); Assert.True(pi.Has(ModelRole.Faces));
    }
}
