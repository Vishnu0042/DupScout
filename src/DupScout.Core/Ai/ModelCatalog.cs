namespace DupScout.Core.Ai;

public enum ModelRole { SimilarPhotos, TextSearch, Faces, Objects, FaceRecognition }

public sealed record ModelFile(string Name, string Url, long Bytes, string Sha256);

/// <summary>
/// One optional AI model: what it does in plain words, where its files come from, size, hardware needs and licence.
/// Facts here were checked on 2026-12-06 against the model cards / repositories; sizes and SHA-256 are of the exact files tested.
/// </summary>
public sealed record ModelInfo(
    string Id, string Name, ModelRole Role, string WhatItDoes, string Needs, string Version,
    string License, string LicenseNote, string Source, int RamMb, int VramMb, string Speed, IReadOnlyList<ModelFile> Files)
{
    public long TotalBytes => Files.Sum(f => f.Bytes);

    /// <summary>
    /// Identity of the exact model: id, version text and the name, size and SHA-256 of every file (not the URLs: a mirror change must not discard results).
    /// Whenever a catalogue entry gets a new file or hash this changes, which is what makes DupScout drop the results the old model produced.
    /// </summary>
    public string Fingerprint
    {
        get
        {
            var sb = new System.Text.StringBuilder().Append(Id).Append('\n').Append(Version);
            foreach (var f in Files) sb.Append('\n').Append(f.Name).Append('|').Append(f.Bytes).Append('|').Append(f.Sha256.ToLowerInvariant());
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString())))[..16].ToLowerInvariant();
        }
    }
}

public static class ModelCatalog
{
    const string Hf = "https://huggingface.co/";

    /// <summary>Bumped whenever the list of models or any model entry changes (informational; the per-model <see cref="ModelInfo.Fingerprint"/> is what invalidates stored results).</summary>
    public const int Revision = 2;

    public static readonly IReadOnlyList<ModelInfo> All = new[]
    {
        new ModelInfo("dinov2-small", "DINOv2 Small (visual similarity)", ModelRole.SimilarPhotos,
            "Finds photos that look alike (same scene, same kind of object, nearby shots). Results are listed as similar photos only, never as duplicates.",
            "Optional. Used by Photos > Similar photos. CPU is fine; a graphics card makes big libraries faster.",
            "dinov2-small (ViT-S/14, 384-d), ONNX export by Xenova, fp32", "Apache-2.0",
            "Meta's DINOv2 code and weights are Apache-2.0 per the facebook/dinov2-small model card (an older README copy elsewhere says non-commercial; the model card and repository LICENSE we checked say Apache-2.0).",
            Hf + "Xenova/dinov2-small", 220, 200, "measured (RTX 4050 laptop, 20-thread CPU), one photo at a time, decoding included: about 16 photos/s on the NVIDIA GPU (0.13 GB video memory), 7 on the Intel graphics, 13 on an idle CPU (4 while another program kept every core busy)",
            new[] { new ModelFile("model.onnx", Hf + "Xenova/dinov2-small/resolve/c2bb04a51fab207c420665f1946016107bffc701/onnx/model.onnx", 88459888, "83141175ec78b4ff9a2bb58a4c7c264ba0054d1c2e122e5a8114b79a8d4179ea") }),

        new ModelInfo("siglip2-b16", "SigLIP 2 base (search photos by description)", ModelRole.TextSearch,
            "Lets you type what you are looking for (\"a dog on a beach\", \"a screenshot\", \"snowy mountains\") and sorts photos into broad categories. Semantic matches are never treated as duplicates.",
            "Optional. Used by Photos > Discover. Works best with a graphics card (about 4 photos/s on the CPU alone). Mostly English text.",
            "Google SigLIP 2 base, patch 16, 224 px (768-d), ONNX export by onnx-community at commit ba1f3b0: image side fp32, text side int8", "Apache-2.0",
            "Apache-2.0 per the google/siglip2-base-patch16-224 model card. Trained on web-scale image-text data (WebLI), so it reflects web biases. The int8 text side and fp32 image side were chosen after measuring: an int8 image side lost about 19 points of category accuracy and fp16 files do not run on the CPU.",
            Hf + "onnx-community/siglip2-base-patch16-224-ONNX", 420, 450, "measured (RTX 4050 laptop), one photo at a time, decoding included: about 13-14 photos/s on the NVIDIA GPU (0.43 GB video memory), 4 on the Intel graphics, 3-5 on the CPU alone; the first description you type loads the text side (+0.35 GB memory), then a query takes about 15 ms",
            new[]
            {
                new ModelFile("vision_model.onnx", Hf + "onnx-community/siglip2-base-patch16-224-ONNX/resolve/ba1f3b0843f24bc5417d38e19c37b287d719b2f4/onnx/vision_model.onnx", 371807752, "c0573e3f4140c3a7c4e9cc5912bd6b26a033b46a6a8e8af26cbea262b163bcad"),
                new ModelFile("text_model_int8.onnx", Hf + "onnx-community/siglip2-base-patch16-224-ONNX/resolve/ba1f3b0843f24bc5417d38e19c37b287d719b2f4/onnx/text_model_int8.onnx", 283438275, "3a0603d3a00c05a80a6ded4743c16aaac7b1e62cdcc7e362e7ce418659b96400"),
                new ModelFile("tokenizer.json", Hf + "onnx-community/siglip2-base-patch16-224-ONNX/resolve/ba1f3b0843f24bc5417d38e19c37b287d719b2f4/tokenizer.json", 34363039, "cb9140fae3ac5122c972d37adf83e1248471a38147ad76f8215c8872c6fd8322"),
            }),

        new ModelInfo("yolox-m", "YOLOX-M (objects, people, pets)", ModelRole.Objects,
            "Spots 80 everyday kinds of things in a photo: people, dogs, cats, birds, horses, cars, bikes, boats, chairs and more, and counts the people. It does not know who anyone is.",
            "Optional. Used by Photos > Discover (things in photos) and People & albums (people count).",
            "YOLOX-M (COCO, 640 px), official Megvii release 0.1.1rc0, fp32", "Apache-2.0",
            "Apache-2.0 (Megvii YOLOX). Trained on COCO (80 classes). Measured on 150 held-out COCO photos: 48.2 AP versus 42.2 for the YOLOX-S model of DupScout 3.1.",
            "https://github.com/Megvii-BaseDetection/YOLOX", 230, 380, "measured (RTX 4050 laptop), one photo at a time, decoding included: about 6 photos/s on the NVIDIA GPU (27 ms in the model, 0.37 GB video memory; the rest is picture preparation, which parallel workers overlap), about 1.5-3.5 on the CPU alone (2.5 times slower than YOLOX-S); the Intel graphics returned different results from the CPU, so DupScout runs it on the CPU there",
            new[] { new ModelFile("yolox_m.onnx", "https://github.com/Megvii-BaseDetection/YOLOX/releases/download/0.1.1rc0/yolox_m.onnx", 101259744, "21ff6cfdeb53b013bac2249599e55f00bff3cfdfdab37ed7a4620818c1d15b3f") }),

        new ModelInfo("yunet", "YuNet (face finder)", ModelRole.Faces,
            "Finds where faces are in a photo so you can see small previews and count faces. Detection only: it never recognises or compares people, and nothing about a face is stored except its box.",
            "Optional and off until you turn People features on. Runs on the CPU in milliseconds.",
            "YuNet 2023-mar (OpenCV Model Zoo)", "MIT",
            "MIT (Shiqi Yu, libfacedetection). Trained on WIDER Face; works best on faces larger than about 10 px, less reliably on small, turned or covered faces.",
            Hf + "opencv/face_detection_yunet", 60, 0, "measured: about 6-13 photos/s on the CPU (photo decoding included; the face finder itself takes milliseconds)",
            new[] { new ModelFile("face_detection_yunet_2023mar.onnx", Hf + "opencv/face_detection_yunet/resolve/3cc26e7f1014a5ee5d74a42acee58bafc9d0a310/face_detection_yunet_2023mar.onnx", 232589, "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4") }),
        new ModelInfo("sface", "SFace (recognise the same person)", ModelRole.FaceRecognition,
            "Turns each face into a private 128-number template so DupScout can group photos of the same person and let you name them. Templates stay on this computer, encrypted for your Windows account. It needs the face finder too.",
            "Optional and off until you turn People features on. Runs on the processor, about 10 ms per face.",
            "SFace 2021-dec (OpenCV Model Zoo), MobileFaceNet trained with the SFace loss, fp32, 112 px aligned input", "Apache-2.0",
            "Apache-2.0 (OpenCV Model Zoo, SFace by Zhong et al.). Accuracy on LFW per the model card: 99.4%. Measured here on held-out photos in docs/V5_PEOPLE_REPORT.md. Like every face model it is less reliable on children growing up, strong angles, heavy occlusion and close relatives, and it can be less accurate across skin tones and ages that were rare in its training data; DupScout therefore leaves doubtful faces unsorted and never merges people on its own authority.",
            Hf + "opencv/face_recognition_sface", 90, 0, "measured (20-thread CPU): about 11 ms per photo with 8 workers including decoding and face finding",
            new[] { new ModelFile("face_recognition_sface_2021dec.onnx", Hf + "opencv/face_recognition_sface/resolve/3d7082438a6e4551e840c9b2bb60b71e8da4b524/face_recognition_sface_2021dec.onnx", 38696353, "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79") }),
    };

    public static ModelInfo? Find(string id) => All.FirstOrDefault(m => m.Id == id);
}
