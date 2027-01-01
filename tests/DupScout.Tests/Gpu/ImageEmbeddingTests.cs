using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Embeddings;
using DupScout.Core.Hardware;
using DupScout.Core.Models;
using DupScout.Tests.Engine;
using Xunit.Abstractions;

namespace DupScout.Tests.Gpu;

[Collection("EmbeddingConfig")]
public class ImageEmbeddingTests : IClassFixture<GpuFixture>
{
    private readonly GpuFixture _fx;
    private readonly ITestOutputHelper _out;
    public ImageEmbeddingTests(GpuFixture fx, ITestOutputHelper o) { _fx = fx; _out = o; GpuFixture.Reset(); }

    private string Img(string name, BitmapSourceKind kind, int seed, double scale = 1, int q = 70)
    {
        var p = Path.Combine(_fx.Dir, name);
        if (File.Exists(p)) return p;
        var s = TestImages.Scene(seed);
        if (scale != 1) s = TestImages.Scale(s, scale);
        if (kind == BitmapSourceKind.Png) TestImages.SavePng(s, p); else TestImages.SaveJpeg(s, p, q);
        return p;
    }
    private enum BitmapSourceKind { Png, Jpeg }

    [Fact]
    public void Inert_without_a_model_and_onnxruntime_is_not_touched()
    {
        var a = new ImageEmbeddingAnalyzer();
        Assert.Equal("image-embed", a.Kind); Assert.Equal(FileCategory.Image, a.Category);
        EmbeddingConfig.ModelPath = null;
        Assert.False(a.Supports(".jpg")); Assert.Equal(1, a.Version);
        EmbeddingConfig.ModelPath = Path.Combine(_fx.Dir, "missing.onnx");
        Assert.False(a.Supports(".jpg"));
        Assert.Null(a.Extract(GpuFixture.Input(Img("inert.png", BitmapSourceKind.Png, 1)), default));
        Assert.Contains(AnalyzerRegistry.Discover(), x => x is ImageEmbeddingAnalyzer);
        EmbeddingConfig.ModelPath = _fx.SmallModel;
        Assert.True(a.Supports(".jpg")); Assert.False(a.Supports(".pdf")); Assert.NotEqual(1, a.Version);
    }

    [SkippableFact]
    public void Onnxruntime_is_not_loaded_by_discovery_and_inert_scan_path()
    {
        Skip.If(AppDomain.CurrentDomain.GetAssemblies().Any(x => x.GetName().Name == "Microsoft.ML.OnnxRuntime"), "another test already loaded onnxruntime in this process");
        var a = AnalyzerRegistry.Discover().OfType<ImageEmbeddingAnalyzer>().Single();
        Assert.False(a.Supports(".png"));
        Assert.Null(a.Extract(GpuFixture.Input(Img("inert2.png", BitmapSourceKind.Png, 1)), default));
        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), x => x.GetName().Name == "Microsoft.ML.OnnxRuntime");
    }

    [Fact]
    public void Cpu_similarity_ordering_identical_resized_unrelated()
    {
        EmbeddingConfig.ModelPath = _fx.SmallModel; EmbeddingConfig.Mode = GpuMode.Off;
        var a = new ImageEmbeddingAnalyzer();
        var orig = GpuFixture.Embed(a, Img("o.png", BitmapSourceKind.Png, 10))!;
        var same = GpuFixture.Embed(a, Img("o.png", BitmapSourceKind.Png, 10))!;
        var resized = GpuFixture.Embed(a, Img("o_half.jpg", BitmapSourceKind.Jpeg, 10, 0.5, 60))!;
        var recomp = GpuFixture.Embed(a, Img("o_q30.jpg", BitmapSourceKind.Jpeg, 10, 1, 30))!;
        var other = GpuFixture.Embed(a, Img("x.png", BitmapSourceKind.Png, 99))!;
        Assert.Equal(512, orig.Length);
        double cSame = GpuFixture.Cos(orig, same), cRes = GpuFixture.Cos(orig, resized), cRec = GpuFixture.Cos(orig, recomp), cOther = GpuFixture.Cos(orig, other);
        _out.WriteLine($"same={cSame:F5} resized={cRes:F5} recompressed={cRec:F5} unrelated={cOther:F5}  provider={EmbeddingConfig.ActiveProvider}");
        Assert.True(cSame > 0.9999); Assert.True(cRes > 0.97); Assert.True(cRec > 0.97);
        Assert.True(cOther < cRes - 0.03, "unrelated must score clearly lower than a resized copy");
        Assert.Equal("CPU", EmbeddingConfig.ActiveProvider);
        Assert.True(Math.Abs(GpuFixture.Cos(orig, orig) - 1) < 1e-3);
    }

    [Fact]
    public void Corrupt_and_non_images_return_null_without_throwing()
    {
        EmbeddingConfig.ModelPath = _fx.SmallModel; EmbeddingConfig.Mode = GpuMode.Off;
        var bad = Path.Combine(_fx.Dir, "bad.jpg"); File.WriteAllBytes(bad, new byte[2000]);
        Assert.Null(new ImageEmbeddingAnalyzer().Extract(GpuFixture.Input(bad), default));
    }

    [Fact]
    public void Broken_model_file_is_skipped_not_fatal()
    {
        var junk = Path.Combine(_fx.Dir, "junk.onnx"); File.WriteAllBytes(junk, new byte[] { 1, 2, 3, 4, 5 });
        EmbeddingConfig.ModelPath = junk; EmbeddingConfig.Mode = GpuMode.Auto;
        var a = new ImageEmbeddingAnalyzer();
        Assert.True(a.Supports(".png"));
        Assert.Null(a.Extract(GpuFixture.Input(Img("j.png", BitmapSourceKind.Png, 3)), default));
        Assert.Null(a.Extract(GpuFixture.Input(Img("j.png", BitmapSourceKind.Png, 3)), default));   // cached failure, no reload storm
    }

    [Fact]
    public void Fixed_batch_model_is_padded_and_agrees_with_dynamic_model()
    {
        using var fixedE = OnnxEmbedder.Create(_fx.FixedBatchModel, GpuMode.Off, 0);
        using var dynE = OnnxEmbedder.Create(_fx.SmallModel, GpuMode.Off, 0);
        Assert.Equal(4, fixedE.MaxBatch); Assert.Equal(64, dynE.InputWidth);
        var imgs = Enumerable.Range(0, 6).Select(i => Pre(i)).ToList();
        var f = fixedE.Embed(imgs); var d = dynE.Embed(imgs);
        Assert.Equal(6, f.Length);
        for (int i = 0; i < 6; i++) Assert.True(GpuFixture.Cos(f[i], d[i]) > 0.9999);
        // model weights are identical (same seed) so batch=1 / batch=6 must agree too
        Assert.True(GpuFixture.Cos(dynE.Embed(new[] { imgs[3] })[0], d[3]) > 0.9999);
    }

    private static float[] Pre(int seed)
    {
        var rnd = new Random(seed); var rgb = new byte[64 * 64 * 3]; rnd.NextBytes(rgb);
        return EmbeddingImage.ToChw(rgb, 64, 64, true, EmbeddingConfig.Mean, EmbeddingConfig.Std);
    }

    [SkippableFact]
    public void Cpu_and_directml_embeddings_agree_on_every_adapter()
    {
        var gpus = HardwareInfo.GetGpus().Where(g => !g.IsSoftware && g.Index >= 0).ToList();
        Skip.If(gpus.Count == 0, "no DXGI hardware adapter");
        var imgs = Enumerable.Range(0, 20).Select(Pre).ToList();
        using var cpu = OnnxEmbedder.Create(_fx.SmallModel, GpuMode.Off, 0);
        var want = cpu.Embed(imgs);
        int tested = 0;
        foreach (var g in gpus)
        {
            if (!_fx.DmlWorks(g.Index)) { _out.WriteLine($"adapter #{g.Index} {g.Name}: DirectML session failed (skipped)"); continue; }
            using var e = OnnxEmbedder.Create(_fx.SmallModel, GpuMode.Manual, g.Index);
            var got = e.Embed(imgs);
            double worst = 1, maxAbs = 0;
            for (int i = 0; i < imgs.Count; i++) { worst = Math.Min(worst, GpuFixture.Cos(want[i], got[i])); for (int k = 0; k < want[i].Length; k++) maxAbs = Math.Max(maxAbs, Math.Abs(want[i][k] - got[i][k])); }
            _out.WriteLine($"{e.Provider}: min cosine vs CPU={worst:F6}, max abs diff={maxAbs:E2}");
            Assert.True(worst > 0.999 && maxAbs < 5e-3);
            tested++;
        }
        Skip.If(tested == 0, "DirectML not usable on this machine");
    }

    [SkippableFact]
    public void Auto_and_manual_modes_pick_directml_when_available_and_fall_back_otherwise()
    {
        Skip.If(_fx.DmlAdapter == null || !_fx.DmlWorks(_fx.DmlAdapter.Value), "no usable DirectML device");
        EmbeddingConfig.ModelPath = _fx.SmallModel; EmbeddingConfig.Mode = GpuMode.Auto;
        Assert.NotNull(GpuFixture.Embed(new ImageEmbeddingAnalyzer(), Img("m.png", BitmapSourceKind.Png, 5)));
        Assert.StartsWith("DirectML", EmbeddingConfig.ActiveProvider);
        EmbeddingConfig.Mode = GpuMode.Manual; EmbeddingConfig.AdapterIndex = 37;      // nonexistent adapter => CPU fallback, still works
        Assert.NotNull(GpuFixture.Embed(new ImageEmbeddingAnalyzer(), Img("m.png", BitmapSourceKind.Png, 5)));
        Assert.Equal("CPU", EmbeddingConfig.ActiveProvider);
    }

    [Fact]
    public void Single_caller_does_not_wait_for_the_batch_window_and_cancellation_is_honoured()
    {
        EmbeddingConfig.ModelPath = _fx.SmallModel; EmbeddingConfig.Mode = GpuMode.Off; EmbeddingConfig.BatchWaitMs = 5000;   // would take 5 s if a lone caller waited
        var a = new ImageEmbeddingAnalyzer(); var p = Img("s.png", BitmapSourceKind.Png, 8);
        Assert.NotNull(GpuFixture.Embed(a, p));                                  // warm-up (model load)
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.NotNull(GpuFixture.Embed(a, p));
        Assert.True(sw.ElapsedMilliseconds < 2000, $"lone Extract took {sw.ElapsedMilliseconds} ms");
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => a.Extract(GpuFixture.Input(p), cts.Token));
        using var cts2 = new CancellationTokenSource(TimeSpan.FromMilliseconds(1));
        var t = Task.Run(() => { try { GpuFixture.Embed(a, p, cts2.Token); } catch (OperationCanceledException) { } });
        Assert.True(t.Wait(10_000), "cancelled Extract must not hang");
    }

    [Fact]
    public void Sixty_four_concurrent_extracts_are_micro_batched_and_correct()
    {
        EmbeddingConfig.ModelPath = _fx.SmallModel; EmbeddingConfig.Mode = GpuMode.Off; EmbeddingConfig.MaxBatch = 16;
        var a = new ImageEmbeddingAnalyzer();
        var paths = Enumerable.Range(0, 64).Select(i => Img($"c{i % 16}.png", BitmapSourceKind.Png, 100 + i % 16)).ToArray();   // 16 distinct images x 4
        var expect = Enumerable.Range(0, 16).Select(i => GpuFixture.Embed(a, paths[i])!).ToArray();                              // single-shot reference
        long b0 = EmbeddingConfig.BatchesRun, i0 = EmbeddingConfig.ImagesEmbedded;
        var results = new float[64][]; var gate = new ManualResetEventSlim();
        var threads = Enumerable.Range(0, 64).Select(i => { var th = new Thread(() => { gate.Wait(); results[i] = GpuFixture.Embed(a, paths[i])!; }) { IsBackground = true }; th.Start(); return th; }).ToList();
        gate.Set();
        foreach (var th in threads) Assert.True(th.Join(30_000), "deadlock?");
        long batches = EmbeddingConfig.BatchesRun - b0, images = EmbeddingConfig.ImagesEmbedded - i0;
        _out.WriteLine($"64 concurrent extracts -> {batches} inference calls ({images} images)");
        Assert.Equal(64, images);
        Assert.True(batches < 64 && batches >= 4, $"expected batching, got {batches} calls");
        for (int i = 0; i < 64; i++) Assert.True(GpuFixture.Cos(results[i], expect[i % 16]) > 0.9999, $"result {i} mismatched");
    }

    [Fact]
    public async Task End_to_end_scan_groups_resized_copies_as_Similar_and_reuses_cache()
    {
        EmbeddingConfig.ModelPath = _fx.SmallModel; EmbeddingConfig.Mode = GpuMode.Off;
        using var e = new TestEnv(new IContentAnalyzer[] { new ImageEmbeddingAnalyzer() });
        TestImages.SavePng(TestImages.Scene(21), Path.Combine(e.Files, "a.png"));
        TestImages.SaveJpeg(TestImages.Scale(TestImages.Scene(21), 0.5), Path.Combine(e.Files, "a_small.jpg"), 60);
        TestImages.SavePng(TestImages.Scene(77), Path.Combine(e.Files, "b.png"));
        TestImages.SavePng(TestImages.Scene(78), Path.Combine(e.Files, "c.png"));
        var (s, groups) = await e.Scan();
        var g = Assert.Single(groups);
        Assert.True(g.NeedsReview);
        Assert.Equal(new[] { "a.png", "a_small.jpg" }, g.Members.Select(m => m.File.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.All(g.Members.Where(m => m.Score != null), m => { Assert.Equal("Similar", m.Relation); Assert.Equal("ONNX embedding (cosine)", m.Method); });
        long before = EmbeddingConfig.ImagesEmbedded;
        var (_, groups2) = await e.Scan();
        Assert.Single(groups2);
        Assert.Equal(before, EmbeddingConfig.ImagesEmbedded);               // second scan: features came from the cache
    }
}
