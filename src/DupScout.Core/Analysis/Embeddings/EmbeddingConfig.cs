using System.Diagnostics;
using DupScout.Core.Models;

namespace DupScout.Core.Analysis.Embeddings;

/*
 * OPTIONAL image-embedding similarity (ONNX Runtime + DirectML). README
 * ------------------------------------------------------------------
 * - Nothing is downloaded. The user imports a local .onnx file; the app sets EmbeddingConfig.ModelPath before a scan.
 *   With no (existing) model the analyzer is inert: Supports() == false and onnxruntime is never loaded.
 * - Model contract: exactly one float32 image input in NCHW layout with 3 channels (RGB). Height/width are read from the
 *   model metadata; dynamic or unknown dims fall back to EmbeddingConfig.FallbackInputSize (224). A dynamic batch dim lets us
 *   batch up to MaxBatch images per call; a fixed batch dim N is honoured by zero-padding. The image is stretched (not
 *   cropped) to the input size, converted to [0,1] RGB and normalised with ImageNet mean/std (EmbeddingConfig.Mean/Std,
 *   disable with ImageNetNormalization = false).
 * - The FIRST output is the embedding: float32, flattened per image, L2-normalised and stored as float16
 *   (blob = [format=1][dim:uint16][dim * half]; ~2 bytes/dim, so <= ~4 KB up to 2048 dims).
 * - Match(): cosine similarity >= MinCosine. The score is model dependent and is NOT a probability. Relation is always
 *   "Similar" so the engine sends these groups to manual review.
 * - Feature cache: Version is derived from the model file (name, size, mtime) and the preprocessing options, so swapping the
 *   model invalidates cached embeddings automatically.
 */
public static class EmbeddingConfig
{
    /// <summary>Path of the user-imported .onnx model; null/empty/missing => analyzer inert.</summary>
    public static string? ModelPath { get; set; }
    /// <summary>Off = CPU provider; Auto = DirectML on the best adapter, CPU fallback; Manual = DirectML on AdapterIndex (CPU fallback if it fails).</summary>
    public static GpuMode Mode { get; set; } = GpuMode.Auto;
    public static int AdapterIndex { get; set; }
    public static double MinCosine { get; set; } = 0.92;

    public static bool ImageNetNormalization { get; set; } = true;
    public static float[] Mean { get; set; } = { 0.485f, 0.456f, 0.406f };
    public static float[] Std { get; set; } = { 0.229f, 0.224f, 0.225f };
    public static int FallbackInputSize { get; set; } = 224;
    public static int MaxBatch { get; set; } = 16;
    public static int BatchWaitMs { get; set; } = 20;
    public static long MaxPixels { get; set; } = 300_000_000;

    /// <summary>What the last created session actually runs on, e.g. "CPU" or "DirectML #1 (NVIDIA ...)"; null before first use.</summary>
    public static string? ActiveProvider { get; internal set; }

    private static long _batches, _images;
    /// <summary>Diagnostics: inference calls made by the micro-batcher and images embedded since process start.</summary>
    public static long BatchesRun => Interlocked.Read(ref _batches);
    public static long ImagesEmbedded => Interlocked.Read(ref _images);
    internal static void CountBatch(int n) { Interlocked.Increment(ref _batches); Interlocked.Add(ref _images, n); }

    /// <summary>Frees the model/session (e.g. after a scan). It is recreated lazily on the next use.</summary>
    public static void ReleaseResources() => EmbeddingRuntime.Shutdown();

    // ---- cheap, cached view of the model file (Supports()/Version are called once per file by the engine) ----
    private static readonly object StateGate = new();
    private static string? _statePath; private static long _stateAt; private static bool _stateOk; private static int _stateVersion = 1;

    internal static bool HasModel { get { Refresh(); return _stateOk; } }
    internal static int ModelVersion { get { Refresh(); return _stateVersion; } }

    private static void Refresh()
    {
        var path = ModelPath;
        lock (StateGate)
        {
            long now = Stopwatch.GetTimestamp();
            if (path == _statePath && _stateAt != 0 && Stopwatch.GetElapsedTime(_stateAt, now).TotalSeconds < 2) return;
            _statePath = path; _stateAt = now; _stateOk = false; _stateVersion = 1;
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length == 0) return;
                _stateOk = true;
                var key = string.Join('|', fi.Name.ToLowerInvariant(), fi.Length, fi.LastWriteTimeUtc.Ticks, ImageNetNormalization, FallbackInputSize,
                    string.Join(',', Mean), string.Join(',', Std));
                _stateVersion = 2 + (int)(System.IO.Hashing.XxHash32.HashToUInt32(System.Text.Encoding.UTF8.GetBytes(key)) % 1_000_000_000u);  // stable across runs
            }
            catch { _stateOk = false; }
        }
    }
}
