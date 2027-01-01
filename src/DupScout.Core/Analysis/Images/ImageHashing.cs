namespace DupScout.Core.Analysis.Images;

/// <summary>Perceptual hash primitives and feature computation from a small decoded BGRA image (typically ~128x128).</summary>
public static class ImageHashing
{
    const int N = 32;                       // working size for DCT / dihedral hashes
    public const double FlatStdDev = 3.0;   // 32x32 luma std-dev below which an image is "flat"
    const double FlatWindowStdDev = 6.0;
    // crop windows: (scale of each dimension, anchors per axis) - measured on random crops: more scales/anchors = more crops found
    static readonly (double Scale, int Anchors)[] WindowGrid = { (0.90, 3), (0.80, 4), (0.70, 4) };
    static readonly float[] Cos = BuildCos();   // Cos[u*N+x], u in 0..8

    static float[] BuildCos()
    {
        var c = new float[9 * N];
        for (int u = 0; u < 9; u++)
            for (int x = 0; x < N; x++) c[u * N + x] = (float)Math.Cos((2 * x + 1) * u * Math.PI / (2 * N));
        return c;
    }

    // ---- resampling -------------------------------------------------------------------------------------------------

    static (int[] start, float[][] w) Weights(double a, double b, int dn, int sn)
    {
        var start = new int[dn]; var w = new float[dn][];
        for (int i = 0; i < dn; i++)
        {
            double lo = Math.Max(0, a + (b - a) * i / dn), hi = Math.Min(sn, a + (b - a) * (i + 1) / dn);
            if (hi <= lo) hi = Math.Min(sn, lo + 1e-3);
            int s0 = Math.Min((int)lo, sn - 1), s1 = Math.Max(s0 + 1, (int)Math.Ceiling(hi));
            s1 = Math.Min(s1, sn);
            var ws = new float[s1 - s0]; double tot = 0;
            for (int s = s0; s < s1; s++) { double ov = Math.Min(hi, s + 1) - Math.Max(lo, s); ws[s - s0] = (float)Math.Max(ov, 1e-6); tot += ws[s - s0]; }
            for (int k = 0; k < ws.Length; k++) ws[k] /= (float)tot;
            start[i] = s0; w[i] = ws;
        }
        return (start, w);
    }

    /// <summary>Area-average the source rectangle [x0,x1)x[y0,y1) (fractional pixels allowed) down (or up) to dw x dh.</summary>
    public static float[] Resample(float[] src, int sw, int sh, double x0, double y0, double x1, double y1, int dw, int dh)
    {
        var (xs, xw) = Weights(x0, x1, dw, sw);
        var (ys, yw) = Weights(y0, y1, dh, sh);
        int r0 = ys[0], r1 = ys[dh - 1] + yw[dh - 1].Length;
        var tmp = new float[(r1 - r0) * dw];
        for (int r = r0; r < r1; r++)
            for (int i = 0; i < dw; i++)
            {
                float acc = 0; var ws = xw[i]; int s0 = xs[i], row = r * sw;
                for (int k = 0; k < ws.Length; k++) acc += src[row + s0 + k] * ws[k];
                tmp[(r - r0) * dw + i] = acc;
            }
        var dst = new float[dw * dh];
        for (int j = 0; j < dh; j++)
            for (int i = 0; i < dw; i++)
            {
                float acc = 0; var ws = yw[j]; int s0 = ys[j] - r0;
                for (int k = 0; k < ws.Length; k++) acc += tmp[(s0 + k) * dw + i] * ws[k];
                dst[j * dw + i] = acc;
            }
        return dst;
    }

    // ---- hashes -----------------------------------------------------------------------------------------------------

    static ulong MedianBits(Span<float> v)
    {
        Span<float> sorted = stackalloc float[64];
        v.CopyTo(sorted); sorted.Sort();
        float med = (sorted[31] + sorted[32]) * 0.5f;
        ulong h = 0;
        for (int i = 0; i < 64; i++) if (v[i] > med) h |= 1UL << i;
        return h;
    }

    /// <summary>64-bit DCT hash of a 32x32 gray image: 63 lowest AC coefficients of the 8x8 block + coefficient (8,0), median threshold.</summary>
    public static ulong PHash(float[] g)
    {
        Span<float> rows = stackalloc float[N * 8];
        for (int y = 0; y < N; y++)
            for (int u = 0; u < 8; u++)
            {
                float acc = 0;
                for (int x = 0; x < N; x++) acc += g[y * N + x] * Cos[u * N + x];
                rows[y * 8 + u] = acc;
            }
        Span<float> coef = stackalloc float[64];
        int k = 0;
        for (int v = 0; v < 8; v++)
            for (int u = 0; u < 8; u++)
            {
                if (u == 0 && v == 0) continue;
                float acc = 0;
                for (int y = 0; y < N; y++) acc += rows[y * 8 + u] * Cos[v * N + y];
                coef[k++] = acc;
            }
        float last = 0;
        for (int y = 0; y < N; y++) last += rows[y * 8] * Cos[8 * N + y];
        coef[k] = last;
        return MedianBits(coef);
    }

    /// <summary>Gradient hash: left &gt; right over a 9x8 resample.</summary>
    public static ulong DHash(float[] g)
    {
        var r = Resample(g, N, N, 0, 0, N, N, 9, 8);
        ulong h = 0;
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++) if (r[y * 9 + x] > r[y * 9 + x + 1]) h |= 1UL << (y * 8 + x);
        return h;
    }

    public static ulong AHash(float[] g)
    {
        var r = Resample(g, N, N, 0, 0, N, N, 8, 8);
        float mean = r.Average();
        ulong h = 0;
        for (int i = 0; i < 64; i++) if (r[i] > mean) h |= 1UL << i;
        return h;
    }

    /// <summary>Full 3-level 2-D Haar transform of the 8x8 resample; sign of each coefficient against the median.</summary>
    public static ulong WaveletHash(float[] g)
    {
        var a = Resample(g, N, N, 0, 0, N, N, 8, 8);
        var t = new float[8];
        for (int size = 8; size >= 2; size /= 2)
        {
            for (int y = 0; y < size; y++) Haar(a, y * 8, 1, size, t);
            for (int x = 0; x < size; x++) Haar(a, x, 8, size, t);
        }
        return MedianBits(a);
    }

    static void Haar(float[] a, int off, int stride, int n, float[] t)
    {
        for (int i = 0; i < n / 2; i++)
        {
            float p = a[off + 2 * i * stride], q = a[off + (2 * i + 1) * stride];
            t[i] = (p + q) * 0.5f; t[n / 2 + i] = (p - q) * 0.5f;
        }
        for (int i = 0; i < n; i++) a[off + i * stride] = t[i];
    }

    // ---- dihedral orientations --------------------------------------------------------------------------------------

    /// <summary>Orientation o: bit2 = mirror horizontally first, bits0-1 = number of 90-degree clockwise rotations.</summary>
    public static T[] Orient<T>(T[] s, int n, int o)
    {
        var t = s;
        if ((o & 4) != 0)
        {
            t = new T[n * n];
            for (int y = 0; y < n; y++) for (int x = 0; x < n; x++) t[y * n + x] = s[y * n + n - 1 - x];
        }
        for (int r = 0; r < (o & 3); r++)
        {
            var d = new T[n * n];
            for (int y = 0; y < n; y++) for (int x = 0; x < n; x++) d[y * n + x] = t[(n - 1 - x) * n + y];
            t = d;
        }
        return t;
    }

    /// <summary>Mean absolute difference between two colour signatures, with <paramref name="a"/> viewed in orientation o.</summary>
    public static double ColorDistance(byte[] a, byte[] b, int o)
    {
        double sum = 0;
        for (int c = 0; c < 3; c++)
        {
            var plane = Orient(a.AsSpan(c * 16, 16).ToArray(), 4, o);
            for (int i = 0; i < 16; i++) sum += Math.Abs(plane[i] - b[c * 16 + i]);
        }
        return sum / ImageFeatures.ColorBytes;
    }

    // ---- feature computation ----------------------------------------------------------------------------------------

    /// <summary>BGRA (straight alpha, composited on white) -> features. <paramref name="origW"/>/<paramref name="origH"/> are the source dimensions.</summary>
    public static ImageFeatures Compute(byte[] bgra, int w, int h, int origW, int origH)
    {
        int n = w * h;
        var gray = new float[n]; var rr = new float[n]; var gg = new float[n]; var bb = new float[n];
        for (int i = 0; i < n; i++)
        {
            int a = bgra[i * 4 + 3];
            float B = bgra[i * 4], G = bgra[i * 4 + 1], R = bgra[i * 4 + 2];
            if (a != 255) { float k = a / 255f, inv = 255f * (1 - k); B = B * k + inv; G = G * k + inv; R = R * k + inv; }
            rr[i] = R; gg[i] = G; bb[i] = B;
            gray[i] = 0.299f * R + 0.587f * G + 0.114f * B;
        }
        var f = new ImageFeatures { Width = origW, Height = origH };
        int ci = 0;
        foreach (var plane in new[] { rr, gg, bb })
            foreach (var v in Resample(plane, w, h, 0, 0, w, h, 4, 4)) f.Color[ci++] = (byte)Math.Clamp(v + 0.5f, 0, 255);

        var g32 = Resample(gray, w, h, 0, 0, w, h, N, N);
        if (StdDev(g32) < FlatStdDev) { f.Flat = true; return f; }

        f.AHash = AHash(g32); f.WHash = WaveletHash(g32);
        for (int o = 0; o < ImageFeatures.Orientations; o++)
        {
            var go = o == 0 ? g32 : Orient(g32, N, o);
            f.P[o] = PHash(go); f.D[o] = DHash(go);
        }
        int wi = 0;
        foreach (var (sc, na) in WindowGrid)
            for (int ay = 0; ay < na; ay++)
                for (int ax = 0; ax < na; ax++, wi++)
                {
                    double x0 = (double)ax / (na - 1) * (1 - sc) * w, y0 = (double)ay / (na - 1) * (1 - sc) * h;
                    var win = Resample(gray, w, h, x0, y0, x0 + sc * w, y0 + sc * h, N, N);
                    if (StdDev(win) < FlatWindowStdDev) continue;
                    f.WindowMask |= 1L << wi;
                    f.WinP[wi] = PHash(win); f.WinD[wi] = DHash(win);
                }
        return f;
    }

    /// <summary>Source rectangle (in pixels of a w x h image) of crop window <paramref name="slot"/> - the same geometry <see cref="Compute"/> hashes.</summary>
    public static (double X0, double Y0, double X1, double Y1) WindowRect(int slot, int w, int h)
    {
        int wi = 0;
        foreach (var (sc, na) in WindowGrid)
            for (int ay = 0; ay < na; ay++)
                for (int ax = 0; ax < na; ax++, wi++)
                    if (wi == slot)
                    {
                        double x0 = (double)ax / (na - 1) * (1 - sc) * w, y0 = (double)ay / (na - 1) * (1 - sc) * h;
                        return (x0, y0, x0 + sc * w, y0 + sc * h);
                    }
        throw new ArgumentOutOfRangeException(nameof(slot));
    }

    /// <summary>BGRA (composited on white) to luma, same formula as <see cref="Compute"/>.</summary>
    public static float[] Luma(byte[] bgra, int n)
    {
        var gray = new float[n];
        for (int i = 0; i < n; i++)
        {
            int a = bgra[i * 4 + 3];
            float B = bgra[i * 4], G = bgra[i * 4 + 1], R = bgra[i * 4 + 2];
            if (a != 255) { float k = a / 255f, inv = 255f * (1 - k); B = B * k + inv; G = G * k + inv; R = R * k + inv; }
            gray[i] = 0.299f * R + 0.587f * G + 0.114f * B;
        }
        return gray;
    }

    static double StdDev(float[] v)
    {
        double m = 0; foreach (var x in v) m += x; m /= v.Length;
        double s = 0; foreach (var x in v) s += (x - m) * (x - m);
        return Math.Sqrt(s / v.Length);
    }
}
