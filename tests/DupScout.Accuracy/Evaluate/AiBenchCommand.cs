using System.Diagnostics;
using DupScout.Core.Ai;
using DupScout.Core.Hardware;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Accuracy;

/// <summary>
/// Inference speed and memory of each optional model: CPU, and every usable GPU through DirectML. Production code path (AiSession, the embedders, the detector, WIC decoding).
/// Usage: aibench [--photos N] [--photo-dir dir] [--models dir] [--only dino,sig,yolox,yunet] [--install] [--leak N]
///   --photo-dir  take the photos from this folder instead of the test collection (read-only; only counts and timings are printed)
///   --install    verify and copy the catalogue models from the models folder into the app's data folder (the folder the installed app reads)
///   --leak N     repeat N inferences per model and print working set and video memory at the start, middle and end
/// Video memory is read from DXGI (what Windows accounts to this process) and, when nvidia-smi exists, sampled for total use and utilisation while a GPU run is in progress.
/// </summary>
public static class AiBenchCommand
{
    public static int Run(string[] a)
    {
        var root = Cli.Root(a); int n = int.Parse(Cli.Opt(a, "--photos") ?? "40");
        var modelsDir = Cli.Opt(a, "--models") ?? Path.Combine(root.Root, "models");
        if (Cli.Flag(a, "--install")) return Install(modelsDir);
        var photoDir = Cli.Opt(a, "--photo-dir") ?? Path.Combine(root.Sources, "images");
        var photos = Directory.EnumerateFiles(photoDir, "*.*", SearchOption.AllDirectories)
            .Where(f => new[] { ".jpg", ".jpeg", ".png" }.Contains(Path.GetExtension(f).ToLowerInvariant())).OrderBy(f => f, StringComparer.Ordinal)
            .Where((f, i) => Cli.Opt(a, "--photo-dir") == null || i % 97 == 0).Take(n).ToList();   // a real folder: a sparse, deterministic sample
        int leak = int.Parse(Cli.Opt(a, "--leak") ?? "0");
        var cpu = HardwareInfo.GetCpu();
        Console.WriteLine($"{photos.Count} photos; CPU {cpu.Name} ({cpu.LogicalCores} threads); RAM {HardwareInfo.GetTotalRamBytes() / 1073741824.0:0.0} GB total, {HardwareInfo.GetAvailableRamBytes() / 1073741824.0:0.0} GB free");
        var gpus = HardwareInfo.GetGpus().Where(g => !g.IsSoftware).ToList();
        foreach (var g in gpus) { var vm = HardwareInfo.GetVideoMemory(g.Index); Console.WriteLine($"GPU #{g.Index}: {g.Name} ({g.Vendor}, {g.DedicatedVramBytes / 1048576} MB dedicated; process budget {(vm?.BudgetBytes ?? 0) / 1048576} MB, in use {(vm?.UsedBytes ?? 0) / 1048576} MB)"); }
        string F(string id, string f) { var p = Path.Combine(modelsDir, id, f); return p; }
        string only = Cli.Opt(a, "--only") ?? ""; bool Want(string k) => only.Length == 0 || only.Contains(k);

        var devices = new List<(string Name, AiDevice Dev, int Adapter)> { ("CPU", AiDevice.Cpu, -1) };
        foreach (var g in gpus) devices.Add(($"GPU #{g.Index} {g.Name}", new AiDevice(GpuMode.Manual, g.Index), g.Index));
        foreach (var (name, dev, adapter) in devices)
        {
            Console.WriteLine($"--- {name}");
            if (Want("dino")) Bench("DINOv2-small", adapter, () => new DinoEmbedder(AiSession.Create(F("dinov2-small", "model.onnx"), dev, null, DinoEmbedder.Probe)), (e, p) => e.Embed(p), e => e.Session, "pixel_values", new long[] { 1, 3, 224, 224 }, "last_hidden_state", photos, e => e.Provider, leak);
            if (Want("sig")) Bench("SigLIP2 image", adapter, () => new SigLipEmbedder(AiSession.Create(F("siglip2-b16", "vision_model.onnx"), dev, null, SigLipEmbedder.Probe), () => AiSession.Create(F("siglip2-b16", "text_model_int8.onnx"), AiDevice.Cpu), () => new SigLipTokenizer(F("siglip2-b16", "tokenizer.json"))), (e, p) => e.EmbedImage(p), e => e.VisionSession, "pixel_values", new long[] { 1, 3, 224, 224 }, "pooler_output", photos, e => e.Provider, leak);
            if (Want("yolox")) Bench("YOLOX-M objects", adapter, () => new ObjectDetector(AiSession.Create(F("yolox-m", "yolox_m.onnx"), dev, null, ObjectDetector.Probe)), (e, p) => e.Detect(p), e => e.Session, "images", new long[] { 1, 3, 640, 640 }, "output", photos, e => e.Provider, leak, batch: false);
        }
        Console.WriteLine("--- CPU only (always)");
        if (Want("yunet"))
        {
            var fd = new FaceDetector(F("yunet", "face_detection_yunet_2023mar.onnx"));
            Bench<FaceDetector>("YuNet faces", -1, () => fd, (e, p) => e.Detect(p), null, "", Array.Empty<long>(), "", photos, _ => "CPU", leak);
        }
        if (Want("sig"))
            using (var clip = new SigLipEmbedder(AiSession.Create(F("siglip2-b16", "vision_model.onnx"), AiDevice.Cpu), () => AiSession.Create(F("siglip2-b16", "text_model_int8.onnx"), AiDevice.Cpu), () => new SigLipTokenizer(F("siglip2-b16", "tokenizer.json"))))
            {
                var pr = Process.GetCurrentProcess(); pr.Refresh(); long t0 = pr.WorkingSet64; clip.EmbedText("warm up"); pr.Refresh(); Console.WriteLine($"SigLIP2 text side (loaded on first description): RAM +{(pr.WorkingSet64 - t0) / 1048576} MB"); var sw = Stopwatch.StartNew(); for (int i = 0; i < 20; i++) clip.EmbedText("a dog on a beach " + i); Console.WriteLine($"SigLIP2 text query: {sw.Elapsed.TotalMilliseconds / 20:0.0} ms each (CPU, int8)");
            }
        return 0;
    }

    static int Install(string modelsDir)
    {
        var store = new ModelStore(AppPaths.ModelDir);
        Console.WriteLine("installing into " + store.Root);
        foreach (var m in ModelCatalog.All)
        {
            var dir = Path.Combine(modelsDir, m.Id);
            if (store.State(m.Id, verifyHash: true).Installed) { Console.WriteLine($"  {m.Id}: already installed and verified"); continue; }
            store.Import(m.Id, dir);
            var st = store.State(m.Id, verifyHash: true);
            Console.WriteLine($"  {m.Id}: {(st.Installed ? "installed, SHA-256 verified" : "FAILED " + st.Problem)} ({st.BytesOnDisk / 1048576} MB)");
        }
        return 0;
    }

    static long VramUsed(int adapter) => adapter < 0 ? 0 : HardwareInfo.GetVideoMemory(adapter)?.UsedBytes ?? 0;

    /// <summary>Samples nvidia-smi (total memory used, utilisation) in the background; absent tool or no NVIDIA GPU = no samples.</summary>
    sealed class Smi : IDisposable
    {
        public int PeakMb, PeakUtil, Samples; readonly CancellationTokenSource _c = new(); readonly Task _t;
        public Smi(bool on) { _t = on ? Task.Run(Loop) : Task.CompletedTask; }
        void Loop()
        {
            while (!_c.IsCancellationRequested)
            {
                try
                {
                    var psi = new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.used,utilization.gpu --format=csv,noheader,nounits") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                    using var p = Process.Start(psi)!; var o = p.StandardOutput.ReadToEnd().Trim().Split(','); p.WaitForExit();
                    PeakMb = Math.Max(PeakMb, int.Parse(o[0].Trim())); PeakUtil = Math.Max(PeakUtil, int.Parse(o[1].Trim())); Samples++;
                }
                catch { return; }
                Thread.Sleep(100);
            }
        }
        public void Dispose() { _c.Cancel(); try { _t.Wait(2000); } catch { } }
    }

    static void Bench<T>(string name, int adapter, Func<T> make, Func<T, string, object?> run, Func<T, AiSession>? session, string input, long[] shape, string output, List<string> photos, Func<T, string> provider, int leak, bool batch = true) where T : IDisposable
    {
        try
        {
            var proc = Process.GetCurrentProcess(); proc.Refresh(); long ws0 = proc.WorkingSet64, vr0 = VramUsed(adapter);
            using var smi = new Smi(adapter >= 0); var sw0 = Stopwatch.StartNew();
            using var e = make(); run(e, photos[0]);                       // load + warm-up
            double load = sw0.Elapsed.TotalSeconds; proc.Refresh(); long ws1 = proc.WorkingSet64, vr1 = VramUsed(adapter);
            var sw = Stopwatch.StartNew(); int ok = 0;
            foreach (var p in photos.Skip(1)) if (run(e, p) != null) ok++;
            double secs = sw.Elapsed.TotalSeconds; proc.Refresh(); long vrPeak = Math.Max(vr1, VramUsed(adapter));
            string extra = "";
            if (session != null && shape.Length > 0)
            {
                var s = session(e); int per = 1; foreach (var d in shape.Skip(1)) per *= (int)d;
                var x1 = new float[per]; var rnd = new Random(3); for (int i = 0; i < per; i++) x1[i] = (float)rnd.NextDouble() * (input == "images" ? 255f : 1f);
                s.RunFloat(input, x1, shape, output); var m1 = Stopwatch.StartNew(); const int reps = 20; for (int i = 0; i < reps; i++) s.RunFloat(input, x1, shape, output);
                extra = $"model only {m1.Elapsed.TotalMilliseconds / reps:0.0} ms";
                if (batch)
                {
                    var x8 = new float[per * 8]; for (int i = 0; i < x8.Length; i++) x8[i] = x1[i % per]; var sh8 = (long[])shape.Clone(); sh8[0] = 8;
                    s.RunFloat(input, x8, sh8, output); var m8 = Stopwatch.StartNew(); for (int i = 0; i < 6; i++) s.RunFloat(input, x8, sh8, output);
                    extra += $", batch of 8: {m8.Elapsed.TotalMilliseconds / 48:0.0} ms each";
                }
                if (s.FallbackReason != null) extra += $" [fallback: {s.FallbackReason}]";
            }
            Console.WriteLine($"{name,-16} {provider(e),-44} load {load,5:0.0}s  {ok / secs,6:0.0} photos/s ({secs * 1000 / Math.Max(1, ok):0} ms each incl. decode, single thread)  RAM +{(ws1 - ws0) / 1048576} MB" +
                (adapter >= 0 ? $"  VRAM +{(vr1 - vr0) / 1048576} MB (peak +{(vrPeak - vr0) / 1048576})" + (smi.Samples > 0 ? $"  nvidia-smi peak {smi.PeakMb} MB used, {smi.PeakUtil}% util" : "") : "") + (extra.Length > 0 ? "  | " + extra : ""));
            if (leak > 0)
            {
                var rows = new List<string>(); var all = Enumerable.Range(0, leak).Select(i => photos[i % photos.Count]).ToList();
                for (int i = 0; i < leak; i++)
                {
                    run(e, all[i]);
                    if (i == 0 || i == leak / 2 || i == leak - 1) { GC.Collect(); proc.Refresh(); rows.Add($"run {i + 1}: RAM {proc.WorkingSet64 / 1048576} MB, VRAM {VramUsed(adapter) / 1048576} MB"); }
                }
                Console.WriteLine("    leak check: " + string.Join(" | ", rows));
            }
        }
        catch (Exception ex) { Console.WriteLine($"{name,-16} FAILED: {ex.GetType().Name}: {ex.Message}"); }
    }
}
