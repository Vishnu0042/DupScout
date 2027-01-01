using System.Diagnostics;
using System.Text;
using DupScout.Core.Analysis.Embeddings;
using DupScout.Core.Hardware;
using DupScout.Core.Models;
using Xunit.Abstractions;

namespace DupScout.Tests.Gpu;

/// <summary>Measures, never asserts on speed: a GPU is allowed to lose. Numbers go to the test output and %TEMP%\dupscout-gpu-bench.txt.</summary>
[Collection("EmbeddingConfig")]
public class EmbeddingBenchmarkTests : IClassFixture<GpuFixture>
{
    private const int Images = 500;
    private readonly GpuFixture _fx;
    private readonly ITestOutputHelper _out;
    public EmbeddingBenchmarkTests(GpuFixture fx, ITestOutputHelper o) { _fx = fx; _out = o; GpuFixture.Reset(); }

    [SkippableFact]
    public void Throughput_cpu_vs_directml_over_500_synthetic_images()
    {
        var log = new StringBuilder();
        void P(string s) { _out.WriteLine(s); log.AppendLine(s); }
        P(HardwareInfo.Describe());
        P($"model: 4x(conv3x3 s2)+relu, 224x224 input, 512-d output; {Images} images; times are wall-clock incl. warm-up excluded");

        var gpus = HardwareInfo.GetGpus().Where(g => !g.IsSoftware && g.Index >= 0 && _fx.DmlWorks(g.Index, _fx.HeavyModel)).ToList();
        var configs = new List<(string Name, GpuMode Mode, int Adapter)> { ("CPU", GpuMode.Off, 0) };
        configs.AddRange(gpus.Select(g => ($"DirectML #{g.Index} {g.Name}", GpuMode.Manual, g.Index)));

        // distinct synthetic inputs (cycled) so the pure-inference numbers exclude image decoding
        var rnd = new Random(1); var pool = new float[48][];
        for (int i = 0; i < pool.Length; i++) { var rgb = new byte[224 * 224 * 3]; rnd.NextBytes(rgb); pool[i] = EmbeddingImage.ToChw(rgb, 224, 224, true, EmbeddingConfig.Mean, EmbeddingConfig.Std); }

        P("-- pure inference (preprocessed tensors) --");
        var inferRate = new Dictionary<string, double>();
        foreach (var (name, mode, adapter) in configs)
        {
            using var e = OnnxEmbedder.Create(_fx.HeavyModel, mode, adapter);
            e.Embed(pool.Take(16).ToList());                                  // warm-up (kernel compile / first-run allocations)
            foreach (var bs in new[] { 1, 16 })
            {
                var sw = Stopwatch.StartNew();
                for (int done = 0; done < Images; done += bs)
                    e.Embed(Enumerable.Range(done, Math.Min(bs, Images - done)).Select(i => pool[i % pool.Length]).ToList());
                sw.Stop();
                double ips = Images / sw.Elapsed.TotalSeconds;
                inferRate[$"{name}|{bs}"] = ips;
                P($"{name,-45} batch {bs,2}: {sw.Elapsed.TotalSeconds,6:F2} s  {ips,8:F1} img/s");
            }
        }

        P("-- pure inference, ResNet-50-scale model (~4.6 GMAC/image), 200 images --");
        var gpool = pool.Take(32).ToList();
        foreach (var (name, mode, adapter) in configs)
        {
            using var e = OnnxEmbedder.Create(_fx.ResNetScaleModel, mode, adapter);
            e.Embed(gpool.Take(16).ToList());
            foreach (var bs in new[] { 1, 16 })
            {
                const int n = 200; var sw = Stopwatch.StartNew();
                for (int done = 0; done < n; done += bs)
                    e.Embed(Enumerable.Range(done, Math.Min(bs, n - done)).Select(i => gpool[i % gpool.Count]).ToList());
                sw.Stop();
                P($"{name,-45} batch {bs,2}: {sw.Elapsed.TotalSeconds,6:F2} s  {n / sw.Elapsed.TotalSeconds,8:F1} img/s");
            }
        }

        P("-- end to end: Extract() on 500 JPEG files (WIC decode + preprocessing + micro-batched inference), 8 caller threads --");
        var dir = Path.Combine(_fx.Dir, "bench"); Directory.CreateDirectory(dir);
        var files = new string[Images];
        var baseImgs = Enumerable.Range(0, 25).Select(i => TestImages.Scene(1000 + i, 512)).ToArray();
        for (int i = 0; i < Images; i++) { files[i] = Path.Combine(dir, $"i{i}.jpg"); TestImages.SaveJpeg(baseImgs[i % 25], files[i], 80 - i % 7); }
        foreach (var (mname, model, nFiles) in new[] { ("small-ish", _fx.HeavyModel, Images), ("ResNet-scale", _fx.ResNetScaleModel, 200) })
        foreach (var (name, mode, adapter) in configs)
        {
            EmbeddingConfig.ReleaseResources();
            EmbeddingConfig.ModelPath = model; EmbeddingConfig.Mode = mode; EmbeddingConfig.AdapterIndex = adapter; EmbeddingConfig.MaxBatch = 16;
            var a = new ImageEmbeddingAnalyzer();
            GpuFixture.Embed(a, files[0]);                                    // warm-up + model load
            long b0 = EmbeddingConfig.BatchesRun;
            var sw = Stopwatch.StartNew();
            Parallel.ForEach(files.Take(nFiles), new ParallelOptions { MaxDegreeOfParallelism = 8 }, f => Assert.NotNull(GpuFixture.Embed(a, f)));
            sw.Stop();
            P($"[{mname}] {name,-45} {sw.Elapsed.TotalSeconds,6:F2} s  {nFiles / sw.Elapsed.TotalSeconds,8:F1} files/s  ({EmbeddingConfig.BatchesRun - b0} inference calls, provider: {EmbeddingConfig.ActiveProvider})");
        }
        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "dupscout-gpu-bench.txt"), log.ToString()); } catch { }
        Skip.If(gpus.Count == 0, "no usable DirectML adapter: only CPU was measured");
    }
}
