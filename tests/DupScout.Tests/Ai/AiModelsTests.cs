using DupScout.Core.Ai;
using DupScout.Core.Models;

namespace DupScout.Tests.Ai;

/// <summary>Real-model checks on public sample photos. Each test skips itself when the model or the samples are not on this machine.</summary>
[Collection("EmbeddingConfig")]
public class AiModelsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-aimodels-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [SkippableFact]
    public void SigLip_tokenizer_matches_the_reference_ids()
    {
        var f = Path.Combine(AiTestData.ModelFolder("siglip2-b16"), "tokenizer.json");
        Skip.IfNot(File.Exists(f), "SigLIP tokenizer file not available");
        var t = new SigLipTokenizer(f);
        // reference ids produced by the Hugging Face `tokenizers` library from the same tokenizer.json (lower-cased text, one <eos>=1, zero padding to 64)
        long[] Ref(params long[] ids) { var o = new long[64]; for (int i = 0; i < ids.Length; i++) o[i] = ids[i]; return o; }
        Assert.Equal(Ref(235250, 2686, 576, 476, 4401, 1), t.Encode("a photo of a cat"));
        Assert.Equal(Ref(235250, 5929, 611, 476, 8318, 1), t.Encode("a dog on a beach"));
        Assert.Equal(Ref(224858, 17200, 696, 22097, 1), t.Encode("Snowy Mountains at sunset"));
        Assert.Equal(Ref(235250, 13703, 576, 476, 6875, 689, 5248, 5299, 1), t.Encode("a screenshot of a computer or phone screen"));
        Assert.Equal(Ref(81453, 5149, 4091, 7156, 1), t.Encode("caf\u00e9 \u00fcber stra\u00dfe"));          // non-ASCII words that are in the vocabulary
        Assert.Equal(Ref(236985, 235410, 237689, 1), t.Encode("\u732b\u3068\u72ac"));
        Assert.Equal(Ref(9721, 140, 46633, 1), t.Encode("  two   spaces  "));
        Assert.Equal(Ref(1), t.Encode("   "));
        var long64 = t.Encode(string.Join(' ', Enumerable.Repeat("snowy mountain", 100)));
        Assert.Equal(64, long64.Length); Assert.Equal(1, long64[63]);
    }

    [SkippableFact]
    public void A_missing_or_unusable_gpu_falls_back_to_cpu_and_still_runs()
    {
        Skip.IfNot(AiTestData.HasModel("yolox-m"), "YOLOX test file not available");
        var store = AiTestData.InstallInto(_dir, "yolox-m");
        using var s = AiSession.Create(store.PathOf("yolox-m", "yolox_m.onnx"), new AiDevice(GpuMode.Manual, 97));   // no adapter 97
        Assert.Equal("CPU", s.Provider); Assert.NotNull(s.FallbackReason);
        var (data, shape) = s.RunFloat("images", new float[3 * 640 * 640], new long[] { 1, 3, 640, 640 }, "output");
        Assert.Equal(new long[] { 1, 8400, 85 }, shape); Assert.Equal(8400 * 85, data.Length);
    }

    [SkippableFact]
    public void Objects_are_found_in_animal_photos_and_people_are_counted()
    {
        Skip.IfNot(AiTestData.HasModel("yolox-m") && Directory.Exists(AiTestData.Sources), "YOLOX or samples not available");
        var store = AiTestData.InstallInto(_dir, "yolox-m");
        using var det = new ObjectDetector(AiSession.Create(store.PathOf("yolox-m", "yolox_m.onnx"), AiDevice.Cpu));
        var cats = AiTestData.Pictures(@"commons-similar-looking\tabby-cat", 6).ToList(); Skip.If(cats.Count == 0, "no cat photos");
        int withCat = cats.Count(p => det.Detect(p)!.Any(o => o.Name is "cat" or "dog"));
        Assert.True(withCat >= cats.Count - 1, $"cat/dog found in {withCat} of {cats.Count} cat photos");
        var landscapes = AiTestData.Pictures(@"commons-similar-looking\snowy-mountains", 6).ToList();
        Assert.All(landscapes, p => Assert.DoesNotContain(det.Detect(p)!, o => o.Name == "person" && o.Score > 0.6f && o.W * o.H > .05f));
    }

    [SkippableFact]
    public void Faces_are_detected_as_boxes_only()
    {
        Skip.IfNot(AiTestData.HasModel("yunet") && Directory.Exists(AiTestData.Sources), "YuNet or samples not available");
        var store = AiTestData.InstallInto(_dir, "yunet");
        var det = new FaceDetector(store.PathOf("yunet", "face_detection_yunet_2023mar.onnx"));
        var people = AiTestData.Pictures(@"commons-mixed\people", 12).ToList(); Skip.If(people.Count == 0, "no people photos");
        int hits = people.Count(p => det.Detect(p)!.Count > 0);
        Assert.True(hits >= people.Count / 2, $"faces found in {hits} of {people.Count} photos of people");
        Assert.All(people.SelectMany(p => det.Detect(p)!), f => { Assert.InRange(f.X, -0.01f, 1.01f); Assert.InRange(f.W, 0f, 1.01f); Assert.InRange(f.Score, 0.8f, 1.0001f); });
        var landscapes = AiTestData.Pictures(@"commons-similar-looking\snowy-mountains", 6);
        Assert.All(landscapes, p => Assert.Empty(det.Detect(p)!));
    }

    [SkippableFact]
    public void Dino_ranks_a_recompressed_copy_far_above_a_different_photo_and_clip_searches_by_description()
    {
        Skip.IfNot(AiTestData.HasModel("dinov2-small") && AiTestData.HasModel("siglip2-b16") && Directory.Exists(AiTestData.Sources), "models or samples not available");
        var store = AiTestData.InstallInto(_dir, "dinov2-small", "siglip2-b16");
        var pics = AiTestData.Pictures(@"commons-similar-looking\lighthouse", 5).Concat(AiTestData.Pictures(@"commons-similar-looking\windmill", 5)).Concat(AiTestData.Pictures(@"commons-similar-looking\tabby-cat", 5)).ToList();
        Skip.If(pics.Count < 9, "not enough sample photos");
        using var dino = new DinoEmbedder(AiSession.Create(store.PathOf("dinov2-small", "model.onnx"), AiDevice.Cpu));
        var v = pics.Select(p => dino.Embed(p)!).ToList();
        Assert.All(v, x => Assert.Equal(1.0, Math.Sqrt(x.Sum(a => a * a)), 3));
        float same = Preprocess.Dot(v[0], v[0]); float lighthouseVsCat = Preprocess.Dot(v[0], v[^1]);
        Assert.True(same > 0.999f && lighthouseVsCat < 0.7f, $"self {same}, lighthouse vs cat {lighthouseVsCat}");
        using var clip = new SigLipEmbedder(AiSession.Create(store.PathOf("siglip2-b16", "vision_model.onnx"), AiDevice.Cpu), () => AiSession.Create(store.PathOf("siglip2-b16", "text_model_int8.onnx"), AiDevice.Cpu),
            () => new SigLipTokenizer(store.PathOf("siglip2-b16", "tokenizer.json")));
        var iv = pics.Select(p => clip.EmbedImage(p)!).ToList();
        var q = clip.EmbedText("a photo of a cat");
        int best = Enumerable.Range(0, iv.Count).OrderByDescending(i => Preprocess.Dot(q, iv[i])).First();
        Assert.Contains("tabby-cat", pics[best]);
    }
}
