using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DupScout.Core.Analysis.Images;

/// <summary>Pixel size and codec name read from the image header (no pixel decode).</summary>
public readonly record struct ImageHeader(int Width, int Height, string Format);

/// <summary>
/// Thin WIC (via WPF) loader. Works on any thread (results are frozen), reads with FileShare.ReadWrite|Delete, never throws
/// (returns null), and refuses images above <see cref="MaxPixels"/> based on the header alone (decompression-bomb guard).
/// Only codecs installed in Windows are available; animated GIFs yield their first frame.
/// </summary>
public static class WicDecoder
{
    public const long MaxPixels = 300_000_000;

    public static ImageHeader? ReadHeader(string path)
    {
        try { using var fs = OpenRead(path); return ReadHeader(fs); }
        catch { return null; }
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.None);

    private static ImageHeader ReadHeader(Stream s)
    {
        var dec = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
        var f = dec.Frames[0];
        string name;
        try { name = dec.CodecInfo.FriendlyName.Replace(" Decoder", "", StringComparison.OrdinalIgnoreCase).Trim(); }
        catch { name = "Image"; }
        return new ImageHeader(f.PixelWidth, f.PixelHeight, name);
    }

    /// <summary>
    /// Decodes to a frozen BitmapSource. <paramref name="size"/> maps the header to the wanted decode size (0,0 = native);
    /// when both are given the image is stretched to exactly that size (JPEG uses DCT-domain scaling, so this is fast).
    /// </summary>
    public static BitmapSource? Load(string path, Func<ImageHeader, (int W, int H)> size, out ImageHeader header)
    {
        header = default;
        try { using var fs = OpenRead(path); return Load(fs, size, out header); }
        catch { return null; }
    }

    /// <summary>5.2: the same decode from a seekable stream the caller owns (for example the file's bytes read once into memory, so one disk read serves several decode sizes).</summary>
    public static BitmapSource? Load(Stream fs, Func<ImageHeader, (int W, int H)> size, out ImageHeader header)
    {
        header = default;
        try
        {
            fs.Position = 0;
            header = ReadHeader(fs);
            if (header.Width <= 0 || header.Height <= 0 || (long)header.Width * header.Height > MaxPixels) return null;
            fs.Position = 0;
            var (tw, th) = size(header);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile; // (IgnoreImageCache throws with StreamSource)
            bi.CacheOption = BitmapCacheOption.OnLoad; // decode now so the stream can be closed
            bi.StreamSource = fs;
            if (tw > 0) bi.DecodePixelWidth = tw;
            if (th > 0) bi.DecodePixelHeight = th;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    /// <summary>
    /// 5.2: the whole file in memory (read-only, shared, one sequential read) when it is at most <paramref name="maxBytes"/>; null when it is larger or cannot be read
    /// (callers then decode from the file as before). The returned stream must be disposed.
    /// </summary>
    public static MemoryStream? ReadAll(string path, long maxBytes)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            long len = fs.Length; if (len <= 0 || len > maxBytes) return null;
            var buf = new byte[len]; int got = 0, n;
            while (got < buf.Length && (n = fs.Read(buf, got, buf.Length - got)) > 0) got += n;
            return new MemoryStream(buf, 0, got, writable: false, publiclyVisible: true);
        }
        catch { return null; }
    }

    /// <summary>Straight-alpha BGRA bytes of a decoded source.</summary>
    public static byte[] ToBgra(BitmapSource src, out int width, out int height)
    {
        BitmapSource b = src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        width = b.PixelWidth; height = b.PixelHeight;
        var px = new byte[width * height * 4];
        b.CopyPixels(px, width * 4, 0);
        return px;
    }
}
