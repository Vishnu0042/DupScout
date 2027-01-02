using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DupScout.Core.Models;

namespace DupScout.App.Controls;

/// <summary>Read-only image decoding helpers. All files are opened with sharing so we never block the user from moving them.</summary>
public static class ImageLoader
{
    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);

    /// <summary>Decodes a downscaled bitmap (cache-on-load, frozen, file handle released immediately).</summary>
    public static BitmapSource Decode(string path, int decodePixelWidth)
    {
        using var fs = OpenShared(path);
        int tallLimit = 0;
        if (decodePixelWidth > 0)
        {
            // setting only the width enlarges a thin, tall picture without limit (1 x 16000 at 240 wide is 240 x 3,840,000): such a picture is sized by its height
            var header = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
            double w = header.PixelWidth, h = header.PixelHeight, outHeight = h * decodePixelWidth / w;
            // however small the output is, the codec may have to hold the whole source: refused above 500 megapixels, the limit the review preview already has
            if (w * h > 500_000_000) throw new NotSupportedException("This picture is too large to display.");
            // enlarging a thin picture: 4 times as tall as the asked width is enough. Only when enlarging, so a long screenshot that is being reduced keeps that width
            if (decodePixelWidth > w && h > 4 * w) tallLimit = (int)Math.Min(h, decodePixelWidth * 4.0);
            // and however it is reduced, what is kept stays bounded (a 1101 x 400000 picture reduced to 1100 wide is still 1.7 GB)
            else
            {
                double budget = Math.Clamp(16.0 * decodePixelWidth * decodePixelWidth, 16e6, 70e6);
                if (decodePixelWidth * outHeight > budget) tallLimit = Math.Max(1, (int)Math.Sqrt(budget * h / w));
            }
            fs.Position = 0;
        }
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        if (tallLimit > 0) bi.DecodePixelHeight = tallLimit;
        else if (decodePixelWidth > 0) bi.DecodePixelWidth = decodePixelWidth;
        bi.StreamSource = fs;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }

    /// <summary>Like <see cref="Decode"/> but turned the way the photo's EXIF orientation says (what every photo viewer shows). Used by the Photos section, whose face boxes are stored for the upright picture.</summary>
    public static BitmapSource DecodeUpright(string path, int decodePixelWidth)
    {
        int o = DupScout.Core.Ai.Faces.ExifOrient.Read(path);
        // the decode width applies to the stored width; for sideways pictures that is the upright height, so decode a little larger and let the caller scale
        var bi = Decode(path, o >= 5 && decodePixelWidth > 0 ? (int)(decodePixelWidth * 1.0) : decodePixelWidth);
        if (o == 1) return bi;
        var px = DupScout.Core.Analysis.Images.WicDecoder.ToBgra(bi, out int w, out int h);
        var (t, tw, th) = DupScout.Core.Ai.Faces.ExifOrient.Apply(px, w, h, o);
        var r = BitmapSource.Create(tw, th, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, t, tw * 4); r.Freeze(); return r;
    }

    public static BitmapSource DecodeBytes(byte[] data, int decodePixelWidth)
    {
        using var ms = new MemoryStream(data);
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        if (decodePixelWidth > 0) bi.DecodePixelWidth = decodePixelWidth;
        bi.StreamSource = ms;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }

    /// <summary>Reads the pixel size without decoding the whole image.</summary>
    public static (int W, int H)? PixelSize(string path)
    {
        try
        {
            using var fs = OpenShared(path);
            var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var f = dec.Frames[0];
            return (f.PixelWidth, f.PixelHeight);
        }
        catch { return null; }
    }

    /// <summary>
    /// The real picture for inspection at 100% and beyond: decoded at native size unless that needs more than <paramref name="maxPixels"/> pixels
    /// (then DCT/WIC-scaled down to fit that budget). Returns the true pixel size too.
    /// </summary>
    public static (BitmapSource Image, int OrigW, int OrigH)? LoadFull(string path, long maxPixels = 40_000_000)
    {
        var size = PixelSize(path);
        int ow = size?.W ?? 0, oh = size?.H ?? 0;
        int decodeW = 0;
        if (ow > 0 && oh > 0 && (long)ow * oh > maxPixels)
            decodeW = (int)Math.Max(1, Math.Floor(ow * Math.Sqrt((double)maxPixels / ((double)ow * oh))));
        var img = Decode(path, decodeW);
        if (ow == 0) { ow = img.PixelWidth; oh = img.PixelHeight; }
        return (img, ow, oh);
    }

    /// <summary>Full-resolution view image, capped at <paramref name="maxEdge"/> pixels on the long edge. Returns the true pixel size too.</summary>
    public static (BitmapSource Image, int OrigW, int OrigH)? LoadForView(string path, int maxEdge = 8192)
    {
        var size = PixelSize(path);
        int ow = size?.W ?? 0, oh = size?.H ?? 0;
        int decodeW = 0;
        if (ow > 0 && oh > 0 && Math.Max(ow, oh) > maxEdge) decodeW = ow >= oh ? maxEdge : Math.Max(1, (int)((long)maxEdge * ow / oh));
        var img = Decode(path, decodeW);
        if (ow == 0) { ow = img.PixelWidth; oh = img.PixelHeight; }
        return (img, ow, oh);
    }
}

/// <summary>One-frame extraction through ffmpeg (optional tool, offline). Fails silently when ffmpeg is missing.</summary>
public static class FfmpegFrames
{
    private static readonly SemaphoreSlim Gate = new(2);

    public static async Task<byte[]?> GrabAsync(string path, double seconds, int width, CancellationToken ct, int timeoutMs = 15000)
    {
        var ffmpeg = AppState.Services?.Tools?.Ffmpeg;
        if (ffmpeg == null || !File.Exists(path)) return null;
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var data = await RunAsync(ffmpeg, path, seconds, width, ct, timeoutMs).ConfigureAwait(false);
            if ((data == null || data.Length == 0) && seconds > 0)
                data = await RunAsync(ffmpeg, path, 0, width, ct, timeoutMs).ConfigureAwait(false);
            return data is { Length: > 0 } ? data : null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
        finally { Gate.Release(); }
    }

    private static async Task<byte[]?> RunAsync(string ffmpeg, string path, double seconds, int width, CancellationToken ct, int timeoutMs)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (var a in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-ss", seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                     "-i", path, "-frames:v", "1", "-vf", $"scale=w={width}:h={width * 4}:force_original_aspect_ratio=decrease", "-f", "image2pipe", "-vcodec", "png", "pipe:1" })
            psi.ArgumentList.Add(a);

        using var p = Process.Start(psi);
        if (p == null) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        try
        {
            p.StandardInput.Close();
            var err = p.StandardError.ReadToEndAsync();      // drain so ffmpeg never blocks
            using var ms = new MemoryStream();
            await p.StandardOutput.BaseStream.CopyToAsync(ms, 81920, timeout.Token).ConfigureAwait(false);
            await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            _ = err;
            return p.ExitCode == 0 ? ms.ToArray() : null;
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            if (ct.IsCancellationRequested) throw;
            return null;                                      // timeout: skip silently
        }
    }

    /// <summary>Decodes a PNG frame to a frozen bitmap.</summary>
    public static async Task<BitmapSource?> GrabBitmapAsync(string path, double seconds, int width, CancellationToken ct)
    {
        var bytes = await GrabAsync(path, seconds, width, ct).ConfigureAwait(false);
        if (bytes == null) return null;
        try { return ImageLoader.DecodeBytes(bytes, 0); } catch { return null; }
    }
}

/// <summary>Small LRU thumbnail cache with async loading off the UI thread and cooperative cancellation.</summary>
public static class ThumbnailService
{
    private const int Capacity = 800;
    /// <summary>Upper bound for decoded pixels kept in the cache (BGRA, 4 bytes per pixel). Large previews no longer pile up beyond this.</summary>
    private const long ByteBudget = 192L << 20;
    private static long _bytes;
    private static readonly object Lock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, ImageSource? Value)>> Map = new();
    private static readonly LinkedList<(string Key, ImageSource? Value)> Order = new();
    private static readonly SemaphoreSlim ImageGate = new(3);

    private static string Key(string path, int width, bool upright = false) => (upright ? "u" : "") + width + "|" + path;
    private static long Cost(ImageSource? s) => s is System.Windows.Media.Imaging.BitmapSource b ? (long)b.PixelWidth * b.PixelHeight * 4 : 0;
    /// <summary>Approximate bytes currently held (for diagnostics and tests).</summary>
    public static long CachedBytes { get { lock (Lock) return _bytes; } }
    private static void Trim()
    {
        while ((Map.Count > Capacity || _bytes > ByteBudget) && Order.Count > 1)
        {
            var last = Order.Last!; Order.RemoveLast(); Map.Remove(last.Value.Key); _bytes -= Cost(last.Value.Value);
        }
    }

    /// <summary>Returns true when a result (possibly "failed" = null image) is already cached.</summary>
    public static bool TryGet(string path, int width, out ImageSource? image, bool upright = false)
    {
        lock (Lock)
        {
            if (Map.TryGetValue(Key(path, width, upright), out var node))
            {
                Order.Remove(node); Order.AddFirst(node); image = node.Value.Value; return true;
            }
        }
        image = null; return false;
    }

    private static void Put(string path, int width, ImageSource? img, bool upright = false)
    {
        var key = Key(path, width, upright);
        lock (Lock)
        {
            if (Map.TryGetValue(key, out var old)) { Order.Remove(old); Map.Remove(key); _bytes -= Cost(old.Value.Value); }
            Map[key] = Order.AddFirst((key, img));
            _bytes += Cost(img);
            Trim();
        }
    }

    public static void Clear() { lock (Lock) { Map.Clear(); Order.Clear(); _bytes = 0; } }

    public static async Task<ImageSource?> LoadAsync(string path, int width, FileCategory category, long? durationMs, CancellationToken ct, bool upright = false)
    {
        if (TryGet(path, width, out var cached, upright)) return cached;
        ImageSource? result = null;
        try
        {
            if (category == FileCategory.Image)
            {
                await ImageGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    result = await Task.Run(() => { try { return (ImageSource)(upright ? ImageLoader.DecodeUpright(path, width) : ImageLoader.Decode(path, width)); } catch { return null; } }, ct).ConfigureAwait(false);
                }
                finally { ImageGate.Release(); }
            }
            else if (category == FileCategory.Video)
            {
                double at = durationMs is > 0 ? durationMs.Value / 1000.0 * 0.10 : 1.0;
                result = await FfmpegFrames.GrabBitmapAsync(path, at, width, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { result = null; }
        Put(path, width, result, upright);
        return result;
    }
}
