using System.Collections.Concurrent;
using DupScout.Core.Hardware;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace DupScout.Core.Ai;

/// <summary>User choice for where AI models run: Automatic (best compatible GPU, else CPU), CPU only, or one named GPU.</summary>
/// <param name="AdapterId">Stable id of the chosen card (<see cref="GpuAdapter.StableId"/>); null = the best discrete card.</param>
/// <param name="Strict">Dedicated GPU only: never fall back to another device; failures throw <see cref="GpuUnavailableException"/>.</param>
public sealed record AiDevice(GpuMode Mode, int AdapterIndex, string? AdapterId = null, bool Strict = false)
{
    public static AiDevice Cpu => new(GpuMode.Off, 0);
    public static AiDevice Auto => new(GpuMode.Auto, 0);
    /// <summary>Dedicated GPU only: the saved card (stable id) or, with null, the best discrete card. Strict.</summary>
    public static AiDevice Dedicated(string? adapterId = null) => new(GpuMode.Manual, -1, string.IsNullOrWhiteSpace(adapterId) ? null : adapterId, true);
    public bool IsDedicated => Strict && Mode == GpuMode.Manual;
}

public enum BindingState { Verified, Mismatch, Unverified }

/// <summary>Did the video memory of THIS process grow on the adapter we asked for (and not on another one) when the model was loaded and run? Measured with DXGI, not assumed from device ids.</summary>
public sealed record AdapterBinding(BindingState State, string Detail, long ChosenDeltaBytes, long OtherDeltaBytes);

/// <summary>
/// A deterministic test input used once per model and graphics card: the GPU result must match the CPU result, otherwise the GPU is not used for that model.
/// (Measured: a DirectML session of the D-FINE detector loaded and ran without any error but returned wrong numbers; "it did not crash" is not proof that a GPU works.)
/// </summary>
public sealed record GpuProbe(string Input, long[] Shape, string Output, float Min, float Max)
{
    public static GpuProbe Image(string input, int size, string output, float min = -1.5f, float max = 1.5f) => new(input, new long[] { 1, 3, size, size }, output, min, max);
}

/// <summary>
/// One ONNX Runtime session with GPU (DirectML: NVIDIA, AMD and Intel GPUs) or CPU execution. A GPU session that cannot be created, whose results
/// differ from the CPU's (checked once per model and card with a <see cref="GpuProbe"/>), or that fails during inference (driver problem, out of
/// video memory), is replaced by a CPU session and the failed call is repeated, so a missing, incompatible or full GPU never crashes a scan.
/// GPU runs are serialised per session; CPU runs are parallel. Disposing releases the video memory.
/// Thread-safe. The class is the only AI code that touches onnxruntime types.
/// </summary>
public sealed class AiSession : IDisposable
{
    private InferenceSession _session;
    private readonly string _path; private readonly ILog _log; private readonly object _swap = new();
    private readonly RunOptions _run = new();   // one per session, disposed with it (a RunOptions created per call and left to the finalizer was one suspect in an intermittent native crash)
    private readonly List<InferenceSession> _retired = new();
    private volatile bool _simulateGpuFailure, _disposed;
    private static readonly ConcurrentDictionary<string, string?> ProbeVerdicts = new();   // "path|size|adapter" -> null (ok) or the reason
    public string Provider { get; private set; } = "CPU";
    public string? FallbackReason { get; private set; }
    /// <summary>The graphics card this session runs on (null on the CPU) and how that was verified.</summary>
    public GpuAdapter? Adapter { get; private set; }
    public AdapterBinding? Binding { get; private set; }
    /// <summary>The DirectML device id actually used (can differ from the DXGI ordinal if DirectML numbers cards differently; found by measurement).</summary>
    public int DmlDeviceId { get; private set; } = -1;
    private bool _strict;
    /// <summary>DXGI adapter index of the GPU in use, or -1 on the CPU.</summary>
    public int AdapterIndex { get; private set; } = -1;
    public IReadOnlyList<string> InputNames { get; }
    public IReadOnlyList<string> OutputNames { get; }
    public bool OnGpu => Provider != "CPU";

    private AiSession(string path, InferenceSession s, string provider, int adapter, string? why, ILog log)
    { _path = path; _session = s; Provider = provider; AdapterIndex = adapter; FallbackReason = why; _log = log; InputNames = s.InputNames.ToList(); OutputNames = s.OutputNames.ToList(); }

    private static readonly ConcurrentDictionary<string, int> DmlOrdinal = new();   // adapter key -> DirectML device id that really lands on it (this process)
    /// <summary>Tests only: pretend DirectML device id <paramref name="ordinal"/> is the right one for this card (to prove that a wrong id is detected by measurement and corrected).</summary>
    public static void SeedDmlOrdinalForTests(GpuAdapter gpu, int? ordinal) { var k = gpu.StableId + "|" + gpu.Luid; if (ordinal == null) DmlOrdinal.TryRemove(k, out _); else DmlOrdinal[k] = ordinal.Value; }

    public static AiSession Create(string modelPath, AiDevice device, ILog? log = null, GpuProbe? probe = null)
    {
        log ??= NullLog.Instance;
        InferenceSession? s = null; string provider = "CPU"; string? why = null; int adapter = -1, dml = -1; GpuAdapter? chosen = null; AdapterBinding? binding = null;
        if (!File.Exists(modelPath)) throw new FileNotFoundException("The model file is missing: " + Path.GetFileName(modelPath), modelPath);
        string name = Path.GetFileName(modelPath);
        if (device.Mode != GpuMode.Off)
        {
            var sel = GpuSelector.Resolve(device);
            var gpu = sel.Adapter;
            if (gpu == null)
            {
                why = sel.Error ?? "no compatible graphics card found";
                if (device.Strict) throw new GpuUnavailableException($"{name}: {why}");
            }
            else
                try
                {
                    (s, dml, binding) = OpenBound(modelPath, gpu, probe, log);
                    if (probe != null && Verify(modelPath, gpu, s, probe, log) is { } bad) { why = bad; s.Dispose(); s = null; }
                    else if (binding.State == BindingState.Mismatch) { why = binding.Detail; s.Dispose(); s = null; }
                    else { provider = $"GPU (DirectML #{dml}, {gpu.Name})"; adapter = gpu.Index; chosen = gpu; }
                }
                catch (GpuUnavailableException) { throw; }
                catch (Exception ex) { why = $"GPU unavailable: {ex.Message}"; log.Warn($"DirectML on {gpu.Name} unavailable ({ex.Message})."); s?.Dispose(); s = null; }
            if (s == null && device.Strict)
                throw new GpuUnavailableException($"{name} could not run on the selected graphics card ({gpu?.Name ?? "none"}): {why}. Dedicated GPU only does not fall back to the CPU or another graphics card. Choose Automatic or CPU only in Settings, or run the GPU test there for details.");
        }
        s ??= Open(modelPath, null);
        log.Info($"AI session {name}: requested {(device.IsDedicated ? "dedicated GPU" + (device.AdapterId != null ? " " + device.AdapterId : "") : device.Mode.ToString())}; DXGI adapters [{string.Join("; ", HardwareInfo.GetGpus().Select(g => $"#{g.Index} {g.Name}"))}] -> {provider}{(binding != null ? "; binding " + binding.State : "")}{(why != null ? "; reason: " + why : "")}");
        return new AiSession(modelPath, s, provider, adapter, why, log) { Adapter = chosen, Binding = binding, DmlDeviceId = dml, _strict = device.Strict };
    }

    /// <summary>
    /// Opens a DirectML session for <paramref name="gpu"/> and PROVES where it landed: video memory of this process is read for every hardware adapter before loading
    /// and after the probe run; the memory must grow on the chosen card and not on another. If DirectML put the model on a different card than its device id suggests,
    /// the other device ids are tried until one lands on the chosen card (the mapping is remembered), so a wrong card is never used silently.
    /// Without a probe the load cannot be exercised, so the binding is reported Unverified.
    /// </summary>
    private static (InferenceSession S, int DmlId, AdapterBinding Binding) OpenBound(string path, GpuAdapter gpu, GpuProbe? probe, ILog log)
    {
        var hw = HardwareInfo.GetGpus().Where(g => !g.IsSoftware && g.Index >= 0).ToList();
        string key = gpu.StableId + "|" + gpu.Luid;
        int first = DmlOrdinal.TryGetValue(key, out var known) ? known : gpu.Index;
        var tried = new List<int>(); AdapterBinding? last = null;
        foreach (int ord in new[] { first }.Concat(hw.Select(g => g.Index).Where(i => i != first)))
        {
            tried.Add(ord);
            var before = Snapshot(hw);
            var s = Open(path, ord);
            if (probe == null) return (s, ord, new AdapterBinding(BindingState.Unverified, "no probe input: the load could not be exercised to measure the card", 0, 0));
            try { ExerciseOnce(s, probe); } catch (Exception ex) { s.Dispose(); if (ord == first) throw; log.Warn($"DirectML id {ord} failed during the binding check: {ex.Message}"); continue; }
            var after = Snapshot(hw);
            var b = Evaluate(hw, before, after, gpu);
            last = b;
            if (b.State != BindingState.Mismatch) { DmlOrdinal[key] = ord; return (s, ord, b); }
            log.Warn($"DirectML device id {ord} put {System.IO.Path.GetFileName(path)} on another graphics card than {gpu.Name}; trying other ids.");
            s.Dispose();
        }
        throw new InvalidOperationException($"DirectML never placed the model on {gpu.Name} (tried device ids {string.Join(", ", tried)}){(last != null ? ": " + last.Detail : "")}");
    }

    private static long[] Snapshot(IReadOnlyList<GpuAdapter> hw) => hw.Select(g => HardwareInfo.GetVideoMemory(g.Index)?.UsedBytes ?? 0).ToArray();

    private static AdapterBinding Evaluate(IReadOnlyList<GpuAdapter> hw, long[] before, long[] after, GpuAdapter chosen)
    {
        const long Min = 4L << 20;   // below 4 MB the accounting is too coarse to attribute
        int ci = hw.ToList().FindIndex(g => g.Index == chosen.Index);
        long cd = ci >= 0 ? after[ci] - before[ci] : 0, od = 0; int oi = -1;
        for (int i = 0; i < hw.Count; i++) if (i != ci && after[i] - before[i] > od) { od = after[i] - before[i]; oi = i; }
        if (cd >= Min && od < cd / 2) return new(BindingState.Verified, $"video memory of this process grew by {cd / 1048576} MB on {chosen.Name}" + (od > 0 ? $" (and {od / 1048576} MB elsewhere)" : "") + "; not on any other card", cd, od);
        if (od >= Min && od > cd * 2 && oi >= 0) return new(BindingState.Mismatch, $"video memory grew on {hw[oi].Name} (+{od / 1048576} MB), not on {chosen.Name} (+{Math.Max(0, cd) / 1048576} MB)", cd, od);
        return new(BindingState.Unverified, $"video memory change too small to attribute ({Math.Max(0, cd) / 1024} KB on {chosen.Name})", cd, od);
    }

    private static void ExerciseOnce(InferenceSession s, GpuProbe probe)
    {
        int n = 1; foreach (var d in probe.Shape) n *= (int)d;
        var x = new float[n]; var r = new Random(12345);
        for (int i = 0; i < n; i++) x[i] = probe.Min + (probe.Max - probe.Min) * (float)r.NextDouble();
        RunProbe(s, probe, x);
    }

    /// <summary>Diagnostics only: a session with ONNX Runtime profiling on, so the per-node execution provider (DirectML or CPU) can be read from the profile.</summary>
    internal static InferenceSession OpenProfiled(string path, int dml, string profilePrefix)
    {
        using var so = ProfilingOptions(profilePrefix);
        so.EnableMemoryPattern = false; so.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL; so.AppendExecutionProvider_DML(dml);
        return new InferenceSession(path, so);
    }

    /// <summary>
    /// Session options with profiling on, writing to <paramref name="profilePrefix"/>. The prefix MUST be assigned before <c>EnableProfiling</c>: the setter of EnableProfiling hands the
    /// current prefix to the native library at that moment, so setting both in one object initialiser (EnableProfiling first) silently used the default prefix and wrote
    /// <c>onnxruntime_profile_*.json</c> into the process's working directory (found in the repository root in 5.0.0 test runs).
    /// </summary>
    public static SessionOptions ProfilingOptions(string profilePrefix)
    {
        DisableOrtTelemetry();
        var so = new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR, IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) };
        so.ProfileOutputPathPrefix = profilePrefix;
        so.EnableProfiling = true;
        return so;
    }

    internal static float[] RunRaw(InferenceSession s, GpuProbe p, float[] x, long[] shape)
    {
        using var iv = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, x.AsMemory(), shape);
        using var ro = new RunOptions();
        using var outs = s.Run(ro, new[] { p.Input }, new[] { iv }, new[] { p.Output });
        return outs[0].GetTensorDataAsSpan<float>().ToArray();
    }

    /// <summary>
    /// ONNX Runtime's Windows builds emit diagnostic (ETW) events by default: runtime version, execution providers, model producer/graph names, errors. They carry no photo, path or face data, but a privacy-first
    /// offline app should not feed a telemetry channel at all, so it is switched off before the first session of the process is made (idempotent, cheap, never throws).
    /// </summary>
    internal static void DisableOrtTelemetry() { try { OrtEnv.Instance().DisableTelemetryEvents(); } catch { /* an older or different runtime build: nothing to switch off */ } }

    private static InferenceSession Open(string path, int? dml)
    {
        DisableOrtTelemetry();
        using var so = new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR, IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) };
        if (dml != null) { so.EnableMemoryPattern = false; so.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL; so.AppendExecutionProvider_DML(dml.Value); }
        return new InferenceSession(path, so);
    }

    /// <summary>Null when the GPU session agrees with a CPU session on the probe input (cosine of the outputs at least 0.995, all finite); otherwise the reason. Remembered per model file and card.</summary>
    private static string? Verify(string path, GpuAdapter gpu, InferenceSession gpuSession, GpuProbe probe, ILog log)
    {
        var key = $"{Path.GetFullPath(path)}|{new FileInfo(path).Length}|{gpu.StableId}|{gpu.Luid}";
        if (ProbeVerdicts.TryGetValue(key, out var known)) return known;
        string? verdict;
        try
        {
            int n = 1; foreach (var d in probe.Shape) n *= (int)d;
            var x = new float[n]; var r = new Random(12345);
            for (int i = 0; i < n; i++) x[i] = probe.Min + (probe.Max - probe.Min) * (float)r.NextDouble();
            using var cpu = Open(path, null);
            var a = RunProbe(cpu, probe, x); var b = RunProbe(gpuSession, probe, x);
            double dot = 0, na = 0, nb = 0; bool finite = true;
            for (int i = 0; i < a.Length && i < b.Length; i++) { dot += (double)a[i] * b[i]; na += (double)a[i] * a[i]; nb += (double)b[i] * b[i]; if (!float.IsFinite(b[i])) finite = false; }
            double cos = dot / Math.Max(1e-30, Math.Sqrt(na) * Math.Sqrt(nb));
            verdict = a.Length != b.Length || !finite || cos < 0.995 ? $"the graphics card returned different results from the CPU for this model (similarity {cos:0.000}); the CPU is used instead" : null;
            if (verdict != null) log.Warn($"GPU check failed for {Path.GetFileName(path)} on {gpu.Name}: {verdict}");
        }
        catch (Exception ex) { verdict = $"GPU check could not run: {ex.Message}"; }
        ProbeVerdicts[key] = verdict;
        return verdict;
    }

    private static float[] RunProbe(InferenceSession s, GpuProbe p, float[] x)
    {
        using var iv = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, x.AsMemory(), p.Shape);
        using var ro = new RunOptions();
        using var outs = s.Run(ro, new[] { p.Input }, new[] { iv }, new[] { p.Output });
        return outs[0].GetTensorDataAsSpan<float>().ToArray();
    }

    /// <summary>Test hook: the next GPU inference throws as if the driver had failed (the session must then continue on the CPU).</summary>
    public void SimulateGpuFailureOnNextRun() => _simulateGpuFailure = true;

    /// <summary>Runs the model on one float input (shape given; the first dimension may be a batch) and returns the named output with its shape. Falls back to CPU on GPU failure.</summary>
    public (float[] Data, long[] Shape) RunFloat(string input, float[] data, long[] shape, string output)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try { return Guarded(() => Once(_session, input, data, shape, output)); }
        catch (Exception ex) when (Provider != "CPU" && !IsCallerError(ex)) { SwapToCpu(ex); return Once(_session, input, data, shape, output); }
    }

    // DirectML sessions must not be run from several threads at once (concurrent Run() corrupted memory: a native access violation was
    // measured with 20 parallel workers on one session). GPU runs are therefore serialised per session; CPU sessions run in parallel.
    private readonly object _gpuGate = new();
    private T Guarded<T>(Func<T> run)
    {
        if (Provider == "CPU") return run();
        lock (_gpuGate)
        {
            if (_simulateGpuFailure) { _simulateGpuFailure = false; throw new InvalidOperationException("simulated GPU failure (test)"); }
            return run();
        }
    }

    /// <summary>Runs an int64 input (token ids).</summary>
    public (float[] Data, long[] Shape) RunInt64(string input, long[] data, long[] shape, string output)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try { return Guarded(() => OnceI(_session, input, data, shape, output)); }
        catch (Exception ex) when (Provider != "CPU" && !IsCallerError(ex)) { SwapToCpu(ex); return OnceI(_session, input, data, shape, output); }
    }

    /// <summary>A wrong input (shape, type, name) is the caller's mistake, not a graphics-card failure: it must neither move the session to the CPU nor be reported as a GPU problem. (4.0.0 treated every exception on a GPU session as a GPU failure: one bad call silently turned a whole session into a CPU session.)</summary>
    internal static bool IsCallerError(Exception ex) =>
        ex is ArgumentException or InvalidCastException || ex.Message.Contains("InvalidArgument", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("INVALID_ARGUMENT")
        || ex.Message.Contains("Got invalid dimensions", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("Invalid Feed Input", StringComparison.OrdinalIgnoreCase);

    private void SwapToCpu(Exception ex)
    {
        if (_strict) throw new GpuUnavailableException($"The graphics card failed while running a model ({ex.GetType().Name}: {ex.Message}). Dedicated GPU only does not continue on the CPU or another card; try again, update the graphics driver, or choose Automatic in Settings.", ex);
        _log.Warn($"{Provider} inference failed ({ex.Message}); falling back to CPU.");
        lock (_swap) { if (Provider != "CPU") { _retired.Add(_session); _session = Open(_path, null); FallbackReason = $"GPU failed during work ({ex.GetType().Name}); continued on CPU"; Provider = "CPU"; AdapterIndex = -1; } }
    }

    private (float[], long[]) Once(InferenceSession s, string input, float[] data, long[] shape, string output)
    {
        using var iv = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, data.AsMemory(), shape);
        using var outs = s.Run(_run, new[] { input }, new[] { iv }, new[] { output });
        var o = outs[0]; return (o.GetTensorDataAsSpan<float>().ToArray(), o.GetTensorTypeAndShape().Shape);
    }

    private (float[], long[]) OnceI(InferenceSession s, string input, long[] data, long[] shape, string output)
    {
        using var iv = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, data.AsMemory(), shape);
        using var outs = s.Run(_run, new[] { input }, new[] { iv }, new[] { output });
        var o = outs[0]; return (o.GetTensorDataAsSpan<float>().ToArray(), o.GetTensorTypeAndShape().Shape);
    }

    public void Dispose()
    {
        lock (_swap)
        {
            if (_disposed) return; _disposed = true;
            foreach (var r in _retired) r.Dispose();
            _retired.Clear(); _session.Dispose(); _run.Dispose();
        }
    }
}
