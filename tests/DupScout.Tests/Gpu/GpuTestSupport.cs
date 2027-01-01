using System.Windows.Media;
using System.Windows.Media.Imaging;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Embeddings;
using DupScout.Core.Hardware;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Tests.Gpu;

/// <summary>EmbeddingConfig is process-wide static: every test class touching it joins this collection (serial).</summary>
[CollectionDefinition("EmbeddingConfig")]
public sealed class EmbeddingConfigCollection { }

/// <summary>Temp folder holding generated models and images; resets EmbeddingConfig afterwards.</summary>
public sealed class GpuFixture : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "dupscout-gpu-" + Guid.NewGuid().ToString("N")[..8]);
    public string SmallModel { get; }      // 64x64 input, 3 convs, 4x4 pooled grid -> 512-d
    public string HeavyModel { get; }      // 224x224 input, 4 convs (~180 MMAC/image), 2x2 pooled grid -> 512-d
    public string ResNetScaleModel { get; } // 224x224, ~4.6 GMAC/image (comparable to ResNet-50 / ViT-B), 512-d
    public string FixedBatchModel { get; } // batch dim fixed at 4
    public int? DmlAdapter { get; }

    public GpuFixture()
    {
        Directory.CreateDirectory(Dir);
        SmallModel = Path.Combine(Dir, "small.onnx");
        File.WriteAllBytes(SmallModel, OnnxModelBuilder.ConvNet(64, new[] { 16, 32, 32 }, 2));
        HeavyModel = Path.Combine(Dir, "heavy.onnx");
        File.WriteAllBytes(HeavyModel, OnnxModelBuilder.ConvNet(224, new[] { 32, 64, 128, 128 }, 7, seed: 2));
        ResNetScaleModel = Path.Combine(Dir, "resnetscale.onnx");
        File.WriteAllBytes(ResNetScaleModel, OnnxModelBuilder.ConvNet(224, new[] { 64, 128, 256, 256, 512 }, 0, seed: 3, strides: new[] { 2, 1, 2, 1, 2 }));
        FixedBatchModel = Path.Combine(Dir, "fixed4.onnx");
        File.WriteAllBytes(FixedBatchModel, OnnxModelBuilder.ConvNet(64, new[] { 16, 32, 32 }, 2, fixedBatch: 4));
        DmlAdapter = HardwareInfo.PickBestGpu()?.Index;
        Reset();
    }

    public static void Reset()
    {
        EmbeddingConfig.ReleaseResources();
        EmbeddingConfig.ModelPath = null; EmbeddingConfig.Mode = GpuMode.Off; EmbeddingConfig.AdapterIndex = 0;
        EmbeddingConfig.MinCosine = 0.92; EmbeddingConfig.MaxBatch = 16; EmbeddingConfig.BatchWaitMs = 20;
    }

    /// <summary>True if a DirectML session can really be created for this adapter (driver, DLLs, device).</summary>
    public bool DmlWorks(int adapter, string? model = null)
    {
        try { using var e = OnnxEmbedder.Create(model ?? SmallModel, GpuMode.Manual, adapter); return e.Provider.StartsWith("DirectML"); }
        catch { return false; }
    }

    public void Dispose() { Reset(); try { Directory.Delete(Dir, true); } catch { } }

    public static AnalysisInput Input(string path) => new()
    {
        File = new FileRecord { Id = 1, Path = path, Extension = Path.GetExtension(path).ToLowerInvariant(), Size = new FileInfo(path).Length, Category = FileCategory.Image },
        Tools = new ToolLocator(), Log = NullLog.Instance, Limits = new PerformanceSettings().Resolve()
    };

    public static float[]? Embed(ImageEmbeddingAnalyzer a, string path, CancellationToken ct = default)
    {
        var r = a.Extract(Input(path), ct);
        return r == null ? null : EmbeddingBlob.Decode(r.Data);
    }

    public static double Cos(float[] a, float[] b)
    {
        double d = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++) { d += (double)a[i] * b[i]; na += (double)a[i] * a[i]; nb += (double)b[i] * b[i]; }
        return d / Math.Sqrt(na * nb);
    }
}

/// <summary>Deterministic synthetic "photos": smooth random colour fields plus mild noise.</summary>
public static class TestImages
{
    public static BitmapSource Scene(int seed, int size = 256)
    {
        var r = new Random(seed); const int g = 6;
        var lat = new double[g, g, 3];
        for (int y = 0; y < g; y++) for (int x = 0; x < g; x++) for (int c = 0; c < 3; c++) lat[y, x, c] = r.Next(256);
        var px = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                double fx = (double)x / (size - 1) * (g - 1), fy = (double)y / (size - 1) * (g - 1);
                int x0 = Math.Min((int)fx, g - 2), y0 = Math.Min((int)fy, g - 2); double tx = fx - x0, ty = fy - y0;
                for (int c = 0; c < 3; c++)
                {
                    double v = lat[y0, x0, c] * (1 - tx) * (1 - ty) + lat[y0, x0 + 1, c] * tx * (1 - ty) + lat[y0 + 1, x0, c] * (1 - tx) * ty + lat[y0 + 1, x0 + 1, c] * tx * ty;
                    px[(y * size + x) * 4 + c] = (byte)Math.Clamp(v + r.Next(-6, 7), 0, 255);
                }
                px[(y * size + x) * 4 + 3] = 255;
            }
        var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, px, size * 4);
        bmp.Freeze();
        return bmp;
    }

    public static void SavePng(BitmapSource s, string path) => Save(new PngBitmapEncoder(), s, path);
    public static void SaveJpeg(BitmapSource s, string path, int quality = 70) => Save(new JpegBitmapEncoder { QualityLevel = quality }, s, path);
    public static BitmapSource Scale(BitmapSource s, double f) { var t = new TransformedBitmap(s, new ScaleTransform(f, f)); t.Freeze(); return t; }

    private static void Save(BitmapEncoder enc, BitmapSource s, string path)
    {
        enc.Frames.Add(BitmapFrame.Create(s));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
