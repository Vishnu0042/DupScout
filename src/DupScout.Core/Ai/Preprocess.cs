using DupScout.Core.Analysis.Images;

namespace DupScout.Core.Ai;

/// <summary>Image -> model input tensors. Decoding is WIC (DCT-scaled for JPEG), so a 24 MP photo costs about as much as a 1 MP one.</summary>
public static class Preprocess
{
    /// <summary>
    /// BGRA at a size where the shortest side is <paramref name="shortSide"/> (aspect kept, never upscaled beyond the source), and at most 16 x shortSide x shortSide pixels (never over 40 megapixels):
    /// a very thin or flat picture was otherwise decoded at its own size, gigabytes from a small file. A picture up to 16:1 whose reduced size is within 40 megapixels is decoded as before.
    /// </summary>
    public static (byte[] Bgra, int W, int H)? LoadShortSide(string path, int shortSide)
    {
        long budget = Math.Min(40_000_000L, 16L * shortSide * shortSide);
        var bmp = WicDecoder.Load(path, h =>
        {
            double k = Math.Min((double)shortSide / Math.Min(h.Width, h.Height), Math.Sqrt((double)budget / ((double)h.Width * h.Height)));
            if (k >= 1) return (0, 0);
            int w = Math.Max(1, (int)Math.Round(h.Width * k)), t = Math.Max(1, (int)Math.Round(h.Height * k));
            // a side cannot go below 1 pixel, so the other one is cut to the budget as well
            if (w <= t) t = (int)Math.Min(t, budget / w); else w = (int)Math.Min(w, budget / t);
            return (w, t);
        }, out _);
        if (bmp == null) return null;
        var px = WicDecoder.ToBgra(bmp, out int w, out int h2);
        return (px, w, h2);
    }

    /// <summary>As <see cref="LoadShortSide"/>, then turned the way the photo's EXIF orientation says, so a phone portrait is upright for detectors (and boxes match what viewers show).</summary>
    public static (byte[] Bgra, int W, int H)? LoadUpright(string path, int shortSide)
    {
        var l = LoadShortSide(path, shortSide); if (l == null) return null;
        var o = Faces.ExifOrient.Read(path);
        return o == 1 ? l : Faces.ExifOrient.Apply(l.Value.Bgra, l.Value.W, l.Value.H, o);
    }

    /// <summary>Shortest side resized to <paramref name="resize"/>, centre crop size x size, RGB, (x/255 - mean)/std, CHW. Same recipe as the models' training pipelines.</summary>
    public static float[]? CenterCropChw(string path, int resize, int size, float[] mean, float[] std)
    {
        var l = LoadShortSide(path, resize); if (l == null) return null;
        var (bgra, w, h) = l.Value;
        (bgra, w, h) = LimitAspect(bgra, w, h);
        // area-resample the decoded image so its shortest side is exactly `resize` (decode may be larger or smaller than asked)
        double k = (double)resize / Math.Min(w, h);
        int rw = Math.Max(size, (int)Math.Round(w * k)), rh = Math.Max(size, (int)Math.Round(h * k));
        var rgb = new float[3][]; for (int c = 0; c < 3; c++) rgb[c] = new float[w * h];
        for (int i = 0; i < w * h; i++)
        {
            int a = bgra[i * 4 + 3]; float B = bgra[i * 4], G = bgra[i * 4 + 1], R = bgra[i * 4 + 2];
            if (a != 255) { float t = a / 255f, inv = 255f * (1 - t); B = B * t + inv; G = G * t + inv; R = R * t + inv; }
            rgb[0][i] = R; rgb[1][i] = G; rgb[2][i] = B;
        }
        int x0 = (rw - size) / 2, y0 = (rh - size) / 2;
        var o = new float[3 * size * size];
        for (int c = 0; c < 3; c++)
        {
            var r = ImageHashing.Resample(rgb[c], w, h, 0, 0, w, h, rw, rh);
            for (int y = 0; y < size; y++) for (int x = 0; x < size; x++)
                o[c * size * size + y * size + x] = (r[(y0 + y) * rw + x0 + x] / 255f - mean[c]) / std[c];
        }
        return o;
    }


    /// <summary>
    /// Keeps the middle of a picture more than 16 times as long as it is wide. Such a picture is enlarged by its short side, so a 1 x 16000 file would ask for gigabytes;
    /// only its middle is looked at afterwards anyway. Ordinary pictures and panoramas are returned as they are.
    /// </summary>
    public static (byte[] Bgra, int W, int H) LimitAspect(byte[] bgra, int w, int h)
    {
        int cw = (int)Math.Min(w, 16L * h), ch = (int)Math.Min(h, 16L * w);
        if (cw == w && ch == h) return (bgra, w, h);
        var cut = new byte[cw * ch * 4];
        for (int y = 0; y < ch; y++) Buffer.BlockCopy(bgra, (((h - ch) / 2 + y) * w + (w - cw) / 2) * 4, cut, y * cw * 4, cw * 4);
        return (cut, cw, ch);
    }

    /// <summary>Whole picture squashed to size x size (no crop; the SigLIP recipe), RGB, (x/255 - mean)/std, CHW.</summary>
    public static float[]? SquashChw(string path, int size, float[] mean, float[] std)
    {
        var l = LoadShortSide(path, size); if (l == null) return null;
        var (bgra, w, h) = l.Value;
        var rgb = new float[3][]; for (int c = 0; c < 3; c++) rgb[c] = new float[w * h];
        for (int i = 0; i < w * h; i++)
        {
            int a = bgra[i * 4 + 3]; float B = bgra[i * 4], G = bgra[i * 4 + 1], R = bgra[i * 4 + 2];
            if (a != 255) { float t = a / 255f, inv = 255f * (1 - t); B = B * t + inv; G = G * t + inv; R = R * t + inv; }
            rgb[0][i] = R; rgb[1][i] = G; rgb[2][i] = B;
        }
        var o = new float[3 * size * size];
        for (int c = 0; c < 3; c++)
        {
            var r = ImageHashing.Resample(rgb[c], w, h, 0, 0, w, h, size, size);
            for (int i = 0; i < size * size; i++) o[c * size * size + i] = (r[i] / 255f - mean[c]) / std[c];
        }
        return o;
    }

    public static readonly float[] HalfMean = { 0.5f, 0.5f, 0.5f }, HalfStd = { 0.5f, 0.5f, 0.5f };

    public static readonly float[] ImageNetMean = { 0.485f, 0.456f, 0.406f }, ImageNetStd = { 0.229f, 0.224f, 0.225f };
    public static readonly float[] ClipMean = { 0.48145466f, 0.4578275f, 0.40821073f }, ClipStd = { 0.26862954f, 0.26130258f, 0.27577711f };

    public static float[] L2(float[] v)
    {
        double ss = 0; foreach (var x in v) ss += (double)x * x;
        float inv = ss > 1e-24 && double.IsFinite(ss) ? (float)(1 / Math.Sqrt(ss)) : 0f;
        var r = new float[v.Length]; for (int i = 0; i < v.Length; i++) r[i] = v[i] * inv; return r;
    }

    public static float Dot(float[] a, float[] b) { float s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return s; }
}
