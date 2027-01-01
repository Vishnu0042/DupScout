using DupScout.Core.Analysis.Images;
using OpenCvSharp;

namespace DupScout.Core.Ai;

/// <summary>A detected face: only where it is. No landmarks, no embedding, no identity: nothing that could be used to recognise a person is kept.</summary>
public readonly record struct FaceBox(float X, float Y, float W, float H, float Score);

/// <summary>A detected object in original-image pixels, with its COCO class.</summary>
public readonly record struct ObjectBox(int Class, float Score, float X, float Y, float W, float H)
{
    public string Name => Coco.Names[Class];
}

/// <summary>YuNet face detection (OpenCV DNN on CPU). Detection only.</summary>
public sealed class FaceDetector : IDisposable
{
    private readonly string _model; [ThreadStatic] private static Dictionary<(string, int, int), FaceDetectorYN>? _dets;
    public const double MinScore = 0.80;
    public FaceDetector(string modelPath) { _model = modelPath; }

    public List<FaceBox>? Detect(string path)
    {
        var l = Preprocess.LoadUpright(path, 640);   // faces larger than ~10 px at 640 are found; keeps big photos fast
        if (l == null) return null;
        var (bgra, w, h) = l.Value;
        var rgb = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            int a = bgra[i * 4 + 3]; byte B = bgra[i * 4], G = bgra[i * 4 + 1], R = bgra[i * 4 + 2];
            if (a != 255) { float t = a / 255f, inv = 255f * (1 - t); B = (byte)(B * t + inv); G = (byte)(G * t + inv); R = (byte)(R * t + inv); }
            rgb[i * 3] = B; rgb[i * 3 + 1] = G; rgb[i * 3 + 2] = R;   // BGR for OpenCV
        }
        // keep the longest side <= 960 for detection speed (YuNet is fully convolutional)
        using var m = Mat.FromPixelData(h, w, MatType.CV_8UC3, rgb);
        double k = Math.Min(1.0, 960.0 / Math.Max(w, h));
        using var img = k < 1 ? m.Resize(new Size((int)(w * k), (int)(h * k))) : m.Clone();
        // the OpenCV wrapper fixes the input size at creation; detectors are tiny (0.2 MB model), so keep a few per thread, one per image size
        _dets ??= new();
        if (!_dets.TryGetValue((_model, img.Width, img.Height), out var det))
        {
            if (_dets.Count >= 8) { foreach (var d in _dets.Values) d.Dispose(); _dets.Clear(); }
            _dets[(_model, img.Width, img.Height)] = det = FaceDetectorYN.Create(_model, "", new Size(img.Width, img.Height), (float)MinScore, 0.3f, 5000);
        }
        using var faces = new Mat();
        det.Detect(img, faces);
        var res = new List<FaceBox>();
        double sx = (double)w / img.Width, sy = (double)h / img.Height;
        for (int r = 0; r < faces.Rows; r++)
        {
            float x = faces.At<float>(r, 0), y = faces.At<float>(r, 1), fw = faces.At<float>(r, 2), fh = faces.At<float>(r, 3), s = faces.At<float>(r, 14);
            if (s < MinScore) continue;
            res.Add(new FaceBox((float)(x * sx), (float)(y * sy), (float)(fw * sx), (float)(fh * sy), s));   // relative to the (aspect-preserving) decode
        }
        // normalise to 0..1 so the box survives any later resize
        return res.Select(f => new FaceBox(f.X / w, f.Y / h, f.W / w, f.H / h, f.Score)).ToList();
    }
    public void Dispose() { }
}

/// <summary>YOLOX-M object detection (COCO 80 classes: people, pets and animals, vehicles, everyday objects) through ONNX Runtime: CPU or GPU with automatic fallback. Same input/output format as every YOLOX size.</summary>
public sealed class ObjectDetector(AiSession session) : IDisposable
{
    public const int Size = 640; public const float ScoreMin = 0.40f, NmsIou = 0.45f;
    public static GpuProbe Probe => GpuProbe.Image("images", Size, "output", 0f, 255f);
    public string Provider => session.Provider;
    public AiSession Session => session;

    public List<ObjectBox>? Detect(string path)
    {
        var l = Preprocess.LoadUpright(path, 640); if (l == null) return null;
        var (bgra, w, h) = l.Value;
        // letterbox: longest side -> 640, pad with 114, BGR 0..255 float, CHW (the YOLOX export in the OpenCV zoo expects exactly this)
        double r = Math.Min((double)Size / w, (double)Size / h);
        int nw = Math.Max(1, (int)Math.Round(w * r)), nh = Math.Max(1, (int)Math.Round(h * r));
        var chan = new float[3][]; for (int c = 0; c < 3; c++) chan[c] = new float[w * h];
        for (int i = 0; i < w * h; i++)
        {
            int a = bgra[i * 4 + 3]; float B = bgra[i * 4], G = bgra[i * 4 + 1], R = bgra[i * 4 + 2];
            if (a != 255) { float t = a / 255f, inv = 255f * (1 - t); B = B * t + inv; G = G * t + inv; R = R * t + inv; }
            chan[0][i] = B; chan[1][i] = G; chan[2][i] = R;
        }
        var x = new float[3 * Size * Size]; Array.Fill(x, 114f);
        for (int c = 0; c < 3; c++)
        {
            var rs = ImageHashing.Resample(chan[c], w, h, 0, 0, w, h, nw, nh);
            for (int yy = 0; yy < nh; yy++) Array.Copy(rs, yy * nw, x, c * Size * Size + yy * Size, nw);
        }
        var (o, shape) = session.RunFloat("images", x, new long[] { 1, 3, Size, Size }, "output");
        if (shape.Length != 3 || shape[2] != 85) throw new InvalidDataException("Unexpected YOLOX output shape.");
        int n = (int)shape[1];
        var cands = new List<ObjectBox>();
        int idx = 0;
        foreach (int stride in new[] { 8, 16, 32 })
        {
            int g = Size / stride;
            for (int gy = 0; gy < g; gy++) for (int gx = 0; gx < g; gx++, idx++)
            {
                if (idx >= n) break;
                int b = idx * 85; float obj = o[b + 4]; if (obj < ScoreMin) continue;
                int best = 0; float bs = 0; for (int c = 0; c < 80; c++) if (o[b + 5 + c] > bs) { bs = o[b + 5 + c]; best = c; }
                float score = obj * bs; if (score < ScoreMin) continue;
                float cx = (o[b] + gx) * stride, cy = (o[b + 1] + gy) * stride, bw = MathF.Exp(o[b + 2]) * stride, bh = MathF.Exp(o[b + 3]) * stride;
                float x0 = Math.Clamp((float)((cx - bw / 2) / r), 0, w), y0 = Math.Clamp((float)((cy - bh / 2) / r), 0, h);
                float x1 = Math.Clamp((float)((cx + bw / 2) / r), 0, w), y1 = Math.Clamp((float)((cy + bh / 2) / r), 0, h);
                if (x1 - x0 < 4 || y1 - y0 < 4) continue;
                cands.Add(new ObjectBox(best, score, x0 / w, y0 / h, (x1 - x0) / w, (y1 - y0) / h));   // 0..1 relative boxes
            }
        }
        var keep = new List<ObjectBox>();
        foreach (var grp in cands.GroupBy(c => c.Class))
            foreach (var c in grp.OrderByDescending(c => c.Score))
                if (keep.All(k => k.Class != c.Class || Iou(k, c) < NmsIou)) keep.Add(c);
        return keep.OrderByDescending(k => k.Score).Take(100).ToList();
    }

    static float Iou(ObjectBox a, ObjectBox b)
    {
        float x0 = Math.Max(a.X, b.X), y0 = Math.Max(a.Y, b.Y), x1 = Math.Min(a.X + a.W, b.X + b.W), y1 = Math.Min(a.Y + a.H, b.Y + b.H);
        float i = Math.Max(0, x1 - x0) * Math.Max(0, y1 - y0), u = a.W * a.H + b.W * b.H - i;
        return u <= 0 ? 0 : i / u;
    }
    public void Dispose() => session.Dispose();
}

public static class Coco
{
    public static readonly string[] Names =
    {
        "person","bicycle","car","motorcycle","airplane","bus","train","truck","boat","traffic light","fire hydrant","stop sign","parking meter","bench",
        "bird","cat","dog","horse","sheep","cow","elephant","bear","zebra","giraffe","backpack","umbrella","handbag","tie","suitcase","frisbee","skis",
        "snowboard","sports ball","kite","baseball bat","baseball glove","skateboard","surfboard","tennis racket","bottle","wine glass","cup","fork","knife",
        "spoon","bowl","banana","apple","sandwich","orange","broccoli","carrot","hot dog","pizza","donut","cake","chair","couch","potted plant","bed",
        "dining table","toilet","tv","laptop","mouse","remote","keyboard","cell phone","microwave","oven","toaster","sink","refrigerator","book","clock",
        "vase","scissors","teddy bear","hair drier","toothbrush"
    };
    /// <summary>Plain-language groups for the Discover page.</summary>
    public static readonly Dictionary<string, string[]> Groups = new()
    {
        ["People"] = new[] { "person" },
        ["Pets and animals"] = new[] { "cat", "dog", "bird", "horse", "sheep", "cow", "elephant", "bear", "zebra", "giraffe" },
        ["Vehicles"] = new[] { "bicycle", "car", "motorcycle", "airplane", "bus", "train", "truck", "boat" },
        ["Food and drink"] = new[] { "banana", "apple", "sandwich", "orange", "broccoli", "carrot", "hot dog", "pizza", "donut", "cake", "bottle", "wine glass", "cup", "bowl" },
        ["Indoor things"] = new[] { "chair", "couch", "bed", "dining table", "tv", "laptop", "book", "clock", "vase", "potted plant" },
    };
}
