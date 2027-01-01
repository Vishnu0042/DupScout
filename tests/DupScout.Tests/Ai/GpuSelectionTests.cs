using DupScout.Core;
using DupScout.Core.Ai;
using DupScout.Core.Hardware;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Tests.Ai;

/// <summary>
/// "Dedicated GPU only" must mean the dedicated card. Regression tests for the 4.0.0 defect: an adapter ORDINAL was saved, adapter order changes between launches on
/// hybrid-graphics laptops, and the Intel GPU got the work although NVIDIA was chosen (YOLOX then failed its check there and silently ran on the CPU).
/// </summary>
[Collection("EmbeddingConfig")]
public class GpuSelectionTests : IDisposable
{
    static GpuAdapter Nvidia(int i) => new(i, "NVIDIA GeForce RTX 4050 Laptop GPU", "NVIDIA", 5920L << 20, false, 0x10DE, 0x28E1, 0x3D0617AA, 0x11);
    static GpuAdapter Intel(int i) => new(i, "Intel(R) UHD Graphics", "Intel", 128L << 20, false, 0x8086, 0xA788, 0x3D0617AA, 0x22);
    static GpuAdapter Basic(int i) => new(i, "Microsoft Basic Render Driver", "Microsoft", 0, true, 0x1414, 0x8C, 0, 0x33);
    public void Dispose() => HardwareInfo.SetGpusForTests(null);

    [Fact]
    public void Dedicated_selection_follows_the_card_not_its_position()
    {
        foreach (var order in new[] { new[] { Nvidia(0), Intel(1), Basic(2) }, new[] { Intel(0), Nvidia(1), Basic(2) } })
        {
            var id = Nvidia(0).StableId;
            var byId = GpuSelector.Resolve(AiDevice.Dedicated(id), order);
            var best = GpuSelector.Resolve(AiDevice.Dedicated(null), order);
            var auto = GpuSelector.Resolve(AiDevice.Auto, order);
            Assert.Equal("NVIDIA", byId.Adapter!.Vendor); Assert.Equal("NVIDIA", best.Adapter!.Vendor); Assert.Equal("NVIDIA", auto.Adapter!.Vendor);
            Assert.Null(byId.Error);
        }
    }

    [Fact]
    public void Dedicated_never_picks_an_integrated_gpu_and_says_why()
    {
        var onlyIntel = new[] { Intel(0), Basic(1) };
        var r = GpuSelector.Resolve(AiDevice.Dedicated(null), onlyIntel);
        Assert.Null(r.Adapter); Assert.Contains("No dedicated graphics card", r.Error);
        var wrongId = GpuSelector.Resolve(AiDevice.Dedicated(Nvidia(0).StableId), onlyIntel);     // the saved card is gone (eGPU unplugged): no substitute
        Assert.Null(wrongId.Adapter); Assert.Contains("not available", wrongId.Error);
    }

    [Fact]
    public void Automatic_prefers_the_discrete_card_but_may_use_an_integrated_one_when_it_is_all_there_is()
    {
        Assert.Equal("NVIDIA", GpuSelector.Resolve(AiDevice.Auto, new[] { Intel(0), Nvidia(1) }).Adapter!.Vendor);
        Assert.Equal("Intel", GpuSelector.Resolve(AiDevice.Auto, new[] { Intel(0) }).Adapter!.Vendor);
        Assert.Null(GpuSelector.Resolve(AiDevice.Cpu, new[] { Nvidia(0) }).Adapter);
    }

    [Fact]
    public void Old_4_0_0_settings_with_an_ordinal_become_dedicated_gpu_only_without_the_ordinal()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"AiDevice\":\"Gpu\",\"AiAdapterIndex\":1}")!;
        var s = AppSettings.Migrate(old);
        Assert.Equal("Dedicated", s.AiDevice); Assert.Null(s.AiAdapterId); Assert.Equal(0, s.AiAdapterIndex);
        var dev = AppServices.DeviceFromSettings(s);
        Assert.True(dev.IsDedicated); Assert.Null(dev.AdapterId);
        Assert.Equal(AiDevice.Cpu, AppServices.DeviceFromSettings(new AppSettings { AiDevice = "Cpu" }));
        Assert.Equal(AiDevice.Auto, AppServices.DeviceFromSettings(new AppSettings()));
    }

    [Fact]
    public void Settings_round_trip_keeps_the_stable_card_id()
    {
        var path = Path.Combine(Path.GetTempPath(), "dupscout-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        try
        {
            new AppSettings { AiDevice = "Dedicated", AiAdapterId = Nvidia(0).StableId }.Save(path);
            var back = AppSettings.Load(path);
            Assert.Equal("Dedicated", back.AiDevice); Assert.Equal("10DE:28E1:3D0617AA", back.AiAdapterId);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void Strict_session_throws_instead_of_falling_back_when_no_dedicated_card_exists()
    {
        var model = Path.Combine(Path.GetTempPath(), "dupscout-fake-" + Guid.NewGuid().ToString("N")[..8] + ".onnx");
        File.WriteAllText(model, "not a model; the card check happens before the file is opened");
        try
        {
            HardwareInfo.SetGpusForTests(new[] { Intel(0), Basic(1) });
            var ex = Assert.Throws<GpuUnavailableException>(() => AiSession.Create(model, AiDevice.Dedicated(null)));
            Assert.Contains("No dedicated graphics card", ex.Message);
        }
        finally { try { File.Delete(model); } catch { } }
    }

    // ---------------- real hardware (skipped on machines without the models or a dedicated card) ----------------
    static string Model(string id, string file) => Path.Combine(AiTestData.ModelFolder(id), file);
    static GpuAdapter NeedDiscrete() { var g = HardwareInfo.GetGpus(true).FirstOrDefault(x => x.IsDiscrete); Skip.If(g == null, "no dedicated graphics card"); return g!; }

    [SkippableTheory]
    [InlineData("dinov2-small", "model.onnx")]
    [InlineData("siglip2-b16", "vision_model.onnx")]
    [InlineData("yolox-m", "yolox_m.onnx")]
    public void Dedicated_gpu_only_runs_each_model_on_the_dedicated_card_and_not_on_any_other(string id, string file)
    {
        Skip.IfNot(AiTestData.HasModel(id), id + " not installed here"); var g = NeedDiscrete();
        var probe = id == "dinov2-small" ? DinoEmbedder.Probe : id == "yolox-m" ? ObjectDetector.Probe : SigLipEmbedder.Probe;
        var others = HardwareInfo.GetGpus(true).Where(x => !x.IsSoftware && x.StableId != g.StableId).ToList();
        var othersBefore = others.Select(o => HardwareInfo.GetVideoMemory(o.Index)?.UsedBytes ?? 0).ToList();
        using var s = AiSession.Create(Model(id, file), AiDevice.Dedicated(null), NullLog.Instance, probe);
        Assert.True(s.OnGpu, s.FallbackReason); Assert.Equal(g.StableId, s.Adapter!.StableId); Assert.Equal(BindingState.Verified, s.Binding!.State);
        for (int i = 0; i < 5; i++) s.RunFloat(probe.Input, new float[probe.Shape.Aggregate(1L, (a, b) => a * b)], probe.Shape, probe.Output);
        for (int i = 0; i < others.Count; i++)
            Assert.True((HardwareInfo.GetVideoMemory(others[i].Index)?.UsedBytes ?? 0) - othersBefore[i] < (4L << 20), $"video memory grew on {others[i].Name}");
    }

    [SkippableFact]
    public void A_wrong_input_shape_is_the_callers_error_and_does_not_turn_a_gpu_session_into_a_cpu_session()
    {
        Skip.IfNot(AiTestData.HasModel("yolox-m"), "model not installed here"); NeedDiscrete();
        using var s = AiSession.Create(Model("yolox-m", "yolox_m.onnx"), AiDevice.Auto, NullLog.Instance, ObjectDetector.Probe);
        Skip.IfNot(s.OnGpu, "model did not run on the GPU here");
        var shape = new long[] { 4, 3, 640, 640 };    // YOLOX is exported for batch 1: ONNX Runtime rejects this input
        Assert.ThrowsAny<Exception>(() => s.RunFloat("images", new float[4 * 3 * 640 * 640], shape, "output"));
        Assert.True(s.OnGpu, "a caller error moved the session to the CPU"); Assert.Null(s.FallbackReason);
        s.RunFloat("images", new float[3 * 640 * 640], new long[] { 1, 3, 640, 640 }, "output");    // and the session still works on the GPU
        Assert.True(s.OnGpu);
    }

    [SkippableFact]
    public void A_gpu_failure_during_work_is_an_error_in_dedicated_mode_but_continues_on_the_cpu_in_automatic_mode()
    {
        Skip.IfNot(AiTestData.HasModel("dinov2-small"), "model not installed here"); NeedDiscrete();
        var x = new float[3 * 224 * 224]; var shape = new long[] { 1, 3, 224, 224 };
        using (var strict = AiSession.Create(Model("dinov2-small", "model.onnx"), AiDevice.Dedicated(null), NullLog.Instance, DinoEmbedder.Probe))
        {
            Assert.True(strict.OnGpu); strict.SimulateGpuFailureOnNextRun();
            var ex = Assert.Throws<GpuUnavailableException>(() => strict.RunFloat("pixel_values", x, shape, "last_hidden_state"));
            Assert.Contains("does not continue on the CPU", ex.Message); Assert.True(strict.OnGpu, "a strict session must not silently become a CPU session");
        }
        using (var auto = AiSession.Create(Model("dinov2-small", "model.onnx"), AiDevice.Auto, NullLog.Instance, DinoEmbedder.Probe))
        {
            Assert.True(auto.OnGpu); auto.SimulateGpuFailureOnNextRun();
            auto.RunFloat("pixel_values", x, shape, "last_hidden_state");       // continues
            Assert.False(auto.OnGpu); Assert.Contains("continued on CPU", auto.FallbackReason);
        }
    }

    [SkippableFact]
    public void A_wrong_directml_device_id_is_detected_by_measurement_and_corrected_never_used_silently()
    {
        Skip.IfNot(AiTestData.HasModel("dinov2-small"), "model not installed here"); var g = NeedDiscrete();
        var hw = HardwareInfo.GetGpus(true).Where(x => !x.IsSoftware).ToList(); Skip.If(hw.Count < 2, "needs a second graphics card to point at");
        var wrong = hw.First(x => x.StableId != g.StableId);
        try
        {
            AiSession.SeedDmlOrdinalForTests(g, wrong.Index);      // as if DirectML numbered the cards differently from DXGI
            using var s = AiSession.Create(Model("dinov2-small", "model.onnx"), AiDevice.Dedicated(null), NullLog.Instance, DinoEmbedder.Probe);
            Assert.True(s.OnGpu); Assert.Equal(g.StableId, s.Adapter!.StableId); Assert.Equal(BindingState.Verified, s.Binding!.State);
            Assert.NotEqual(wrong.Index, s.DmlDeviceId);
        }
        finally { AiSession.SeedDmlOrdinalForTests(g, null); }
    }

    [SkippableFact]
    public void The_full_gpu_test_verifies_every_model_that_can_use_the_card_and_lists_the_cpu_only_ones_with_reasons()
    {
        Skip.IfNot(AiTestData.HasModel("dinov2-small") && AiTestData.HasModel("siglip2-b16") && AiTestData.HasModel("yolox-m"), "models not installed here"); NeedDiscrete();
        var rep = GpuTest.Run(new ModelStore(AiTestData.Models), AiDevice.Dedicated(null));
        Assert.Null(rep.ModeError); Assert.True(rep.AllVerified, string.Join("; ", rep.Models.Select(m => $"{m.Task}: {m.Binding} {m.Error}")));
        Assert.All(rep.Models.Where(m => m.Limitation == null), m => { Assert.True(m.RanOnGpu); Assert.True(m.GpuTimeShare > 0.8, $"{m.Task} share {m.GpuTimeShare}"); Assert.Contains("stable", m.RepeatNote); Assert.Contains("released", m.CleanupNote); });
        Assert.Contains(rep.Models, m => m.ModelId == "yunet" || !AiTestData.HasModel("yunet"));
    }
}
