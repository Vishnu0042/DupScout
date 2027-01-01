using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Core.Analysis.Embeddings;

/// <summary>
/// Owns the lazily-created embedder plus a micro-batching queue: concurrent Extract() calls (one per file, as the engine
/// calls them) enqueue preprocessed images; one worker thread gathers up to MaxBatch of them (waiting at most BatchWaitMs,
/// and not at all when no other caller is still decoding) and runs a single inference call.
/// </summary>
internal static class EmbeddingRuntime
{
    private static readonly object Gate = new();
    private static Pipeline? _pipe;
    private static (string?, int, GpuMode, int, int) _key;
    private static bool _failed, _hooked;

    public static FeatureResult? Extract(AnalysisInput input, CancellationToken ct)
    {
        var pipe = Acquire(input.Log);
        if (pipe == null) return null;
        return pipe.Extract(input, ct);
    }

    public static void Shutdown()
    {
        Pipeline? p;
        lock (Gate) { p = _pipe; _pipe = null; _failed = false; _key = default; }
        p?.Dispose();
    }

    private static Pipeline? Acquire(ILog log)
    {
        lock (Gate)
        {
            var key = (EmbeddingConfig.ModelPath, EmbeddingConfig.ModelVersion, EmbeddingConfig.Mode, EmbeddingConfig.AdapterIndex, EmbeddingConfig.MaxBatch);
            if (key != _key) { var old = _pipe; _pipe = null; _failed = false; _key = key; old?.Dispose(); }
            if (_pipe != null) return _pipe;
            if (_failed || string.IsNullOrWhiteSpace(key.Item1)) return null;
            try
            {
                var emb = OnnxEmbedder.Create(key.Item1, key.Item3, key.Item4, key.Item5, log);
                EmbeddingConfig.ActiveProvider = emb.Provider;
                log.Info($"Image embeddings: {emb.Provider}, input {emb.InputWidth}x{emb.InputHeight}, batch {emb.MaxBatch}");
                _pipe = new Pipeline(emb);
                if (!_hooked) { _hooked = true; AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown(); }
                return _pipe;
            }
            catch (Exception ex) { _failed = true; log.Error("Could not load the ONNX embedding model (embeddings skipped)", ex); return null; }
        }
    }

    private sealed class Request
    {
        public required float[] Pixels;
        public required CancellationToken Ct;
        public readonly TaskCompletionSource<float[]?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Pipeline : IDisposable
    {
        private readonly OnnxEmbedder _emb;
        private readonly Queue<Request> _q = new();
        private readonly Thread _worker;
        private int _decoding;
        private bool _stop;

        public Pipeline(OnnxEmbedder emb)
        {
            _emb = emb;
            _worker = new Thread(Loop) { IsBackground = true, Name = "DupScout embedding batcher" };
            _worker.Start();
        }

        public FeatureResult? Extract(AnalysisInput input, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (_q) _decoding++;
            Request? req = null;
            try
            {
                int w = _emb.InputWidth, h = _emb.InputHeight;
                var rgb = EmbeddingImage.DecodeRgb(input.File.Path, w, h, EmbeddingConfig.MaxPixels, out int sw, out int sh);
                if (rgb == null) return null;
                req = new Request { Pixels = EmbeddingImage.ToChw(rgb, w, h, EmbeddingConfig.ImageNetNormalization, EmbeddingConfig.Mean, EmbeddingConfig.Std), Ct = ct };
                lock (_q)
                {
                    _decoding--;
                    if (_stop) return null;
                    _q.Enqueue(req);
                    Monitor.PulseAll(_q);
                }
                var v = req.Done.Task.Wait(Timeout.Infinite, ct) ? req.Done.Task.Result : null;   // throws OperationCanceledException on cancel
                return v == null ? null : new FeatureResult(EmbeddingBlob.Encode(v), new FileMeta(sw, sh, Format: "ONNX embedding"));
            }
            finally
            {
                if (req == null) lock (_q) { _decoding--; Monitor.PulseAll(_q); }   // left before enqueueing: let the worker stop waiting for us
            }
        }

        private void Loop()
        {
            var batch = new List<Request>();
            while (true)
            {
                batch.Clear();
                lock (_q)
                {
                    while (_q.Count == 0 && !_stop) Monitor.Wait(_q);
                    if (_stop) break;
                    int max = _emb.MaxBatch, waitMs = Math.Max(0, EmbeddingConfig.BatchWaitMs);
                    long deadline = Environment.TickCount64 + waitMs;
                    while (_q.Count < max && _decoding > 0 && !_stop)       // somebody is still decoding: give them a moment
                    {
                        long left = deadline - Environment.TickCount64;
                        if (left <= 0) break;
                        Monitor.Wait(_q, (int)left);
                    }
                    if (_stop) break;
                    while (batch.Count < max && _q.Count > 0)
                    {
                        var r = _q.Dequeue();
                        if (r.Ct.IsCancellationRequested) r.Done.TrySetResult(null); else batch.Add(r);
                    }
                }
                if (batch.Count == 0) continue;
                try
                {
                    var res = _emb.Embed(batch.Select(r => r.Pixels).ToList());
                    EmbeddingConfig.CountBatch(batch.Count);
                    for (int i = 0; i < batch.Count; i++) batch[i].Done.TrySetResult(res[i]);
                }
                catch (Exception)
                {
                    foreach (var r in batch) r.Done.TrySetResult(null);   // never leave a caller hanging
                }
            }
            lock (_q) { while (_q.Count > 0) _q.Dequeue().Done.TrySetResult(null); }
        }

        public void Dispose()
        {
            lock (_q) { _stop = true; Monitor.PulseAll(_q); while (_q.Count > 0) _q.Dequeue().Done.TrySetResult(null); }
            if (Thread.CurrentThread != _worker) _worker.Join(5000);
            _emb.Dispose();
        }
    }
}
