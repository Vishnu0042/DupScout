using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DupScout.Core.Analysis.Embeddings;

/// <summary>WIC decode (scaled in the decoder where the codec supports it) and NCHW float preprocessing.</summary>
public static class EmbeddingImage
{
    /// <summary>Decodes the first frame stretched to w x h; returns interleaved RGB (transparency composited on white) or null.</summary>
    public static byte[]? DecodeRgb(string path, int w, int h, long maxPixels, out int srcW, out int srcH)
    {
        srcW = srcH = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            var frame = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            srcW = frame.PixelWidth; srcH = frame.PixelHeight;
            if (srcW <= 0 || srcH <= 0 || (long)srcW * srcH > maxPixels) return null;     // decompression-bomb guard

            fs.Position = 0;
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = fs;
            bi.DecodePixelWidth = w; bi.DecodePixelHeight = h;
            bi.EndInit();
            bi.Freeze();
            BitmapSource src = bi.Format == PixelFormats.Bgra32 ? bi : new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
            int sw = src.PixelWidth, sh = src.PixelHeight;
            var bgra = new byte[sw * sh * 4];
            src.CopyPixels(bgra, sw * 4, 0);
            if (sw != w || sh != h) bgra = Resample(bgra, sw, sh, w, h);
            var rgb = new byte[w * h * 3];
            for (int i = 0, o = 0; i < w * h; i++, o += 3)
            {
                int a = bgra[i * 4 + 3];
                if (a == 255) { rgb[o] = bgra[i * 4 + 2]; rgb[o + 1] = bgra[i * 4 + 1]; rgb[o + 2] = bgra[i * 4]; }
                else { rgb[o] = (byte)((bgra[i * 4 + 2] * a + 255 * (255 - a)) / 255); rgb[o + 1] = (byte)((bgra[i * 4 + 1] * a + 255 * (255 - a)) / 255); rgb[o + 2] = (byte)((bgra[i * 4] * a + 255 * (255 - a)) / 255); }
            }
            return rgb;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }                                                                // unreadable / unsupported / corrupt
    }

    // Only reached if a codec ignored the requested decode size; nearest-neighbour is plenty for an embedding.
    private static byte[] Resample(byte[] s, int sw, int sh, int w, int h)
    {
        var d = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                Buffer.BlockCopy(s, ((y * sh / h) * sw + x * sw / w) * 4, d, (y * w + x) * 4, 4);
        return d;
    }

    /// <summary>Interleaved RGB bytes -> planar CHW float, optionally (x/255 - mean)/std.</summary>
    public static float[] ToChw(byte[] rgb, int w, int h, bool normalize, float[] mean, float[] std)
    {
        int plane = w * h;
        var o = new float[3 * plane];
        for (int c = 0; c < 3; c++)
        {
            float m = normalize ? mean[c] : 0f, inv = normalize ? 1f / (255f * std[c]) : 1f / 255f, off = normalize ? m / std[c] : 0f;
            for (int i = 0; i < plane; i++) o[c * plane + i] = rgb[i * 3 + c] * inv - off;
        }
        return o;
    }
}
