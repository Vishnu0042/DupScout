using DupScout.Core.Hardware;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace DupScout.Core.Analysis.Embeddings;

/// <summary>
/// Thin wrapper over one ONNX Runtime session (CPU or DirectML). The only class that touches onnxruntime types; its public
/// surface is ORT-free. Creating it is what loads the native onnxruntime.dll. Thread-safe (session.Run is).
/// </summary>
public sealed class OnnxEmbedder : IDisposable
{
    private InferenceSession _session;
    private readonly List<InferenceSession> _retired = new();
    private readonly string _inputName, _outputName, _modelPath;
    private readonly int? _fixedBatch;
    private readonly ILog _log;
    private readonly RunOptions _run = new();
    private readonly object _swap = new();

    public int InputWidth { get; }
    public int InputHeight { get; }
    /// <summary>Largest number of images worth passing to one Embed call.</summary>
    public int MaxBatch { get; }
    /// <summary>"CPU" or "DirectML #idx (name)".</summary>
    public string Provider { get; private set; }

    private OnnxEmbedder(string path, InferenceSession s, string provider, int maxBatch, ILog log)
    {
        _modelPath = path; _session = s; Provider = provider; _log = log;
        _inputName = s.InputNames.Count == 1 ? s.InputNames[0] : throw new NotSupportedException("Model must have exactly one input.");
        _outputName = s.OutputNames.Count >= 1 ? s.OutputNames[0] : throw new NotSupportedException("Model has no output.");
        var meta = s.InputMetadata[_inputName];
        if (meta.ElementDataType != TensorElementType.Float) throw new NotSupportedException("Model input must be float32.");
        var dims = meta.Dimensions;
        if (dims.Length != 4 || (dims[1] != 3 && dims[1] > 0)) throw new NotSupportedException("Model input must be NCHW with 3 channels.");
        int fb = EmbeddingConfig.FallbackInputSize > 0 ? EmbeddingConfig.FallbackInputSize : 224;
        InputHeight = dims[2] > 0 ? dims[2] : fb;
        InputWidth = dims[3] > 0 ? dims[3] : fb;
        _fixedBatch = dims[0] > 0 ? dims[0] : null;
        MaxBatch = _fixedBatch ?? Math.Clamp(maxBatch, 1, 64);
    }

    public static OnnxEmbedder Create(string modelPath, GpuMode mode, int adapterIndex, int maxBatch = 16, ILog? log = null)
    {
        log ??= NullLog.Instance;
        InferenceSession? s = null; string provider = "CPU";
        if (mode != GpuMode.Off)
        {
            int? dev = mode == GpuMode.Manual ? adapterIndex : HardwareInfo.PickBestGpu()?.Index;
            if (dev != null)
            {
                try
                {
                    s = Open(modelPath, dev);
                    var g = HardwareInfo.GetGpus().FirstOrDefault(x => x.Index == dev);
                    provider = $"DirectML #{dev}" + (g != null ? $" ({g.Name})" : "");
                }
                catch (Exception ex) { log.Warn($"DirectML adapter {dev} unavailable ({ex.Message}); using CPU."); s?.Dispose(); s = null; }
            }
        }
        s ??= Open(modelPath, null);
        try { return new OnnxEmbedder(modelPath, s, provider, maxBatch, log); }
        catch { s.Dispose(); throw; }
    }

    private static InferenceSession Open(string path, int? dmlDevice)
    {
        DupScout.Core.Ai.AiSession.DisableOrtTelemetry();
        using var so = new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        if (dmlDevice != null)
        {
            so.EnableMemoryPattern = false;                 // required by the DirectML EP
            so.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            so.AppendExecutionProvider_DML(dmlDevice.Value);
        }
        return new InferenceSession(path, so);
    }

    /// <summary>images: preprocessed NCHW float arrays (3*H*W each), at most MaxBatch. Returns one L2-normalised vector per image.</summary>
    public float[][] Embed(IReadOnlyList<float[]> images)
    {
        int n = images.Count;
        if (n == 0) return Array.Empty<float[]>();
        if (n > MaxBatch)
        {
            var all = new List<float[]>(n);
            for (int i = 0; i < n; i += MaxBatch) all.AddRange(Embed(images.Skip(i).Take(MaxBatch).ToList()));
            return all.ToArray();
        }
        try { return RunOnce(_session, images); }
        catch (Exception ex) when (Provider != "CPU")
        {
            _log.Warn($"{Provider} inference failed ({ex.Message}); falling back to CPU.");
            lock (_swap)
            {
                if (Provider != "CPU") { _retired.Add(_session); _session = Open(_modelPath, null); Provider = "CPU"; EmbeddingConfig.ActiveProvider = "CPU"; }
            }
            return RunOnce(_session, images);
        }
    }

    private float[][] RunOnce(InferenceSession s, IReadOnlyList<float[]> images)
    {
        int n = images.Count, per = 3 * InputHeight * InputWidth, batch = _fixedBatch ?? n;
        if (n > batch) throw new InvalidOperationException("Batch larger than the model's fixed batch size.");
        var buf = new float[batch * per];
        for (int i = 0; i < n; i++) Array.Copy(images[i], 0, buf, (long)i * per, per);
        using var input = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, buf.AsMemory(), new long[] { batch, 3, InputHeight, InputWidth });
        using var outs = s.Run(_run, new[] { _inputName }, new[] { input }, new[] { _outputName });
        var o = outs[0];
        if (o.GetTensorTypeAndShape().ElementDataType != TensorElementType.Float) throw new NotSupportedException("Model output must be float32.");
        var data = o.GetTensorDataAsSpan<float>();
        if (data.Length == 0 || data.Length % batch != 0) throw new InvalidOperationException("Unexpected output shape.");
        int dim = data.Length / batch;
        var res = new float[n][];
        for (int i = 0; i < n; i++)
        {
            var v = data.Slice(i * dim, dim).ToArray();
            double ss = 0; foreach (var x in v) ss += (double)x * x;
            float inv = ss > 1e-24 && double.IsFinite(ss) ? (float)(1.0 / Math.Sqrt(ss)) : 0f;
            for (int k = 0; k < v.Length; k++) v[k] *= inv;     // zero vector stays zero (never matched)
            res[i] = v;
        }
        return res;
    }

    public void Dispose()
    {
        lock (_swap)
        {
            foreach (var r in _retired) r.Dispose();
            _retired.Clear();
            _session.Dispose(); _run.Dispose();
        }
    }
}
