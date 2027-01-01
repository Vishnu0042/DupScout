using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DupScout.Accuracy;

/// <summary>
/// Minimal deterministic pixel buffer (BGRA, opaque) with the geometric / photometric transforms the accuracy dataset needs.
/// WIC is used only to decode and encode; all transforms are plain C# so they are reproducible and unit-testable without a UI thread.
/// </summary>
public sealed class Raster
{
    public int W { get; }
    public int H { get; }
    public byte[] Px { get; }   // BGRA, row-major, A always 255

    public Raster(int w, int h) { W = w; H = h; Px = new byte[checked(w * h * 4)]; for (int i = 3; i < Px.Length; i += 4) Px[i] = 255; }
    public Raster(int w, int h, byte[] px) { W = w; H = h; Px = px; }
    public long Pixels => (long)W * H;

    // ---------- WIC I/O ----------
    public static Raster Load(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        return FromSource(dec.Frames[0]);
    }

    public static Raster FromSource(BitmapSource src)
    {
        var conv = new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight, stride = w * 4;
        var buf = new byte[stride * h];
        conv.CopyPixels(buf, stride, 0);
        // composite premultiplied pixels onto white
        for (int i = 0; i < buf.Length; i += 4)
        {
            int a = buf[i + 3];
            if (a == 255) continue;
            for (int c = 0; c < 3; c++) buf[i + c] = (byte)Math.Min(255, buf[i + c] + (255 - a));
            buf[i + 3] = 255;
        }
        return new Raster(w, h, buf);
    }

    public BitmapSource ToSource()
    {
        var b = BitmapSource.Create(W, H, 96, 96, PixelFormats.Bgr32, null, Px, W * 4);
        b.Freeze();
        return b;
    }

    public enum Format { Jpeg, Png, Tiff, Bmp, Gif }

    public void Save(string path, Format fmt, int jpegQuality = 90)
    {
        BitmapEncoder enc = fmt switch
        {
            Format.Jpeg => new JpegBitmapEncoder { QualityLevel = jpegQuality },
            Format.Png => new PngBitmapEncoder(),
            Format.Tiff => new TiffBitmapEncoder { Compression = TiffCompressOption.Lzw },
            Format.Bmp => new BmpBitmapEncoder(),
            Format.Gif => new GifBitmapEncoder(),
            _ => throw new ArgumentOutOfRangeException(nameof(fmt)),
        };
        BitmapSource s = ToSource();
        if (fmt == Format.Gif) s = new FormatConvertedBitmap(s, PixelFormats.Indexed8, BitmapPalettes.Halftone256, 0);
        enc.Frames.Add(BitmapFrame.Create(s));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        enc.Save(fs);
    }

    // ---------- geometry ----------
    public Raster Crop(int x, int y, int w, int h)
    {
        x = Math.Clamp(x, 0, W - 1); y = Math.Clamp(y, 0, H - 1); w = Math.Clamp(w, 1, W - x); h = Math.Clamp(h, 1, H - y);
        var r = new Raster(w, h);
        for (int j = 0; j < h; j++) Buffer.BlockCopy(Px, ((y + j) * W + x) * 4, r.Px, j * w * 4, w * 4);
        return r;
    }

    /// <summary>Crop to a fraction of each axis (same aspect ratio) anchored at the centre (ax=ay=0.5) or a corner (0/1).</summary>
    public Raster CropFraction(double fx, double fy, double ax, double ay)
    {
        int w = Math.Max(1, (int)Math.Round(W * fx)), h = Math.Max(1, (int)Math.Round(H * fy));
        return Crop((int)Math.Round((W - w) * ax), (int)Math.Round((H - h) * ay), w, h);
    }

    public Raster Rotate(int quarterTurnsClockwise)
    {
        int k = ((quarterTurnsClockwise % 4) + 4) % 4;
        if (k == 0) return new Raster(W, H, (byte[])Px.Clone());
        int nw = k == 2 ? W : H, nh = k == 2 ? H : W;
        var r = new Raster(nw, nh);
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int nx, ny;
                if (k == 1) { nx = H - 1 - y; ny = x; }
                else if (k == 2) { nx = W - 1 - x; ny = H - 1 - y; }
                else { nx = y; ny = W - 1 - x; }
                Buffer.BlockCopy(Px, (y * W + x) * 4, r.Px, (ny * nw + nx) * 4, 4);
            }
        return r;
    }

    public Raster MirrorH()
    {
        var r = new Raster(W, H);
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) Buffer.BlockCopy(Px, (y * W + x) * 4, r.Px, (y * W + (W - 1 - x)) * 4, 4);
        return r;
    }

    public Raster MirrorV()
    {
        var r = new Raster(W, H);
        for (int y = 0; y < H; y++) Buffer.BlockCopy(Px, y * W * 4, r.Px, (H - 1 - y) * W * 4, W * 4);
        return r;
    }

    /// <summary>Rotate by an arbitrary angle about the centre on the same canvas (bilinear), uncovered corners black.</summary>
    public Raster RotateAngle(double degrees)
    {
        double a = degrees * Math.PI / 180, ca = Math.Cos(a), sa = Math.Sin(a), cx = (W - 1) / 2.0, cy = (H - 1) / 2.0;
        var r = new Raster(W, H);
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                double dx = x - cx, dy = y - cy;
                double sx = ca * dx + sa * dy + cx, sy = -sa * dx + ca * dy + cy;
                if (sx < 0 || sy < 0 || sx > W - 1 || sy > H - 1) { int o = (y * W + x) * 4; r.Px[o] = r.Px[o + 1] = r.Px[o + 2] = 0; continue; }
                int x0 = (int)sx, y0 = (int)sy, x1 = Math.Min(W - 1, x0 + 1), y1 = Math.Min(H - 1, y0 + 1);
                double fx = sx - x0, fy = sy - y0;
                for (int c = 0; c < 3; c++)
                {
                    double v = Px[(y0 * W + x0) * 4 + c] * (1 - fx) * (1 - fy) + Px[(y0 * W + x1) * 4 + c] * fx * (1 - fy)
                             + Px[(y1 * W + x0) * 4 + c] * (1 - fx) * fy + Px[(y1 * W + x1) * 4 + c] * fx * fy;
                    r.Px[(y * W + x) * 4 + c] = (byte)Math.Round(v);
                }
            }
        return r;
    }

    // ---------- resampling (separable triangle filter, antialiased when shrinking) ----------
    public Raster Resize(int nw, int nh)
    {
        nw = Math.Max(1, nw); nh = Math.Max(1, nh);
        if (nw == W && nh == H) return new Raster(W, H, (byte[])Px.Clone());
        var tmp = ResizeAxis(Px, W, H, nw, true);
        var res = ResizeAxis(tmp, nw, H, nh, false);
        return new Raster(nw, nh, res);
    }

    public Raster Scale(double factor) => Resize((int)Math.Round(W * factor), (int)Math.Round(H * factor));

    private static byte[] ResizeAxis(byte[] src, int sw, int sh, int target, bool horizontal)
    {
        int srcLen = horizontal ? sw : sh;
        double scale = (double)target / srcLen, support = scale < 1 ? 1 / scale : 1;
        int ow = horizontal ? target : sw, oh = horizontal ? sh : target;
        var dst = new byte[ow * oh * 4];
        // precompute weights per output index
        var starts = new int[target]; var weights = new float[target][];
        for (int i = 0; i < target; i++)
        {
            double center = (i + 0.5) / scale - 0.5;
            int lo = (int)Math.Floor(center - support), hi = (int)Math.Ceiling(center + support);
            var w = new List<float>(); double sum = 0; int first = Math.Max(0, lo);
            for (int s = first; s <= Math.Min(srcLen - 1, hi); s++)
            {
                double d = Math.Abs(s - center) / support, wt = Math.Max(0, 1 - d);
                w.Add((float)wt); sum += wt;
            }
            if (w.Count == 0 || sum <= 0) { first = Math.Clamp((int)Math.Round(center), 0, srcLen - 1); w = new List<float> { 1 }; sum = 1; }
            starts[i] = first; weights[i] = w.Select(v => (float)(v / sum)).ToArray();
        }
        if (horizontal)
            for (int y = 0; y < sh; y++)
                for (int i = 0; i < target; i++)
                {
                    float b = 0, g = 0, r = 0; var wt = weights[i]; int s0 = starts[i];
                    for (int k = 0; k < wt.Length; k++) { int o = (y * sw + s0 + k) * 4; b += src[o] * wt[k]; g += src[o + 1] * wt[k]; r += src[o + 2] * wt[k]; }
                    int d = (y * ow + i) * 4; dst[d] = Clamp(b); dst[d + 1] = Clamp(g); dst[d + 2] = Clamp(r); dst[d + 3] = 255;
                }
        else
            for (int i = 0; i < target; i++)
            {
                var wt = weights[i]; int s0 = starts[i];
                for (int x = 0; x < sw; x++)
                {
                    float b = 0, g = 0, r = 0;
                    for (int k = 0; k < wt.Length; k++) { int o = ((s0 + k) * sw + x) * 4; b += src[o] * wt[k]; g += src[o + 1] * wt[k]; r += src[o + 2] * wt[k]; }
                    int d = (i * ow + x) * 4; dst[d] = Clamp(b); dst[d + 1] = Clamp(g); dst[d + 2] = Clamp(r); dst[d + 3] = 255;
                }
            }
        return dst;
    }

    private static byte Clamp(float v) => v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)(v + 0.5f);

    // ---------- photometric ----------
    /// <summary>Multiplies RGB by (1 + delta), delta e.g. +0.2.</summary>
    public Raster Brightness(double delta)
    {
        var r = new Raster(W, H); double m = 1 + delta;
        for (int i = 0; i < Px.Length; i += 4) { r.Px[i] = Clamp((float)(Px[i] * m)); r.Px[i + 1] = Clamp((float)(Px[i + 1] * m)); r.Px[i + 2] = Clamp((float)(Px[i + 2] * m)); }
        return r;
    }

    /// <summary>(v - 128) * (1 + delta) + 128.</summary>
    public Raster Contrast(double delta)
    {
        var r = new Raster(W, H); double m = 1 + delta;
        for (int i = 0; i < Px.Length; i += 4) for (int c = 0; c < 3; c++) r.Px[i + c] = Clamp((float)((Px[i + c] - 128) * m + 128));
        return r;
    }

    public Raster HueShift(double degrees)
    {
        var r = new Raster(W, H);
        for (int i = 0; i < Px.Length; i += 4)
        {
            RgbToHsv(Px[i + 2], Px[i + 1], Px[i], out double h, out double s, out double v);
            HsvToRgb((h + degrees + 360) % 360, s, v, out byte rr, out byte gg, out byte bb);
            r.Px[i] = bb; r.Px[i + 1] = gg; r.Px[i + 2] = rr;
        }
        return r;
    }

    public static void RgbToHsv(byte r8, byte g8, byte b8, out double h, out double s, out double v)
    {
        double r = r8 / 255.0, g = g8 / 255.0, b = b8 / 255.0, max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        v = max; s = max <= 0 ? 0 : d / max;
        if (d <= 0) h = 0;
        else if (max == r) h = 60 * (((g - b) / d) % 6);
        else if (max == g) h = 60 * ((b - r) / d + 2);
        else h = 60 * ((r - g) / d + 4);
        if (h < 0) h += 360;
    }

    public static void HsvToRgb(double h, double s, double v, out byte r, out byte g, out byte b)
    {
        double c = v * s, x = c * (1 - Math.Abs((h / 60) % 2 - 1)), m = v - c, rr, gg, bb;
        if (h < 60) (rr, gg, bb) = (c, x, 0); else if (h < 120) (rr, gg, bb) = (x, c, 0); else if (h < 180) (rr, gg, bb) = (0, c, x);
        else if (h < 240) (rr, gg, bb) = (0, x, c); else if (h < 300) (rr, gg, bb) = (x, 0, c); else (rr, gg, bb) = (c, 0, x);
        r = (byte)Math.Round((rr + m) * 255); g = (byte)Math.Round((gg + m) * 255); b = (byte)Math.Round((bb + m) * 255);
    }

    /// <summary>3x3 box blur (light blur).</summary>
    public Raster Blur()
    {
        var r = new Raster(W, H);
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int b = 0, g = 0, rr = 0, n = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = x + dx, yy = y + dy; if (xx < 0 || yy < 0 || xx >= W || yy >= H) continue;
                        int o = (yy * W + xx) * 4; b += Px[o]; g += Px[o + 1]; rr += Px[o + 2]; n++;
                    }
                int d = (y * W + x) * 4; r.Px[d] = (byte)(b / n); r.Px[d + 1] = (byte)(g / n); r.Px[d + 2] = (byte)(rr / n);
            }
        return r;
    }

    /// <summary>
    /// Minor edit: a solid box covering about <paramref name="areaFraction"/> of the image with a stripe pattern standing in for a caption,
    /// then a light blur over the whole picture. Position derives from the seed.
    /// </summary>
    public Raster MinorEdit(int seed, double areaFraction = 0.03)
    {
        var rnd = new Random(seed);
        var r = Blur();
        double aspect = 4.0; // wide caption-like box
        int bh = Math.Max(2, (int)Math.Sqrt(areaFraction * W * H / aspect)), bw = Math.Max(4, (int)(bh * aspect));
        bw = Math.Min(bw, W); bh = Math.Min(bh, H);
        int x0 = rnd.Next(0, Math.Max(1, W - bw)), y0 = rnd.Next(0, Math.Max(1, H - bh));
        for (int y = y0; y < y0 + bh; y++)
            for (int x = x0; x < x0 + bw; x++)
            {
                int o = (y * W + x) * 4; bool stripe = ((y - y0) / Math.Max(1, bh / 5)) % 2 == 1 && ((x - x0) / 3) % 4 != 3;
                byte v = (byte)(stripe ? 20 : 235);
                r.Px[o] = r.Px[o + 1] = r.Px[o + 2] = v;
            }
        return r;
    }
}
