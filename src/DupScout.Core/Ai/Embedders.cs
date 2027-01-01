namespace DupScout.Core.Ai;

/// <summary>DINOv2-small image embedding (CLS token, 384 values, L2-normalised). Visual similarity of whole photographs.</summary>
public sealed class DinoEmbedder(AiSession session) : IDisposable
{
    public const int Size = 224, Dim = 384;
    public static GpuProbe Probe => GpuProbe.Image("pixel_values", Size, "last_hidden_state", -2f, 2f);
    public string Provider => session.Provider;
    public AiSession Session => session;
    public float[]? Embed(string path)
    {
        var x = Preprocess.CenterCropChw(path, 256, Size, Preprocess.ImageNetMean, Preprocess.ImageNetStd);
        if (x == null) return null;
        var (data, shape) = session.RunFloat("pixel_values", x, new long[] { 1, 3, Size, Size }, "last_hidden_state");
        if (shape.Length != 3 || shape[2] != Dim) throw new InvalidDataException("Unexpected DINOv2 output shape.");
        return Preprocess.L2(data.AsSpan(0, Dim).ToArray());              // token 0 = CLS
    }

    /// <summary>Several photos in one model call. Entries are null for pictures that cannot be read. (Measured: on DirectML a batch is not faster per picture than single calls; on the CPU it is slightly faster.)</summary>
    public float[]?[] EmbedBatch(IReadOnlyList<string> paths)
    {
        var res = new float[paths.Count][]; var ok = new List<int>(); var buf = new List<float[]>();
        for (int i = 0; i < paths.Count; i++) { var x = Preprocess.CenterCropChw(paths[i], 256, Size, Preprocess.ImageNetMean, Preprocess.ImageNetStd); if (x != null) { ok.Add(i); buf.Add(x); } }
        if (ok.Count == 0) return res;
        int per = 3 * Size * Size; var all = new float[ok.Count * per];
        for (int k = 0; k < buf.Count; k++) Array.Copy(buf[k], 0, all, k * per, per);
        var (data, shape) = session.RunFloat("pixel_values", all, new long[] { ok.Count, 3, Size, Size }, "last_hidden_state");
        if (shape.Length != 3 || shape[0] != ok.Count || shape[2] != Dim) throw new InvalidDataException("Unexpected DINOv2 output shape.");
        int tokens = (int)shape[1];
        for (int k = 0; k < ok.Count; k++) res[ok[k]] = Preprocess.L2(data.AsSpan(k * tokens * Dim, Dim).ToArray());
        return res;
    }
    public void Dispose() => session.Dispose();
}

/// <summary>
/// SigLIP 2 (base, patch 16, 224 px) image and text embeddings in one shared 768-d space (L2-normalised): lets a typed description be compared with photos.
/// The image side may run on a graphics card (fp32); the text side is int8 and always runs on the CPU (a query takes a few milliseconds).
/// </summary>
public sealed class SigLipEmbedder : IDisposable
{
    private readonly Lazy<AiSession> _vision; private readonly Func<AiSession> textSession; private readonly Func<SigLipTokenizer> tokenizer;
    public SigLipEmbedder(AiSession vision, Func<AiSession> textSession, Func<SigLipTokenizer> tokenizer)
        : this(() => vision, textSession, tokenizer, preloaded: vision) { }
    /// <summary>The picture side is loaded when the first picture is embedded (it takes about 425 MB of video memory); typing a description only needs the text side.</summary>
    public SigLipEmbedder(Func<AiSession> visionFactory, Func<AiSession> textSession, Func<SigLipTokenizer> tokenizer, AiSession? preloaded = null)
    {
        _vision = preloaded != null ? new Lazy<AiSession>(() => preloaded) : new Lazy<AiSession>(visionFactory, LazyThreadSafetyMode.ExecutionAndPublication);
        if (preloaded != null) _ = _vision.Value;
        this.textSession = textSession; this.tokenizer = tokenizer;
    }
    private AiSession vision => _vision.Value;
    public bool VisionLoaded => _vision.IsValueCreated;
    /// <summary>The picture session if it has been loaded, else null (never loads it).</summary>
    public AiSession? VisionSessionIfLoaded => _vision.IsValueCreated ? _vision.Value : null;
    /// <summary>Loads the picture side now (used to fail early when the chosen graphics card cannot be used).</summary>
    public AiSession EnsureVision() => _vision.Value;
    // The text side (283 MB model, large tokenizer) is only loaded when a description is first typed; indexing photos needs only the image side.
    private AiSession? _text; private SigLipTokenizer? _tok; private readonly object _textGate = new();
    public bool TextLoaded => _text != null;
    public const int Size = 224, Dim = 768;
    public static GpuProbe Probe => GpuProbe.Image("pixel_values", Size, "pooler_output", -1f, 1f);
    public string Provider => _vision.IsValueCreated ? _vision.Value.Provider : "picture side not loaded";
    public AiSession VisionSession => vision;
    public float[]? EmbedImage(string path)
    {
        var x = Preprocess.SquashChw(path, Size, Preprocess.HalfMean, Preprocess.HalfStd);
        if (x == null) return null;
        var (data, shape) = vision.RunFloat("pixel_values", x, new long[] { 1, 3, Size, Size }, "pooler_output");
        if (data.Length != Dim) throw new InvalidDataException("Unexpected SigLIP image output.");
        return Preprocess.L2(data);
    }

    public float[]?[] EmbedImages(IReadOnlyList<string> paths)
    {
        var res = new float[paths.Count][]; var ok = new List<int>(); var buf = new List<float[]>();
        for (int i = 0; i < paths.Count; i++) { var x = Preprocess.SquashChw(paths[i], Size, Preprocess.HalfMean, Preprocess.HalfStd); if (x != null) { ok.Add(i); buf.Add(x); } }
        if (ok.Count == 0) return res;
        int per = 3 * Size * Size; var all = new float[ok.Count * per];
        for (int k = 0; k < buf.Count; k++) Array.Copy(buf[k], 0, all, k * per, per);
        var (data, shape) = vision.RunFloat("pixel_values", all, new long[] { ok.Count, 3, Size, Size }, "pooler_output");
        if (data.Length != ok.Count * Dim) throw new InvalidDataException("Unexpected SigLIP image output.");
        for (int k = 0; k < ok.Count; k++) res[ok[k]] = Preprocess.L2(data.AsSpan(k * Dim, Dim).ToArray());
        return res;
    }

    public float[] EmbedText(string query)
    {
        AiSession text; SigLipTokenizer tok;
        lock (_textGate) { _text ??= textSession(); _tok ??= tokenizer(); text = _text; tok = _tok; }
        var ids = tok.Encode(query);
        var (data, _) = text.RunInt64("input_ids", ids, new long[] { 1, ids.Length }, "pooler_output");
        if (data.Length != Dim) throw new InvalidDataException("Unexpected SigLIP text output.");
        return Preprocess.L2(data);
    }
    public void Dispose() { if (_vision.IsValueCreated) _vision.Value.Dispose(); lock (_textGate) { _text?.Dispose(); _text = null; } }
}
