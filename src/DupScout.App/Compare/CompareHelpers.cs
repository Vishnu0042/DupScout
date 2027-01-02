using System.Windows.Media;
using System.Windows.Media.Imaging;
using DupScout.Core.Compare;

namespace DupScout.App.Compare;

/// <summary>Reads document text for the side-by-side diff.</summary>
public static class DocumentTextLoader
{
    public static string[]? Load(string path, out bool cut) => TextCompare.LoadLines(path, out cut);
}

/// <summary>Turns the BGRA byte arrays of an image comparison into frozen WPF bitmaps.</summary>
public static class FrameBitmaps
{
    public static BitmapSource Create(byte[] bgra, int width, int height)
    {
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Opaque BGRA frames (the reference picture) as Bgr32 so the alpha channel is never consulted.</summary>
    public static BitmapSource CreateOpaque(byte[] bgra, int width, int height)
    {
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bgra, width * 4);
        bmp.Freeze();
        return bmp;
    }
}
