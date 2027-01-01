using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DupScout.Core.Analysis.Documents;

namespace DupScout.App.Compare;

/// <summary>Reads document text for the side-by-side diff. Plain text formats are read directly; others go through the shared extractor.</summary>
public static class DocumentTextLoader
{
    private const int MaxChars = 4_000_000;
    private static readonly HashSet<string> Plain = new(StringComparer.OrdinalIgnoreCase) { ".txt", ".csv", ".md", ".log", ".json", ".xml", ".ini", ".tsv" };

    public static string[]? Load(string path)
    {
        string? text = null;
        try
        {
            if (Plain.Contains(Path.GetExtension(path))) text = ReadPlain(path);
            else text = DocumentText.TryExtract(path, MaxChars);
        }
        catch { text = null; }
        if (text == null) return null;
        return text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    }

    private static string ReadPlain(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs, Encoding.UTF8, true);
        var buf = new char[MaxChars];
        int n = r.ReadBlock(buf, 0, buf.Length);
        return new string(buf, 0, n);
    }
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
