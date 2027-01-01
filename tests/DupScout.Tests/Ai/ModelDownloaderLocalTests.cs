using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using DupScout.Core.Ai;

namespace DupScout.Tests.Ai;

/// <summary>A tiny HTTP server on 127.0.0.1 only (the only network these tests use) that can serve a fake model with ranges, drop connections, redirect, fail and be slow.</summary>
internal sealed class LocalModelServer : IDisposable
{
    public sealed record Hit(string Path, string? Range, string Host);
    private readonly HttpListener _l = new();
    private readonly CancellationTokenSource _stop = new();
    public int Port { get; }
    public string Base => $"http://127.0.0.1:{Port}";
    public ConcurrentQueue<Hit> Hits { get; } = new();
    public ConcurrentDictionary<string, Func<HttpListenerContext, int, Task>> Routes { get; } = new();
    private readonly ConcurrentDictionary<string, int> _count = new();

    public LocalModelServer()
    {
        var t = new TcpListener(IPAddress.Loopback, 0); t.Start(); Port = ((IPEndPoint)t.LocalEndpoint).Port; t.Stop();
        _l.Prefixes.Add($"http://127.0.0.1:{Port}/"); _l.Prefixes.Add($"http://localhost:{Port}/");
        _l.Start();
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext c;
                try { c = await _l.GetContextAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    var path = c.Request.Url!.AbsolutePath;
                    Hits.Enqueue(new Hit(path, c.Request.Headers["Range"], c.Request.Url.Host));
                    int n = _count.AddOrUpdate(path, 0, (_, v) => v + 1);
                    try { if (Routes.TryGetValue(path, out var h)) await h(c, n); else { c.Response.StatusCode = 404; c.Response.Close(); } }
                    catch { try { c.Response.Abort(); } catch { } }
                });
            }
        });
    }

    public int HitsOn(string path) => Hits.Count(h => h.Path == path);
    public void Dispose() { _stop.Cancel(); try { _l.Abort(); } catch { } }

    /// <summary>Serves <paramref name="data"/>. <paramref name="dropFirstAfter"/>: the first request sends only that many bytes and then kills the connection. <paramref name="honourRange"/>: false answers 200 with the whole file.</summary>
    public static Func<HttpListenerContext, int, Task> File(byte[] data, int? dropFirstAfter = null, bool honourRange = true, int chunk = 0, int chunkDelayMs = 0, int dropEveryRequestAfter = -1)
        => async (c, n) =>
        {
            long from = 0; var rg = c.Request.Headers["Range"]; bool partial = false;
            if (rg != null && honourRange && rg.StartsWith("bytes=") && long.TryParse(rg[6..].TrimEnd('-'), out var f)) { from = f; partial = true; }
            if (from >= data.Length) { c.Response.StatusCode = 416; c.Response.Close(); return; }
            if (partial) { c.Response.StatusCode = 206; c.Response.Headers["Content-Range"] = $"bytes {from}-{data.Length - 1}/{data.Length}"; }
            c.Response.ContentLength64 = data.Length - from;
            int limit = n == 0 && dropFirstAfter != null ? dropFirstAfter.Value : dropEveryRequestAfter >= 0 ? dropEveryRequestAfter : int.MaxValue;
            long sent = 0; var o = c.Response.OutputStream;
            while (from + sent < data.Length)
            {
                int take = (int)Math.Min(chunk > 0 ? chunk : 1 << 16, Math.Min(data.Length - from - sent, limit - sent));
                if (take <= 0) { c.Response.Abort(); return; }
                await o.WriteAsync(data.AsMemory((int)(from + sent), take)); await o.FlushAsync(); sent += take;
                if (chunkDelayMs > 0) await Task.Delay(chunkDelayMs);
            }
            c.Response.Close();
        };
}

public class ModelDownloaderLocalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-dllocal-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly LocalModelServer _srv = new();
    public void Dispose() { _srv.Dispose(); try { Directory.Delete(_dir, true); } catch { } }

    static byte[] Data(int size, int seed) { var b = new byte[size]; new Random(seed).NextBytes(b); return b; }
    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    ModelInfo Fake(string id, byte[] data, string path = "/fake.onnx", string? sha = null, string name = "fake.onnx", string version = "fake-v1") => new(id, "Fake model", ModelRole.Faces, "x", "x", version, "MIT", "", "local", 1, 0, "",
        new[] { new ModelFile(name, _srv.Base + path, data.Length, sha ?? Sha(data)) });

    static readonly Func<Uri, bool> Local = u => u.Scheme == "http" && u.Host == "127.0.0.1";
    ModelDownloader Downloader(ModelStore store, Func<string, long?>? free = null, int attempts = 4, int stallMs = 5000) =>
        new(store, new DownloadPolicy(Local, Local), new RetryPolicy(attempts, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(stallMs)), free ?? (_ => long.MaxValue));

    [Fact]
    public async Task Success_installs_verified_with_receipt_and_monotonic_progress_and_leaves_nothing_behind()
    {
        var data = Data(700_000, 1); var m = Fake("fake-ok", data); _srv.Routes["/fake.onnx"] = LocalModelServer.File(data);
        var store = new ModelStore(_dir); var seen = new List<DownloadProgress>();
        await Downloader(store).InstallAsync(m, new SyncProgress<DownloadProgress>(p => { seen.Add(p); Assert.False(Directory.Exists(store.DirOf(m.Id)), "the model folder must not exist while downloading"); }), CancellationToken.None);

        var st = store.State(m); Assert.True(st.Installed); Assert.False(st.Unverified); Assert.False(st.Outdated); Assert.Equal(data.Length, st.BytesOnDisk);
        Assert.True(store.Verify(m).Ok);
        Assert.Equal(data, File.ReadAllBytes(store.PathOf(m.Id, "fake.onnx")));
        Assert.False(Directory.Exists(store.StagingOf(m.Id)));
        Assert.Equal(m.Fingerprint, store.InstalledFingerprint(m));
        double last = -1; foreach (var p in seen) { Assert.True(p.Fraction >= last - 1e-9, "progress went backwards"); last = p.Fraction; }
        Assert.Equal(1.0, seen.Where(p => p.Phase == "Downloading").Max(p => p.Fraction), 6);
        Assert.Contains(seen, p => p.Phase == "Verifying"); Assert.Contains(seen, p => p.Phase == "Installing");
    }

    [Fact]
    public async Task A_connection_dropped_mid_stream_is_retried_and_resumed_with_a_range_request()
    {
        var data = Data(900_000, 2); var m = Fake("fake-resume", data);
        _srv.Routes["/fake.onnx"] = LocalModelServer.File(data, dropFirstAfter: 300_000, chunk: 50_000);
        var store = new ModelStore(_dir); var phases = new List<string>();
        await Downloader(store).InstallAsync(m, new SyncProgress<DownloadProgress>(p => phases.Add(p.Phase)), CancellationToken.None);

        Assert.True(store.State(m).Installed); Assert.True(store.Verify(m).Ok);
        var hits = _srv.Hits.Where(h => h.Path == "/fake.onnx").ToList();
        Assert.True(hits.Count >= 2); Assert.Null(hits[0].Range);
        var rangeHit = hits.Skip(1).First(h => h.Range != null);
        long from = long.Parse(rangeHit.Range!["bytes=".Length..].TrimEnd('-'));
        Assert.InRange(from, 1, data.Length - 1);          // resumed from what was saved, not from zero
        Assert.Contains("Waiting to retry", phases);
    }

    [Fact]
    public async Task A_server_that_ignores_the_range_header_still_completes()
    {
        var data = Data(500_000, 3); var m = Fake("fake-norange", data);
        _srv.Routes["/fake.onnx"] = LocalModelServer.File(data, dropFirstAfter: 200_000, honourRange: false);
        var store = new ModelStore(_dir);
        await Downloader(store).InstallAsync(m, null, CancellationToken.None);
        Assert.True(store.Verify(m).Ok);
    }

    [Fact]
    public async Task Wrong_content_with_the_right_size_is_refused_and_nothing_is_installed()
    {
        var good = Data(400_000, 4); var bad = Data(400_000, 5); var m = Fake("fake-badhash", good);
        _srv.Routes["/fake.onnx"] = LocalModelServer.File(bad);
        var store = new ModelStore(_dir);
        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => Downloader(store).InstallAsync(m, null, CancellationToken.None));
        Assert.Equal(DownloadFailure.Checksum, ex.Kind); Assert.Contains("checksum", ex.Message);
        Assert.False(Directory.Exists(store.DirOf(m.Id))); Assert.False(store.State(m).Installed);
        Assert.Equal(1, _srv.HitsOn("/fake.onnx"));           // a corrupt file is not retried blindly
        Assert.True(store.PartialBytes(m.Id) == 0);           // the bad bytes were discarded (truncated)
    }

    [Fact]
    public async Task A_corrupt_saved_part_is_detected_and_the_file_is_downloaded_again_from_the_start()
    {
        var data = Data(600_000, 6); var m = Fake("fake-badpart", data); _srv.Routes["/fake.onnx"] = LocalModelServer.File(data);
        var store = new ModelStore(_dir);
        var staging = store.StagingOf(m.Id); Directory.CreateDirectory(staging);
        File.WriteAllBytes(Path.Combine(staging, "fake.onnx." + m.Files[0].Sha256[..8] + ".part"), Data(250_000, 99));      // garbage left by an earlier session
        await Downloader(store).InstallAsync(m, null, CancellationToken.None);
        Assert.True(store.Verify(m).Ok);
        var hits = _srv.Hits.Where(h => h.Path == "/fake.onnx").ToList();
        Assert.Equal(2, hits.Count); Assert.NotNull(hits[0].Range); Assert.Null(hits[1].Range);      // first tried to resume, then restarted
    }

    [Fact]
    public async Task Not_found_is_reported_clearly_and_not_retried()
    {
        var data = Data(1000, 7); var m = Fake("fake-404", data, "/missing.onnx");
        var store = new ModelStore(_dir);
        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => Downloader(store).InstallAsync(m, null, CancellationToken.None));
        Assert.Equal(DownloadFailure.NotFound, ex.Kind); Assert.Contains("404", ex.Message);
        Assert.Equal(1, _srv.HitsOn("/missing.onnx")); Assert.False(store.State(m).Installed);
    }

    [Fact]
    public async Task A_busy_server_is_retried_with_backoff_then_succeeds_or_gives_up_after_the_limit()
    {
        var data = Data(100_000, 8); var m = Fake("fake-503", data); var ok = LocalModelServer.File(data);
        _srv.Routes["/fake.onnx"] = async (c, n) => { if (n < 2) { c.Response.StatusCode = 503; c.Response.Close(); } else await ok(c, n); };
        var store = new ModelStore(_dir);
        await Downloader(store).InstallAsync(m, null, CancellationToken.None);
        Assert.True(store.Verify(m).Ok); Assert.Equal(3, _srv.HitsOn("/fake.onnx"));

        var m2 = Fake("fake-503b", data, "/always503.onnx"); _srv.Routes["/always503.onnx"] = (c, n) => { c.Response.StatusCode = 503; c.Response.Close(); return Task.CompletedTask; };
        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => Downloader(store, attempts: 3).InstallAsync(m2, null, CancellationToken.None));
        Assert.Equal(DownloadFailure.Server, ex.Kind); Assert.Equal(3, _srv.HitsOn("/always503.onnx"));
        Assert.False(store.State(m2).Installed);
    }

    [Fact]
    public async Task Low_disk_space_is_checked_first_needs_size_times_1_2_and_makes_no_request()
    {
        var data = Data(1_000_000, 9); var m = Fake("fake-disk", data); _srv.Routes["/fake.onnx"] = LocalModelServer.File(data);
        var store = new ModelStore(_dir);
        Assert.Equal(1_200_000, ModelDownloader.RequiredFreeBytes(1_000_000));
        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => Downloader(store, free: _ => 1_199_999).InstallAsync(m, null, CancellationToken.None));
        Assert.Equal(DownloadFailure.LowDiskSpace, ex.Kind); Assert.Contains("free disk space", ex.Message);
        Assert.Equal(0, _srv.HitsOn("/fake.onnx")); Assert.False(Directory.Exists(store.StagingOf(m.Id))); Assert.False(Directory.Exists(store.DirOf(m.Id)));
        await Downloader(store, free: _ => 1_200_000).InstallAsync(m, null, CancellationToken.None);       // exactly enough passes
        Assert.True(store.State(m).Installed);
    }

    [Fact]
    public async Task Cancel_keeps_the_partial_download_hidden_and_the_next_install_resumes_it()
    {
        var data = Data(800_000, 10); var m = Fake("fake-cancel", data);
        _srv.Routes["/fake.onnx"] = LocalModelServer.File(data, chunk: 40_000, chunkDelayMs: 20);
        var store = new ModelStore(_dir); using var cts = new CancellationTokenSource();
        var dl = Downloader(store);
        var task = dl.InstallAsync(m, new SyncProgress<DownloadProgress>(p => { if (p.Phase == "Downloading" && p.DoneBytes > 200_000) cts.Cancel(); }), cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(store.State(m).Installed); Assert.False(Directory.Exists(store.DirOf(m.Id)));       // never visible as installed
        Assert.True(store.PartialBytes(m.Id) > 0);
        Assert.Empty(Directory.EnumerateFiles(store.Root, "*.onnx", SearchOption.AllDirectories));      // only .part files exist

        _srv.Routes["/fake.onnx"] = LocalModelServer.File(data);
        await dl.InstallAsync(m, null, CancellationToken.None);
        Assert.True(store.Verify(m).Ok);
        Assert.Contains(_srv.Hits, h => h.Range != null);       // the second install asked only for the rest
    }

    [Fact]
    public async Task A_stalled_connection_is_given_up_on_and_retried()
    {
        var data = Data(300_000, 11); var m = Fake("fake-stall", data); var ok = LocalModelServer.File(data);
        _srv.Routes["/fake.onnx"] = async (c, n) =>
        {
            if (n == 0) { c.Response.ContentLength64 = data.Length; await c.Response.OutputStream.WriteAsync(data.AsMemory(0, 100_000)); await c.Response.OutputStream.FlushAsync(); await Task.Delay(4000); c.Response.Abort(); }
            else await ok(c, n);
        };
        var store = new ModelStore(_dir);
        await Downloader(store, stallMs: 400).InstallAsync(m, null, CancellationToken.None);
        Assert.True(store.Verify(m).Ok); Assert.True(_srv.HitsOn("/fake.onnx") >= 2);
    }

    [Fact]
    public async Task A_redirect_to_a_host_that_is_not_allowed_is_refused_and_never_followed()
    {
        var data = Data(50_000, 12); var m = Fake("fake-redir", data);
        _srv.Routes["/fake.onnx"] = (c, n) => { c.Response.StatusCode = 302; c.Response.Headers["Location"] = $"http://localhost:{_srv.Port}/evil.onnx"; c.Response.Close(); return Task.CompletedTask; };
        _srv.Routes["/evil.onnx"] = LocalModelServer.File(data);
        var store = new ModelStore(_dir);
        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => Downloader(store).InstallAsync(m, null, CancellationToken.None));
        Assert.Equal(DownloadFailure.Blocked, ex.Kind); Assert.Contains("localhost", ex.Message);
        Assert.Equal(0, _srv.HitsOn("/evil.onnx")); Assert.False(store.State(m).Installed);
    }

    [Fact]
    public async Task A_redirect_to_an_allowed_host_is_followed_and_a_redirect_loop_is_stopped()
    {
        var data = Data(50_000, 13); var m = Fake("fake-redir2", data);
        _srv.Routes["/fake.onnx"] = (c, n) => { c.Response.StatusCode = 307; c.Response.Headers["Location"] = "/real.onnx"; c.Response.Close(); return Task.CompletedTask; };
        _srv.Routes["/real.onnx"] = LocalModelServer.File(data);
        var store = new ModelStore(_dir);
        await Downloader(store).InstallAsync(m, null, CancellationToken.None);
        Assert.True(store.Verify(m).Ok);

        var loop = Fake("fake-loop", data, "/loop.onnx"); _srv.Routes["/loop.onnx"] = (c, n) => { c.Response.StatusCode = 302; c.Response.Headers["Location"] = "/loop.onnx"; c.Response.Close(); return Task.CompletedTask; };
        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => Downloader(store).InstallAsync(loop, null, CancellationToken.None));
        Assert.Equal(DownloadFailure.Blocked, ex.Kind); Assert.Contains("redirect", ex.Message);
    }

    [Fact]
    public async Task Offline_gives_a_clear_message_after_the_retries_and_installs_nothing()
    {
        var data = Data(1000, 14);
        var t = new TcpListener(IPAddress.Loopback, 0); t.Start(); int dead = ((IPEndPoint)t.LocalEndpoint).Port; t.Stop();   // a port nobody listens on
        var m = new ModelInfo("fake-offline", "Fake", ModelRole.Faces, "x", "x", "v", "MIT", "", "local", 1, 0, "", new[] { new ModelFile("fake.onnx", $"http://127.0.0.1:{dead}/fake.onnx", data.Length, Sha(data)) });
        var store = new ModelStore(_dir); var phases = new List<string>();
        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => Downloader(store, attempts: 3).InstallAsync(m, new SyncProgress<DownloadProgress>(p => phases.Add(p.Phase)), CancellationToken.None));
        Assert.Equal(DownloadFailure.Offline, ex.Kind); Assert.Contains("internet connection", ex.Message); Assert.Contains("import the files", ex.Message);
        Assert.Equal(2, phases.Count(p => p == "Waiting to retry")); Assert.False(store.State(m).Installed);
    }

    [Fact]
    public async Task A_catalogue_address_outside_the_policy_is_refused_before_any_request()
    {
        var data = Data(1000, 15); var m = Fake("fake-blocked", data);
        var strict = new ModelDownloader(new ModelStore(_dir), DownloadPolicy.Production, new RetryPolicy(2, TimeSpan.FromMilliseconds(1)), _ => long.MaxValue);
        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => strict.InstallAsync(m, null, CancellationToken.None));
        Assert.Equal(DownloadFailure.Blocked, ex.Kind); Assert.Empty(_srv.Hits);
    }

    [Fact]
    public async Task Two_file_models_install_together_or_not_at_all()
    {
        var a = Data(200_000, 16); var b = Data(150_000, 17);
        var m = new ModelInfo("fake-two", "Fake", ModelRole.Faces, "x", "x", "v", "MIT", "", "local", 1, 0, "", new[] { new ModelFile("a.onnx", _srv.Base + "/a", a.Length, Sha(a)), new ModelFile("b.bin", _srv.Base + "/b", b.Length, Sha(b)) });
        _srv.Routes["/a"] = LocalModelServer.File(a); _srv.Routes["/b"] = LocalModelServer.File(Data(150_000, 18));       // second file is wrong
        var store = new ModelStore(_dir);
        await Assert.ThrowsAsync<ModelDownloadException>(() => Downloader(store).InstallAsync(m, null, CancellationToken.None));
        Assert.False(Directory.Exists(store.DirOf(m.Id))); Assert.False(store.State(m).Installed);        // the good first file is not installed alone
        _srv.Routes["/b"] = LocalModelServer.File(b);
        await Downloader(store).InstallAsync(m, null, CancellationToken.None);                              // the verified first file is reused, only b is fetched
        Assert.True(store.Verify(m).Ok); Assert.Equal(1, _srv.HitsOn("/a"));
    }

    [Fact]
    public void Production_policy_allows_only_https_and_the_catalogue_hosts()
    {
        var p = DownloadPolicy.Production;
        Assert.True(p.AllowStart(new Uri("https://huggingface.co/x/y"))); Assert.True(p.AllowStart(new Uri("https://" + "git" + "hub.com/x/y")));
        Assert.False(p.AllowStart(new Uri("http://huggingface.co/x"))); Assert.False(p.AllowStart(new Uri("https://example.com/x"))); Assert.False(p.AllowStart(new Uri("https://huggingface.co.evil.example/x")));
        Assert.False(p.AllowStart(new Uri("https://user:pw@huggingface.co/x"))); Assert.False(p.AllowStart(new Uri("https://cdn.hf.co/x")));      // the start must be a catalogue host
        Assert.True(p.AllowRedirect(new Uri("https://us.aws.cdn.hf.co/xet-bridge-us/abc"))); Assert.True(p.AllowRedirect(new Uri("https://cdn-lfs.huggingface.co/x")));
        Assert.True(p.AllowRedirect(new Uri("https://release-assets.githubusercontent.com/x"))); Assert.True(p.AllowRedirect(new Uri("https://objects.githubusercontent.com/x")));
        Assert.False(p.AllowRedirect(new Uri("http://cdn.hf.co/x"))); Assert.False(p.AllowRedirect(new Uri("https://evilhf.co/x"))); Assert.False(p.AllowRedirect(new Uri("https://hf.co.evil.example/x")));
        Assert.False(p.AllowRedirect(new Uri("https://127.0.0.1/x"))); Assert.False(p.AllowRedirect(new Uri("https://example.com/x")));
    }

    [Fact]
    public void Every_catalogue_address_is_https_on_a_catalogue_host_and_fingerprints_follow_the_files()
    {
        foreach (var m in ModelCatalog.All) foreach (var f in m.Files)
        {
            var u = new Uri(f.Url); Assert.Equal("https", u.Scheme); Assert.True(DownloadPolicy.Production.AllowStart(u), f.Url);
            Assert.Contains(u.Host, DownloadPolicy.CatalogueHosts);
        }
        Assert.Equal(ModelCatalog.All.Count, ModelCatalog.All.Select(m => m.Fingerprint).Distinct().Count());
        var yunet = ModelCatalog.Find("yunet")!;
        Assert.Equal(yunet.Fingerprint, yunet.Fingerprint);
        var changedHash = yunet with { Files = new[] { yunet.Files[0] with { Sha256 = new string('0', 64) } } };
        var changedUrl = yunet with { Files = new[] { yunet.Files[0] with { Url = yunet.Files[0].Url + "?mirror" } } };
        Assert.NotEqual(yunet.Fingerprint, changedHash.Fingerprint);          // a new hash is a new model
        Assert.Equal(yunet.Fingerprint, changedUrl.Fingerprint);              // a mirror change is not
        Assert.NotEqual(yunet.Fingerprint, (yunet with { Version = yunet.Version + " rev2" }).Fingerprint);
    }
}

/// <summary>IProgress that runs the callback on the reporting thread (Progress&lt;T&gt; posts, which would make ordering assertions racy).</summary>
internal sealed class SyncProgress<T>(Action<T> a) : IProgress<T> { public void Report(T value) => a(value); }
