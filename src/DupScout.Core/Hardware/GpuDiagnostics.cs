using DupScout.Core.Ai;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Core.Hardware;

/// <summary>Diagnostics that do real work on the real graphics cards (nothing here is inferred from names or settings).</summary>
public static class GpuDiagnostics
{
    /// <summary>
    /// For every hardware adapter (DXGI order of THIS process) opens a DirectML session with that device id, runs inference and reports which adapter's
    /// video memory (as Windows accounts it for this process) actually grew. Answers "which physical GPU does DirectML device id N use in this process?".
    /// </summary>
    public static List<string> ProbeOrdinals(string modelPath)
    {
        var lines = new List<string>();
        var gpus = HardwareInfo.GetGpus(true);
        lines.Add("process: " + Environment.ProcessPath);
        Ai.AiSession.DisableOrtTelemetry();
        lines.Add("ORT providers: " + string.Join(", ", Microsoft.ML.OnnxRuntime.OrtEnv.Instance().GetAvailableProviders()));
        foreach (var g in gpus) lines.Add($"DXGI #{g.Index}: {g.Name} [{g.Vendor}] id {g.StableId} luid_0x{(g.Luid >> 32):X8}_0x{(g.Luid & 0xFFFFFFFF):X8} dedicated {g.DedicatedVramBytes / 1048576} MB software={g.IsSoftware}");
        long Used(int i) => HardwareInfo.GetVideoMemory(i)?.UsedBytes ?? -1;
        foreach (var target in gpus.Where(g => !g.IsSoftware))
        {
            try
            {
                var before = gpus.Select(g => Used(g.Index)).ToArray();
                using var s = AiSession.Create(modelPath, new AiDevice(GpuMode.Manual, target.Index), NullLog.Instance);
                var x = new float[3 * 224 * 224]; for (int i = 0; i < x.Length; i++) x[i] = (i % 97) / 97f - 0.5f;
                for (int i = 0; i < 25; i++) s.RunFloat(s.InputNames[0], x, new long[] { 1, 3, 224, 224 }, s.OutputNames[0]);
                var after = gpus.Select(g => Used(g.Index)).ToArray();
                lines.Add($"-- asked for DirectML device id {target.Index} ({target.Name}) -> provider: {s.Provider}; fallback: {s.FallbackReason ?? "none"}");
                for (int k = 0; k < gpus.Count; k++) lines.Add($"     adapter #{gpus[k].Index} {gpus[k].Name}: process video memory {before[k] / 1048576} -> {after[k] / 1048576} MB (delta {(after[k] - before[k]) / 1048576} MB)");
            }
            catch (Exception ex) { lines.Add($"-- device id {target.Index}: FAILED {ex.GetType().Name}: {ex.Message}"); }
        }
        return lines;
    }
}

/// <summary>What one model did during the GPU test. Every field was measured in this run; nothing is copied from settings or documentation.</summary>
public sealed record ModelGpuResult(string ModelId, string Task, bool RanOnGpu, string Device, string? AdapterName, BindingState? Binding, string? BindingDetail,
    int NodesGpu, int NodesCpu, double GpuTimeShare, long VramChosenMb, long VramOtherMb, double MsPerRunGpu, double MsPerRunCpu, string RepeatNote, string BatchNote, string CleanupNote,
    double NvidiaPeakUtilPercent, string? Limitation, string? Error);

public sealed record GpuTestReport(DateTime AtUtc, string Mode, string? SelectedAdapter, string? SelectedAdapterId, long SelectedVramMb, string Backend,
    IReadOnlyList<GpuAdapter> Adapters, IReadOnlyList<ModelGpuResult> Models, string? ModeError, string? NvidiaSmi)
{
    /// <summary>True only when every model that can use a GPU ran there, verified on the selected card.</summary>
    public bool AllVerified => ModeError == null && Models.Where(m => m.Limitation == null).All(m => m.Error == null && m.RanOnGpu && m.Binding == BindingState.Verified);
    public bool AnyOnWrongCard => Models.Any(m => m.Binding == BindingState.Mismatch);
}

/// <summary>Reads the NVIDIA driver's own numbers (nvidia-smi ships with the driver) as an independent check on what the process itself measured.</summary>
public static class NvidiaSmi
{
    public static string? Exe { get; } = new[] { Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"), @"C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe" }.FirstOrDefault(File.Exists);
    public static bool Available => Exe != null;

    /// <summary>(utilisation %, memory used MiB, name) of GPU 0 as the driver reports it, or null.</summary>
    public static (double Util, long MemMiB, string Name)? Sample()
    {
        if (Exe == null) return null;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(Exe, "--query-gpu=utilization.gpu,memory.used,name --format=csv,noheader,nounits") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi); if (p == null) return null;
            var line = p.StandardOutput.ReadLine(); p.WaitForExit(3000);
            var parts = line?.Split(',', StringSplitOptions.TrimEntries);
            return parts is { Length: >= 3 } && double.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out var u) && long.TryParse(parts[1], out var m) ? (u, m, parts[2]) : null;
        }
        catch { return null; }
    }
}

public static class GpuTest
{
    private sealed record Spec(string Id, string Task, string File, Func<GpuProbe> Probe);

    private static readonly Spec[] Specs =
    {
        new("dinov2-small", "Similar photos", "model.onnx", () => DinoEmbedder.Probe),
        new("siglip2-b16", "Search by description (pictures)", "vision_model.onnx", () => SigLipEmbedder.Probe),
        new("yolox-m", "Objects, people and pets", "yolox_m.onnx", () => ObjectDetector.Probe),
    };

    /// <summary>
    /// Loads every installed model that can use a graphics card on the device chosen in <paramref name="device"/> (strictly for Dedicated GPU only), runs it for real and checks
    /// where it ran: the session's own record, the per-node execution provider from an ONNX Runtime profile, this process's video memory on every adapter, and nvidia-smi.
    /// Models that can never use a graphics card are listed with the reason.
    /// </summary>
    public static GpuTestReport Run(ModelStore models, AiDevice device, ILog? log = null, Action<string>? say = null, CancellationToken ct = default)
    {
        log ??= NullLog.Instance; say ??= _ => { };
        var gpus = HardwareInfo.GetGpus(true);
        var sel = GpuSelector.Resolve(device, gpus);
        string mode = device.Mode == GpuMode.Off ? "CPU only" : device.IsDedicated ? "Dedicated GPU only" : "Automatic";
        var results = new List<ModelGpuResult>();
        long cleanBefore = 0; var hw = gpus.Where(g => !g.IsSoftware).ToList();
        string backend = "DirectML (ONNX Runtime " + typeof(Microsoft.ML.OnnxRuntime.OrtEnv).Assembly.GetName().Version + ")";
        if (device.Mode != GpuMode.Off && sel.Adapter == null)
            return new GpuTestReport(DateTime.UtcNow, mode, null, null, 0, backend, gpus, results, sel.Error ?? "No graphics card is available.", null);
        foreach (var sp in Specs)
        {
            ct.ThrowIfCancellationRequested();
            if (!models.IsInstalled(sp.Id)) { results.Add(new(sp.Id, sp.Task, false, "not installed", null, null, null, 0, 0, 0, 0, 0, 0, 0, "", "", "", 0, "model not installed", null)); continue; }
            say($"Testing {sp.Task} ({sp.Id})...");
            try { results.Add(TestOne(models.PathOf(sp.Id, sp.File), sp, device, sel.Adapter, hw, log, ct)); }
            catch (GpuUnavailableException ex) { results.Add(new(sp.Id, sp.Task, false, "not run", sel.Adapter?.Name, null, null, 0, 0, 0, 0, 0, 0, 0, "", "", "", 0, null, ex.Message)); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { results.Add(new(sp.Id, sp.Task, false, "failed", sel.Adapter?.Name, null, null, 0, 0, 0, 0, 0, 0, 0, "", "", "", 0, null, ex.GetType().Name + ": " + ex.Message)); }
        }
        if (models.IsInstalled("siglip2-b16"))
            results.Add(new("siglip2-b16", "Search by description (typed text)", false, "CPU", null, null, null, 0, 0, 0, 0, 0, 0, 0, "", "", "", 0,
                "Runs on the CPU by design: the 283 MB text model is int8 and DirectML cannot run integer operations (a native crash was measured). A query is 12 tokens and takes milliseconds; the picture side, which does the heavy work, runs on the graphics card.", null));
        if (models.IsInstalled("yunet"))
            results.Add(new("yunet", "Face boxes", false, "CPU", null, null, null, 0, 0, 0, 0, 0, 0, 0, "", "", "", 0,
                "Runs on the CPU by design: this 0.2 MB detector is executed by OpenCV's DNN module, which has no graphics-card path in DupScout (about 10 photos per second on the CPU). It is off unless you turn on people features.", null));
        var smi = NvidiaSmi.Sample();
        return new GpuTestReport(DateTime.UtcNow, mode, sel.Adapter?.Name, sel.Adapter?.StableId, (sel.Adapter?.DedicatedVramBytes ?? 0) / 1048576, backend, gpus, results, null,
            smi == null ? null : $"{smi.Value.Name}: {smi.Value.MemMiB} MiB in use, {smi.Value.Util:0}% busy right now");
    }

    private static ModelGpuResult TestOne(string path, Spec sp, AiDevice device, GpuAdapter? gpu, List<GpuAdapter> hw, ILog log, CancellationToken ct)
    {
        var probe = sp.Probe();
        int n = 1; foreach (var d in probe.Shape) n *= (int)d;
        var rnd = new Random(7); var x = new float[n]; for (int i = 0; i < n; i++) x[i] = probe.Min + (probe.Max - probe.Min) * (float)rnd.NextDouble();
        long Used(GpuAdapter? g) => g == null ? 0 : HardwareInfo.GetVideoMemory(g.Index)?.UsedBytes ?? 0;
        long chosenBefore = Used(gpu); var otherBefore = hw.Where(h => gpu == null || h.Index != gpu.Index).ToDictionary(h => h.Index, h => Used(h));
        double peakUtil = 0; var stop = new CancellationTokenSource();
        Task? sampler = null;
        if (device.Mode != GpuMode.Off && NvidiaSmi.Available && gpu?.Vendor == "NVIDIA")
            sampler = Task.Run(() => { while (!stop.IsCancellationRequested) { var s = NvidiaSmi.Sample(); if (s != null) peakUtil = Math.Max(peakUtil, s.Value.Util); try { Task.Delay(250, stop.Token).Wait(); } catch { } } });

        using var session = AiSession.Create(path, device, log, probe);
        double msGpu = 0; string repeat = "", batch = "";
        long usedAfterLoad = Used(gpu);
        var shape = probe.Shape;
        for (int i = 0; i < 3; i++) session.RunFloat(probe.Input, x, shape, probe.Output);       // warm-up
        var sw = System.Diagnostics.Stopwatch.StartNew(); const int Runs = 30;
        for (int i = 0; i < Runs; i++) { ct.ThrowIfCancellationRequested(); session.RunFloat(probe.Input, x, shape, probe.Output); }
        msGpu = sw.Elapsed.TotalMilliseconds / Runs;
        long usedAfterBurst = Used(gpu);
        for (int i = 0; i < 120; i++) session.RunFloat(probe.Input, x, shape, probe.Output);
        long usedAfterMany = Used(gpu);
        repeat = $"150 runs: video memory {usedAfterBurst / 1048576} -> {usedAfterMany / 1048576} MB ({(Math.Abs(usedAfterMany - usedAfterBurst) < 32L << 20 ? "stable" : "GROWING")})";
        try
        {
            var bs = (long[])shape.Clone(); bs[0] = 4; var bx = new float[n * 4]; for (int i = 0; i < 4; i++) Array.Copy(x, 0, bx, i * n, n);
            var sw2 = System.Diagnostics.Stopwatch.StartNew(); for (int i = 0; i < 5; i++) session.RunFloat(probe.Input, bx, bs, probe.Output);
            batch = $"batch of 4 works: {sw2.Elapsed.TotalMilliseconds / 5:0.0} ms per batch ({sw2.Elapsed.TotalMilliseconds / 20:0.0} ms per picture vs {msGpu:0.0} ms one at a time)";
        }
        catch (Exception ex) { batch = "batch of 4 not supported by this model: " + ex.Message.Split('\n')[0]; }
        stop.Cancel(); try { sampler?.Wait(2000); } catch { }

        long chosenDelta = usedAfterBurst - chosenBefore; long otherDelta = 0;
        foreach (var h in hw) if (gpu == null || h.Index != gpu.Index) otherDelta = Math.Max(otherDelta, Used(h) - otherBefore[h.Index]);

        // execution provider per node: profile a separate session on the same card
        int nGpu = 0, nCpu = 0; double share = 0;
        if (session.OnGpu && session.DmlDeviceId >= 0)
        {
            var prefix = Path.Combine(Path.GetTempPath(), "dupscout-ortprofile-" + Guid.NewGuid().ToString("N")[..8]);
            string? file = null;
            try
            {
                using var ps = AiSession.OpenProfiled(path, session.DmlDeviceId, prefix);
                for (int i = 0; i < 6; i++) AiSession.RunRaw(ps, probe, x, shape);
                file = ps.EndProfiling();
                (nGpu, nCpu, share) = ReadProfile(file);
            }
            catch (Exception ex) { log.Warn("profile failed: " + ex.Message); }
            finally { if (file != null) try { File.WriteAllBytes(file, Array.Empty<byte>()); } catch { } }   // truncated, not deleted: DupScout's only delete calls stay in the audited places (SafetyTests); the profile only ever lives in the temp folder
        }

        // CPU timing for comparison
        double msCpu = 0;
        using (var cpu = AiSession.Create(path, AiDevice.Cpu, log))
        {
            cpu.RunFloat(probe.Input, x, shape, probe.Output); var sw3 = System.Diagnostics.Stopwatch.StartNew(); for (int i = 0; i < 4; i++) cpu.RunFloat(probe.Input, x, shape, probe.Output);
            msCpu = sw3.Elapsed.TotalMilliseconds / 4;
        }
        var adapterName = session.Adapter?.Name; var bind = session.Binding;
        var onGpu = session.OnGpu;
        session.Dispose();
        GC.Collect(); GC.WaitForPendingFinalizers(); Thread.Sleep(300);
        long usedAfterDispose = Used(gpu);
        string cleanup = gpu == null ? "n/a (CPU)" : $"video memory after unloading: {usedAfterDispose / 1048576} MB (before loading {chosenBefore / 1048576} MB, loaded {usedAfterBurst / 1048576} MB): " + (usedAfterDispose <= chosenBefore + (32L << 20) ? "released" : "NOT fully released");
        return new ModelGpuResult(sp.Id, sp.Task, onGpu, onGpu ? $"GPU (DirectML), {adapterName}" : "CPU", adapterName, bind?.State, bind?.Detail, nGpu, nCpu, share,
            Math.Max(0, chosenDelta) / 1048576, Math.Max(0, otherDelta) / 1048576, msGpu, msCpu, repeat, batch, cleanup, peakUtil, null, null);
    }

    /// <summary>Nodes per execution provider and the share of kernel time spent on DirectML, from an ONNX Runtime profile.</summary>
    public static (int Gpu, int Cpu, double Share) ReadProfile(string file)
    {
        var nodesG = new HashSet<string>(); var nodesC = new HashSet<string>(); double tg = 0, tc = 0;
        string text; using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var sr = new StreamReader(fs)) text = sr.ReadToEnd();      // the profiler may still hold the file open for a moment
        using var doc = System.Text.Json.JsonDocument.Parse(text);
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (!e.TryGetProperty("cat", out var cat) || cat.GetString() != "Node") continue;
            if (!e.TryGetProperty("args", out var a) || !a.TryGetProperty("provider", out var pr)) continue;
            string name = e.GetProperty("name").GetString() ?? ""; double dur = e.TryGetProperty("dur", out var d) ? d.GetDouble() : 0;
            if (pr.GetString() == "DmlExecutionProvider") { nodesG.Add(name); tg += dur; } else { nodesC.Add(name); tc += dur; }
        }
        return (nodesG.Count, nodesC.Count, tg + tc > 0 ? tg / (tg + tc) : 0);
    }
}
