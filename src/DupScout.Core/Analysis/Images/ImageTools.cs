using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DupScout.Core.Analysis.Images;

/// <summary>UI helpers: thumbnails and a visual difference map. Safe on any thread; results are frozen.</summary>
public static class ImageTools
{
    /// <summary>Decode at most <paramref name="maxPixelWidth"/> wide (aspect kept, never upscaled); null if undecodable.</summary>
    public static BitmapSource? LoadScaled(string path, int maxPixelWidth) =>
        WicDecoder.Load(path, h => h.Width > maxPixelWidth && maxPixelWidth > 0 ? (maxPixelWidth, 0) : (0, 0), out _);

    /// <summary>
    /// Both images are resized to the same size (longest side <paramref name="size"/>, aspect of the first image) and
    /// compared per pixel. Result: dimmed first image with differences overlaid from red (small) to yellow (large).
    /// </summary>
    public static BitmapSource? DifferenceMap(string a, string b, int size)
    {
        var ha = WicDecoder.ReadHeader(a);
        if (ha is not { } h || size < 1) return null;
        double k = (double)size / Math.Max(h.Width, h.Height);
        int w = Math.Max(1, (int)Math.Round(h.Width * k)), ht = Math.Max(1, (int)Math.Round(h.Height * k));
        var sa = WicDecoder.Load(a, _ => (w, ht), out _);
        var sb = WicDecoder.Load(b, _ => (w, ht), out _);
        if (sa == null || sb == null) return null;
        var pa = WicDecoder.ToBgra(sa, out int wa, out int ha2);
        var pb = WicDecoder.ToBgra(sb, out int wb, out int hb2);
        if (wa != wb || ha2 != hb2) return null;
        var o = new byte[pa.Length];
        for (int i = 0; i < pa.Length; i += 4)
        {
            int d = Math.Max(Math.Abs(pa[i] - pb[i]), Math.Max(Math.Abs(pa[i + 1] - pb[i + 1]), Math.Abs(pa[i + 2] - pb[i + 2])));
            float t = Math.Clamp(d / 96f, 0f, 1f);                       // 0 = identical
            byte gray = (byte)((pa[i] + pa[i + 1] + pa[i + 2]) / 3 / 3); // dimmed backdrop
            o[i] = gray; o[i + 3] = 255;
            o[i + 2] = (byte)(gray + (255 - gray) * Math.Min(1f, t * 2f));        // R
            o[i + 1] = (byte)(gray + (255 - gray) * Math.Max(0f, t * 2f - 1f));   // G -> yellow
        }
        var bmp = BitmapSource.Create(wa, ha2, 96, 96, PixelFormats.Bgra32, null, o, wa * 4);
        bmp.Freeze();
        return bmp;
    }
}
