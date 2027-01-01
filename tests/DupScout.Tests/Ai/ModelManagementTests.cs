using System.Net.Http;
using DupScout.Core.Ai;

namespace DupScout.Tests.Ai;

public class ModelManagementTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-models-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Catalog_states_licence_size_and_a_checksum_for_every_file()
    {
        Assert.Equal(5, ModelCatalog.All.Count);
        foreach (var m in ModelCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(m.License)); Assert.False(string.IsNullOrWhiteSpace(m.WhatItDoes)); Assert.True(m.TotalBytes > 0);
            Assert.All(m.Files, f => { Assert.StartsWith("https://", f.Url); Assert.Equal(64, f.Sha256.Length); Assert.True(f.Bytes > 0); });
        }
        Assert.Contains(ModelCatalog.All, m => m.License == "Apache-2.0"); Assert.Contains(ModelCatalog.All, m => m.License == "MIT");
    }

    [Fact]
    public void Nothing_is_installed_by_default_and_a_wrong_file_is_refused_and_leaves_no_trace()
    {
        var store = new ModelStore(_dir);
        Assert.All(ModelCatalog.All, m => Assert.False(store.IsInstalled(m.Id)));
        var src = Path.Combine(_dir + "-src"); Directory.CreateDirectory(src);
        try
        {
            var yunet = ModelCatalog.Find("yunet")!.Files[0];
            File.WriteAllBytes(Path.Combine(src, yunet.Name), new byte[yunet.Bytes]);          // right size, wrong content
            var ex = Assert.Throws<InvalidDataException>(() => store.Import("yunet", src));
            Assert.Contains("checksum", ex.Message);
            Assert.False(store.IsInstalled("yunet"));
            Assert.False(Directory.Exists(store.DirOf("yunet"))); Assert.False(Directory.Exists(store.DirOf("yunet") + ".import"));
            Assert.Throws<FileNotFoundException>(() => store.Import("dinov2-small", src));
        }
        finally { Directory.Delete(src, true); }
    }

    [SkippableFact]
    public void Import_verifies_installs_reports_state_and_remove_deletes()
    {
        Skip.IfNot(AiTestData.HasModel("yunet"), "YuNet test file not available");
        var store = AiTestData.InstallInto(_dir, "yunet");
        Assert.True(store.IsInstalled("yunet")); Assert.True(store.State("yunet", verifyHash: true).Installed);
        Assert.Equal(ModelCatalog.Find("yunet")!.TotalBytes, store.State("yunet").BytesOnDisk);
        File.WriteAllBytes(store.PathOf("yunet", "face_detection_yunet_2023mar.onnx"), new byte[10]);       // damaged later
        Assert.False(store.IsInstalled("yunet")); Assert.Contains("size", store.State("yunet").Problem);
        store.Remove("yunet"); Assert.False(Directory.Exists(store.DirOf("yunet")));
    }

    [Fact]
    public void Model_store_refuses_to_delete_anything_outside_its_own_folder()
    {
        var store = new ModelStore(_dir); Directory.CreateDirectory(_dir);
        var outside = _dir + "-outside"; Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "keep.txt"), "x");
        try
        {
            Assert.Throws<InvalidOperationException>(() => store.DeleteDir(outside));
            Assert.Throws<InvalidOperationException>(() => store.DeleteDir(_dir));                     // not even the models folder itself
            Assert.Throws<InvalidOperationException>(() => store.DeleteDir(Path.Combine(_dir, "..", Path.GetFileName(outside))));
            Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
        }
        finally { Directory.Delete(outside, true); }
    }
}

public class LegacyModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-legacy-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Models_replaced_in_4_0_are_listed_but_never_removed_unless_asked()
    {
        var store = new ModelStore(_dir);
        Directory.CreateDirectory(store.DirOf("clip-b32")); File.WriteAllBytes(Path.Combine(store.DirOf("clip-b32"), "x.onnx"), new byte[1000]);
        Directory.CreateDirectory(store.DirOf("dinov2-small")); File.WriteAllBytes(Path.Combine(store.DirOf("dinov2-small"), "model.onnx"), new byte[10]);
        var l = store.LegacyInstalled(); Assert.Equal("clip-b32", Assert.Single(l).Id); Assert.Equal(1000, l[0].Bytes);
        Assert.False(store.IsInstalled("siglip2-b16"));
        store.RemoveLegacy();
        Assert.False(Directory.Exists(store.DirOf("clip-b32"))); Assert.True(Directory.Exists(store.DirOf("dinov2-small")));   // only the replaced models
        Assert.Empty(ModelCatalog.All.Where(m => ModelStore.LegacyIds.Contains(m.Id)));
    }
}

/// <summary>Uses the network on purpose (the only test that does): installs the smallest model through the real downloader. Skips itself when offline.</summary>
public class ModelDownloadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-dl-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [SkippableFact]
    public async Task Downloader_installs_the_face_finder_verified_and_a_cancelled_download_leaves_nothing()
    {
        var store = new ModelStore(_dir); var dl = new ModelDownloader(store);
        using (var cts = new CancellationTokenSource()) { cts.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dl.InstallAsync("yunet", null, cts.Token)); }
        Assert.False(store.IsInstalled("yunet")); Assert.False(Directory.Exists(store.DirOf("yunet") + ".download"));
        double last = 0;
        try { await dl.InstallAsync("yunet", new Progress<(string, double)>(p => last = p.Item2), CancellationToken.None); }
        catch (ModelDownloadException ex) when (ex.Kind == DownloadFailure.Offline) { Skip.If(true, "no network: " + ex.Message); }
        Assert.True(store.IsInstalled("yunet")); Assert.True(store.State("yunet", verifyHash: true).Installed);
        Assert.False(Directory.Exists(store.DirOf("yunet") + ".download"));
    }

    [SkippableFact]
    public async Task Every_catalogue_url_is_reachable_and_reports_the_catalogued_size()
    {
        using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DupScout-model-check");
        foreach (var m in ModelCatalog.All) foreach (var f in m.Files)
        {
            try
            {
                using var r = await http.GetAsync(f.Url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);   // headers only: the body is never read
                Assert.True(r.IsSuccessStatusCode, $"{f.Url}: {(int)r.StatusCode}");
                Assert.Equal(f.Bytes, r.Content.Headers.ContentLength);
            }
            catch (System.Net.Http.HttpRequestException ex) { Skip.If(true, "no network: " + ex.Message); }
        }
    }

    /// <summary>Full download and checksum of every file of one model through the real downloader; large, so only when DUPSCOUT_DOWNLOAD_MODEL names the model id (e.g. yolox-m).</summary>
    [SkippableFact]
    public async Task Downloader_installs_the_model_named_by_the_environment_variable()
    {
        var id = Environment.GetEnvironmentVariable("DUPSCOUT_DOWNLOAD_MODEL"); Skip.If(string.IsNullOrEmpty(id), "set DUPSCOUT_DOWNLOAD_MODEL=<model id> to run");
        var store = new ModelStore(_dir);
        try { await new ModelDownloader(store).InstallAsync(id!, null, CancellationToken.None); }
        catch (ModelDownloadException ex) when (ex.Kind == DownloadFailure.Offline) { Skip.If(true, "no network: " + ex.Message); }
        Assert.True(store.State(id!, verifyHash: true).Installed);
    }
}
