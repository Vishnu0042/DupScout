using System.Diagnostics;
using DupScout.Core.Ai;
using DupScout.Core.Hardware;
using DupScout.Core.Models;

namespace DupScout.Tests.Ai;

/// <summary>
/// The installed models, run through the production code (AiSession, embedders, detector): real inference, GPU execution proof (video memory accounted by Windows to this process),
/// agreement between GPU and CPU, repeated inference without leaks, batches, CPU fallback, and recovery from damaged files and pictures.
/// Every test skips itself when the models, sample photos or a graphics card are not on this machine. Joins the "EmbeddingConfig" collection so that it never runs at the same time as the other tests that load GPU sessions (video memory readings would be disturbed).
/// </summary>
[Collection("EmbeddingConfig")]
public class AiGpuTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-aigpu-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    static GpuAdapter? Gpu() => HardwareInfo.PickBestGpu();
    static AiDevice GpuDevice(GpuAdapter g) => new(GpuMode.Manual, g.Index);
    static long Vram(GpuAdapter g) => HardwareInfo.GetVideoMemory(g.Index)?.UsedBytes ?? 0;
    static string Model(string id) => Path.Combine(AiTestData.ModelFolder(id), ModelCatalog.Find(id)!.Files[0].Name);
    static List<string> Photos(int n) => AiTestData.Pictures("commons-mixed", 1000).Where((_, i) => i % 7 == 0).Take(n).ToList();
    static void NeedModels(params string[] ids) { foreach (var id in ids) Skip.IfNot(AiTestData.HasModel(id), $"{id} test files not available"); Skip.IfNot(Directory.Exists(AiTestData.Sources), "sample photos not available"); }
    static GpuAdapter NeedGpu() { var g = Gpu(); Skip.If(g == null, "no graphics card"); return g!; }
    static double Cos(float[] a, float[] b) { double d = 0; for (int i = 0; i < a.Length; i++) d += a[i] * b[i]; return d; }   // vectors are L2-normalised

    [SkippableFact]
    public void Video_memory_accounting_is_available_for_the_graphics_card()
    {
        var g = NeedGpu();
        var vm = HardwareInfo.GetVideoMemory(g.Index);
        Assert.NotNull(vm); Assert.True(vm!.BudgetBytes > 256L * 1024 * 1024, $"budget {vm.BudgetBytes}"); Assert.True(vm.UsedBytes <= vm.BudgetBytes);
    }

    [SkippableFact]
    public void Dino_runs_on_the_gpu_for_real_matches_the_cpu_and_frees_video_memory_on_dispose()
    {
        NeedModels("dinov2-small"); var g = NeedGpu(); var ph = Photos(6); Skip.If(ph.Count < 4, "not enough photos");
        long before = Vram(g);
        float[][] gpuV, cpuV;
        long during;
        using (var e = new DinoEmbedder(AiSession.Create(Model("dinov2-small"), GpuDevice(g), null, DinoEmbedder.Probe)))
        {
            Assert.True(e.Session.OnGpu, "expected a GPU session, got: " + e.Session.Provider + " / " + e.Session.FallbackReason);
            Assert.Null(e.Session.FallbackReason);
            gpuV = ph.Select(p => e.Embed(p)!).ToArray();
            during = Vram(g);
            Assert.True(during - before > 50L * 1024 * 1024, $"video memory grew by only {(during - before) >> 20} MB while the model was loaded and running");
        }
        using (var e = new DinoEmbedder(AiSession.Create(Model("dinov2-small"), AiDevice.Cpu))) { Assert.Equal("CPU", e.Provider); cpuV = ph.Select(p => e.Embed(p)!).ToArray(); }
        for (int i = 0; i < ph.Count; i++) Assert.True(Cos(gpuV[i], cpuV[i]) > 0.995, $"GPU and CPU embeddings differ for photo {i}: cos {Cos(gpuV[i], cpuV[i])}");
        GC.Collect(); GC.WaitForPendingFinalizers();
        long after = Vram(g);
        Assert.True(after - before < 40L * 1024 * 1024, $"video memory not released after Dispose: before {before >> 20} MB, during {during >> 20} MB, after {after >> 20} MB");
    }

    [SkippableFact]
    public void SigLip_gpu_image_embeddings_match_the_cpu_and_text_search_ranks_correctly()
    {
        NeedModels("siglip2-b16"); var g = NeedGpu();
        var pics = AiTestData.Pictures(@"commons-similar-looking\lighthouse", 4).Concat(AiTestData.Pictures(@"commons-similar-looking\tabby-cat", 4)).Concat(AiTestData.Pictures(@"commons-similar-looking\steam-locomotive", 4)).ToList();
        Skip.If(pics.Count < 9, "not enough sample photos");
        SigLipEmbedder Make(AiDevice d) => new(AiSession.Create(Model("siglip2-b16"), d, null, SigLipEmbedder.Probe),
            () => AiSession.Create(Path.Combine(AiTestData.ModelFolder("siglip2-b16"), "text_model_int8.onnx"), AiDevice.Cpu), () => new SigLipTokenizer(Path.Combine(AiTestData.ModelFolder("siglip2-b16"), "tokenizer.json")));
        using var gpu = Make(GpuDevice(g)); using var cpu = Make(AiDevice.Cpu);
        Assert.True(gpu.VisionSession.OnGpu, gpu.VisionSession.FallbackReason); Assert.Equal("CPU", cpu.Provider);
        var gv = pics.Select(p => gpu.EmbedImage(p)!).ToList(); var cv = pics.Select(p => cpu.EmbedImage(p)!).ToList();
        for (int i = 0; i < pics.Count; i++) Assert.True(Cos(gv[i], cv[i]) > 0.995, $"GPU/CPU cosine {Cos(gv[i], cv[i])} for {Path.GetFileName(pics[i])}");
        foreach (var (query, folder) in new[] { ("a photo of a cat", "tabby-cat"), ("a lighthouse by the sea", "lighthouse"), ("a steam train", "steam-locomotive") })
        {
            var q = gpu.EmbedText(query); var best = Enumerable.Range(0, gv.Count).OrderByDescending(i => Cos(q, gv[i])).First();
            Assert.Contains(folder, pics[best]);
        }
    }

    [SkippableFact]
    public void Yolox_gpu_detections_match_the_cpu_and_find_the_cat()
    {
        NeedModels("yolox-m"); var g = NeedGpu();
        var cats = AiTestData.Pictures(@"commons-similar-looking\tabby-cat", 5).ToList(); Skip.If(cats.Count < 3, "no cat photos");
        using var gpu = new ObjectDetector(AiSession.Create(Model("yolox-m"), GpuDevice(g), null, ObjectDetector.Probe));
        using var cpu = new ObjectDetector(AiSession.Create(Model("yolox-m"), AiDevice.Cpu));
        Assert.True(gpu.Session.OnGpu, gpu.Session.FallbackReason);
        foreach (var p in cats)
        {
            var a = gpu.Detect(p)!; var b = cpu.Detect(p)!;
            Assert.Contains(a, o => o.Name is "cat" or "dog");
            Assert.True(Math.Abs(a.Count - b.Count) <= 1, $"detections differ: GPU {a.Count} CPU {b.Count}");
            Assert.Equal(b[0].Class, a[0].Class); Assert.InRange(a[0].Score - b[0].Score, -0.03f, 0.03f);
        }
    }

    [SkippableFact]
    public void Repeated_inference_does_not_leak_memory_or_video_memory()
    {
        NeedModels("dinov2-small"); var g = NeedGpu(); var ph = Photos(3); Skip.If(ph.Count < 3, "no photos");
        using var e = new DinoEmbedder(AiSession.Create(Model("dinov2-small"), GpuDevice(g), null, DinoEmbedder.Probe));
        Assert.True(e.Session.OnGpu);
        var x = Preprocess.CenterCropChw(ph[0], 256, 224, Preprocess.ImageNetMean, Preprocess.ImageNetStd)!;
        var shape = new long[] { 1, 3, 224, 224 };
        for (int i = 0; i < 20; i++) e.Session.RunFloat("pixel_values", x, shape, "last_hidden_state");   // warm-up: allocator pools settle
        var proc = Process.GetCurrentProcess();
        // The test host runs other (CPU/ffmpeg) tests at the same time, so one before/after reading of the process working set is noisy. A leak raises the *floor*:
        // compare the lowest reading of an early window with the lowest reading of a late window (a real per-run leak of even the 394 KB output would add > 100 MB over 300 runs).
        long MinWindow(int runs) { long min = long.MaxValue; for (int i = 0; i < runs; i++) { e.Session.RunFloat("pixel_values", x, shape, "last_hidden_state"); if (i % 10 == 9) { GC.Collect(); proc.Refresh(); min = Math.Min(min, proc.WorkingSet64); } } return min; }
        long vr0 = Vram(g); long early = MinWindow(100); MinWindow(100); long late = MinWindow(100);
        long vr1 = Vram(g); long ram0 = early, ram1 = late;
        Assert.True(ram1 - ram0 < 60L * 1024 * 1024, $"working set floor grew {(ram1 - ram0) >> 20} MB over 300 runs");
        Assert.True(vr1 - vr0 < 32L * 1024 * 1024, $"video memory grew {(vr1 - vr0) >> 20} MB over 300 runs");
    }

    [SkippableFact]
    public void Repeated_cpu_inference_is_stable()
    {
        NeedModels("yolox-m"); var ph = Photos(2); Skip.If(ph.Count < 2, "no photos");
        using var d = new ObjectDetector(AiSession.Create(Model("yolox-m"), AiDevice.Cpu));
        for (int i = 0; i < 5; i++) d.Detect(ph[0]);
        var p = Process.GetCurrentProcess();
        long MinWindow(int runs) { long min = long.MaxValue; for (int i = 0; i < runs; i++) { d.Detect(ph[i % 2]); if (i % 5 == 4) { GC.Collect(); p.Refresh(); min = Math.Min(min, p.WorkingSet64); } } return min; }   // floor of the working set: other tests run concurrently
        long early = MinWindow(20); MinWindow(20); long late = MinWindow(20);
        Assert.True(late - early < 100L * 1024 * 1024, $"working set floor grew {(late - early) >> 20} MB over 60 detections");
    }

    [SkippableFact]
    public void Batches_give_the_same_vectors_as_single_calls_and_skip_unreadable_pictures()
    {
        NeedModels("dinov2-small", "siglip2-b16"); var ph = Photos(4); Skip.If(ph.Count < 4, "no photos");
        var bad = Path.Combine(_dir, "broken.jpg"); Directory.CreateDirectory(_dir); File.WriteAllBytes(bad, new byte[] { 0xFF, 0xD8, 0xFF, 0x00, 1, 2, 3 });
        var list = new List<string> { ph[0], bad, ph[1], ph[2], ph[3] };
        using var dino = new DinoEmbedder(AiSession.Create(Model("dinov2-small"), AiDevice.Cpu));
        var batch = dino.EmbedBatch(list);
        Assert.Null(batch[1]);
        foreach (var i in new[] { 0, 2, 3, 4 }) Assert.True(Cos(batch[i]!, dino.Embed(list[i])!) > 0.999, "dino batch vs single");
        using var sig = new SigLipEmbedder(AiSession.Create(Model("siglip2-b16"), AiDevice.Cpu), () => AiSession.Create(Path.Combine(AiTestData.ModelFolder("siglip2-b16"), "text_model_int8.onnx"), AiDevice.Cpu), () => new SigLipTokenizer(Path.Combine(AiTestData.ModelFolder("siglip2-b16"), "tokenizer.json")));
        var sb = sig.EmbedImages(list); Assert.Null(sb[1]);
        foreach (var i in new[] { 0, 2, 3, 4 }) Assert.True(Cos(sb[i]!, sig.EmbedImage(list[i])!) > 0.999, "siglip batch vs single");
        Assert.All(new[] { 0, 2, 3, 4 }, i => Assert.Equal(1.0, Math.Sqrt(sb[i]!.Sum(v => v * v)), 3));
    }

    [SkippableFact]
    public void A_gpu_failure_during_work_continues_on_the_cpu_with_the_same_result()
    {
        NeedModels("dinov2-small"); var g = NeedGpu(); var ph = Photos(2); Skip.If(ph.Count < 2, "no photos");
        using var e = new DinoEmbedder(AiSession.Create(Model("dinov2-small"), GpuDevice(g), null, DinoEmbedder.Probe));
        Assert.True(e.Session.OnGpu); var v0 = e.Embed(ph[0])!;
        e.Session.SimulateGpuFailureOnNextRun();
        var v1 = e.Embed(ph[0])!;                                    // the failed call is repeated on the CPU
        Assert.Equal("CPU", e.Provider); Assert.Contains("GPU failed", e.Session.FallbackReason);
        Assert.True(Cos(v0, v1) > 0.995);
        Assert.True(Cos(e.Embed(ph[1])!, e.Embed(ph[1])!) > 0.9999);  // keeps working afterwards
        Assert.False(e.Session.OnGpu);
    }

    [SkippableFact]
    public void Gpu_runs_from_many_threads_are_serialised_and_stay_correct()
    {
        NeedModels("dinov2-small"); var g = NeedGpu(); var ph = Photos(6); Skip.If(ph.Count < 4, "no photos");
        using var e = new DinoEmbedder(AiSession.Create(Model("dinov2-small"), GpuDevice(g), null, DinoEmbedder.Probe));
        var expect = ph.Select(p => e.Embed(p)!).ToArray();
        var errors = 0; var bad = 0;
        Parallel.For(0, 48, new ParallelOptions { MaxDegreeOfParallelism = 12 }, i =>
        {
            try { var v = e.Embed(ph[i % ph.Count])!; if (Cos(v, expect[i % ph.Count]) < 0.999) Interlocked.Increment(ref bad); }
            catch { Interlocked.Increment(ref errors); }
        });
        Assert.Equal(0, errors); Assert.Equal(0, bad); Assert.True(e.Session.OnGpu);
    }

    [SkippableFact]
    public void Missing_corrupt_or_truncated_model_files_fail_cleanly_and_recover()
    {
        NeedModels("yolox-m"); Directory.CreateDirectory(_dir);
        Assert.Throws<FileNotFoundException>(() => AiSession.Create(Path.Combine(_dir, "nothing.onnx"), AiDevice.Cpu));
        var src = Model("yolox-m");
        var trunc = Path.Combine(_dir, "truncated.onnx"); using (var s = File.OpenRead(src)) using (var o = File.Create(trunc)) { var b = new byte[1 << 20]; s.ReadExactly(b); o.Write(b); }
        Assert.ThrowsAny<Exception>(() => AiSession.Create(trunc, AiDevice.Cpu));
        var garbage = Path.Combine(_dir, "garbage.onnx"); File.WriteAllBytes(garbage, Enumerable.Range(0, 5000).Select(i => (byte)(i * 31)).ToArray());
        Assert.ThrowsAny<Exception>(() => AiSession.Create(garbage, AiDevice.Auto));       // also with a GPU request: no crash, a clear exception
        // the store notices damage before a model is ever loaded, and a re-import repairs it
        var store = AiTestData.InstallInto(Path.Combine(_dir, "store"), "yolox-m");
        Assert.True(store.State("yolox-m", verifyHash: true).Installed);
        var file = store.PathOf("yolox-m", "yolox_m.onnx");
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Write)) { fs.Position = 5000; fs.WriteByte(0x7E); fs.WriteByte(0x11); }   // same size, flipped bytes
        Assert.True(store.State("yolox-m").Installed); Assert.False(store.State("yolox-m", verifyHash: true).Installed);
        File.Delete(file); Assert.False(store.IsInstalled("yolox-m"));
        store.Import("yolox-m", AiTestData.ModelFolder("yolox-m")); Assert.True(store.State("yolox-m", verifyHash: true).Installed);
        using var det = new ObjectDetector(AiSession.Create(file, AiDevice.Cpu)); Assert.NotNull(det);
    }

    [SkippableFact]
    public void Unreadable_pictures_return_null_and_never_throw_for_every_model()
    {
        NeedModels("dinov2-small", "yolox-m", "yunet"); Directory.CreateDirectory(_dir);
        var broken = Path.Combine(_dir, "broken.jpg"); File.WriteAllBytes(broken, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 1, 2, 3, 4 });
        var empty = Path.Combine(_dir, "empty.jpg"); File.WriteAllBytes(empty, Array.Empty<byte>());
        var missing = Path.Combine(_dir, "gone.jpg");
        using var dino = new DinoEmbedder(AiSession.Create(Model("dinov2-small"), AiDevice.Cpu));
        using var obj = new ObjectDetector(AiSession.Create(Model("yolox-m"), AiDevice.Cpu));
        var face = new FaceDetector(Model("yunet"));
        foreach (var p in new[] { broken, empty, missing }) { Assert.Null(dino.Embed(p)); Assert.Null(obj.Detect(p)); Assert.Null(face.Detect(p)); }
    }

    [SkippableFact]
    public void Installed_models_in_the_app_data_folder_are_complete_and_load_on_the_gpu()
    {
        var store = new ModelStore(DupScout.Core.Infrastructure.AppPaths.ModelDir);
        Skip.IfNot(ModelCatalog.All.All(m => store.IsInstalled(m.Id)), "models are not installed in the app data folder on this machine");
        foreach (var m in ModelCatalog.All) Assert.True(store.State(m.Id, verifyHash: true).Installed, m.Id + " damaged");
        var g = Gpu(); Skip.If(g == null, "no graphics card");
        using var d = new DinoEmbedder(AiSession.Create(store.PathOf("dinov2-small", "model.onnx"), GpuDevice(g!), null, DinoEmbedder.Probe));
        Assert.True(d.Session.OnGpu);
    }

    /// <summary>
    /// Same claim as the test above, against the test-data models (read in place: the test-data folder has the models-folder layout) instead of the user's installed app data, which a test
    /// should not read and which is not there on a build machine. Hash-checks every catalogue model, then loads DINOv2 on the graphics card.
    /// </summary>
    [SkippableFact]
    public void Test_data_models_are_complete_and_load_on_the_gpu()
    {
        NeedModels(ModelCatalog.All.Select(m => m.Id).ToArray());
        var store = new ModelStore(AiTestData.Models);
        foreach (var m in ModelCatalog.All) Assert.True(store.State(m.Id, verifyHash: true).Installed, m.Id + " damaged");      // State never writes into the folder; Verify would
        var g = NeedGpu();
        using var d = new DinoEmbedder(AiSession.Create(Model("dinov2-small"), GpuDevice(g), null, DinoEmbedder.Probe));
        Assert.True(d.Session.OnGpu, "expected a GPU session, got: " + d.Session.Provider + " / " + d.Session.FallbackReason);
    }

    // ---- the video-memory guard (no models or GPU needed) ----

    [Fact]
    public void Guard_unloads_the_least_recently_used_model_when_a_new_one_does_not_fit()
    {
        long free = 1000; var unloaded = new List<string>();
        var guard = new GpuMemoryGuard(() => free);
        Assert.True(guard.TryReserve("a", 300, () => { unloaded.Add("a"); free += 300; }));
        free -= 300;
        Assert.True(guard.TryReserve("b", 300, () => { unloaded.Add("b"); free += 300; })); free -= 300;
        guard.Touch("a");                                                  // b is now the least recently used
        Assert.True(guard.TryReserve("c", 500, () => { unloaded.Add("c"); free += 500; }));   // needs 500*1.25 = 625 > free 400
        Assert.Equal(new[] { "b" }, unloaded);
        Assert.Equal(new[] { "a", "c" }, guard.LoadedIds.OrderBy(x => x).ToArray());
    }

    [Fact]
    public void Guard_refuses_a_model_that_cannot_fit_even_when_everything_else_is_unloaded()
    {
        long free = 500; var guard = new GpuMemoryGuard(() => free); int unloads = 0;
        Assert.True(guard.TryReserve("small", 100, () => { unloads++; free += 100; })); free -= 100;
        Assert.False(guard.TryReserve("huge", 2000, () => { }));          // the CPU must be used for it
        Assert.Equal(1, unloads);                                         // everything evictable was evicted before giving up
        Assert.DoesNotContain("huge", guard.LoadedIds);
    }

    [Fact]
    public void Guard_registration_is_replaced_not_duplicated_and_release_forgets_it()
    {
        var guard = new GpuMemoryGuard(() => long.MaxValue);
        guard.TryReserve("m", 100, () => { }); guard.TryReserve("m", 150, () => { });
        Assert.Equal(150, guard.RegisteredBytes); Assert.Single(guard.LoadedIds);
        guard.Release("m"); Assert.Equal(0, guard.RegisteredBytes);
    }

    [SkippableFact]
    public async Task Photo_intelligence_on_the_gpu_accounts_for_video_memory_releases_it_and_serves_the_second_pass_from_cache()
    {
        NeedModels("dinov2-small", "siglip2-b16", "yolox-m"); var g = NeedGpu();
        var roots = new[] { "lighthouse", "tabby-cat" }.Select(f => Path.Combine(AiTestData.Sources, "commons-similar-looking", f)).Where(Directory.Exists).ToList(); Skip.If(roots.Count < 2, "sample folders missing");
        var store = AiTestData.InstallInto(Path.Combine(_dir, "pi"), "dinov2-small", "siglip2-b16", "yolox-m");
        using var env = new DupScout.Tests.Engine.TestEnv();
        using var pi = new PhotoIntelligence(env.Store, store, DupScout.Core.Infrastructure.NullLog.Instance, new DupScout.Core.Infrastructure.ToolLocator(null)) { Device = GpuDevice(g) };
        long before = Vram(g);
        var perf = new PerformanceSettings { Mode = PerformanceMode.Custom, Threads = 6 };   // several workers: GPU calls are serialised inside the session
        var sum = await pi.IndexAsync(roots, new IndexOptions(true, true, true, false), perf, null, CancellationToken.None);
        Assert.Equal(0, sum.Failed); Assert.Equal(3, sum.Engines.Count(e => e.Contains("GPU (DirectML")));
        var (bytes, models) = pi.GpuAccounting();
        Assert.Equal(new[] { "dinov2-small", "siglip2-b16", "yolox-m" }, models.OrderBy(x => x).ToArray());
        Assert.Equal((long)ModelCatalog.All.Where(m => models.Contains(m.Id)).Sum(m => (long)m.VramMb) * 1048576, bytes);
        long during = Vram(g);
        Assert.True(during - before > 300L * 1024 * 1024, $"video memory in use grew by {(during - before) >> 20} MB with three models loaded");
        // measured sizes in the catalogue must not under-state what the models really take (allow 25 % + 80 MB for allocator pools)
        Assert.True(during - before < bytes * 1.25 + 80L * 1048576, $"catalogue VRAM estimate {bytes >> 20} MB is too low: measured {(during - before) >> 20} MB");
        pi.ReleaseEngines(); GC.Collect(); GC.WaitForPendingFinalizers();
        Assert.Equal(0, pi.GpuAccounting().Bytes);
        Assert.True(Vram(g) - before < 60L * 1024 * 1024, $"video memory not released: {(Vram(g) - before) >> 20} MB still in use");
        var second = await pi.IndexAsync(roots, new IndexOptions(true, true, true, false), perf, null, CancellationToken.None);
        Assert.Equal(0, second.NewlyAnalysed);
    }

    [SkippableFact]
    public async Task With_a_small_video_memory_ceiling_the_least_recently_used_model_is_unloaded_and_everything_still_completes()
    {
        NeedModels("dinov2-small", "siglip2-b16", "yolox-m"); var g = NeedGpu();
        var roots = new[] { "lighthouse", "tabby-cat" }.Select(f => Path.Combine(AiTestData.Sources, "commons-similar-looking", f)).Where(Directory.Exists).ToList(); Skip.If(roots.Count < 2, "sample folders missing");
        var store = AiTestData.InstallInto(Path.Combine(_dir, "pi2"), "dinov2-small", "siglip2-b16", "yolox-m");
        using var env = new DupScout.Tests.Engine.TestEnv();
        using var pi = new PhotoIntelligence(env.Store, store, DupScout.Core.Infrastructure.NullLog.Instance, new DupScout.Core.Infrastructure.ToolLocator(null)) { Device = GpuDevice(g), VideoMemoryLimitBytes = 1000L * 1048576 };
        var sum = await pi.IndexAsync(roots, new IndexOptions(true, true, true, false), new PerformanceSettings { Mode = PerformanceMode.Custom, Threads = 4 }, null, CancellationToken.None);
        Assert.Equal(0, sum.Failed);
        var (bytes, models) = pi.GpuAccounting();
        Assert.True(bytes <= 1000L * 1048576, $"{bytes >> 20} MB registered above the 1000 MB ceiling");
        Assert.DoesNotContain("dinov2-small", models);                                        // the oldest one made room (200 + 450 + 380 MB, each with a 25 % margin, does not fit in 1000 MB)
        Assert.Contains("yolox-m", models);
        var cat = Directory.GetFiles(roots[1]).First();
        Assert.NotEmpty(pi.SimilarTo(cat, roots, top: 3, minCosine: 0f));                      // a query that needs the unloaded model loads it again (unloading another)
        Assert.True(pi.GpuAccounting().Bytes <= 1000L * 1048576);
    }

    [Fact]
    public void Catalogue_has_measured_memory_figures_and_pinned_download_urls()
    {
        foreach (var m in ModelCatalog.All)
        {
            Assert.True(m.RamMb > 0, m.Id + " RAM figure missing");
            if (m.Role is not (ModelRole.Faces or ModelRole.FaceRecognition)) Assert.True(m.VramMb > 0, m.Id + " video memory figure missing (the memory guard needs it)");
            Assert.DoesNotContain("see docs", m.Speed);
            foreach (var f in m.Files)
            {
                Assert.StartsWith("https://", f.Url); Assert.DoesNotContain("/resolve/main/", f.Url);   // pinned to a commit or a release tag, so the checksum stays valid
                Assert.Matches("^[0-9a-f]{64}$", f.Sha256);
            }
        }
    }
}
