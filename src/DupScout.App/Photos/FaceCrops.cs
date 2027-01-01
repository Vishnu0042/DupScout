using System.Collections.Concurrent;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;

namespace DupScout.App.Photos;

/// <summary>
/// Small pictures of faces for the People page. Cut from the upright photo around the stored face box (in memory only: nothing is written to disk),
/// cached for the session, loaded three at a time.
/// </summary>
public static class FaceCrops
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new();
    private static readonly SemaphoreSlim Gate = new(3);
    private const int Edge = 192, MaxCached = 700;

    public static bool TryGet(FaceItem f, out ImageSource? img) => Cache.TryGetValue(Key(f), out img);
    private static string Key(FaceItem f) => $"{f.Path}|{f.Index}|{f.Box.X:0.000}|{f.Box.Y:0.000}";
    public static void Clear() => Cache.Clear();

    public static async Task<ImageSource?> LoadAsync(FaceItem f, CancellationToken ct = default)
    {
        var key = Key(f); if (Cache.TryGetValue(key, out var hit)) return hit;
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var img = await Task.Run(() => Make(f), ct).ConfigureAwait(false);
            if (Cache.Count > MaxCached) Cache.Clear();
            Cache[key] = img; return img;
        }
        finally { Gate.Release(); }
    }

    private static ImageSource? Make(FaceItem f)
    {
        try
        {
            var l = Preprocess.LoadUpright(f.Path, 1200); if (l == null) return null;
            var (bgra, w, h) = l.Value;
            // a square window around the face; near a photo edge it slides inside the photo instead of being cut short (a cut-short crop is not square and the face sits off centre)
            double cx = (f.Box.X + f.Box.W / 2) * w, cy = (f.Box.Y + f.Box.H / 2) * h, side = Math.Min(Math.Max(f.Box.W * w, f.Box.H * h) * 1.55, Math.Min(w, h));
            int x0 = (int)Math.Clamp(cx - side / 2, 0, w - side), y0 = (int)Math.Clamp(cy - side / 2, 0, h - side);
            int x1 = (int)Math.Min(w, x0 + side), y1 = (int)Math.Min(h, y0 + side);
            int cw = x1 - x0, ch = y1 - y0; if (cw < 4 || ch < 4) return null;
            var px = new byte[cw * ch * 4];
            for (int y = 0; y < ch; y++) Buffer.BlockCopy(bgra, ((y0 + y) * w + x0) * 4, px, y * cw * 4, cw * 4);
            var src = BitmapSource.Create(cw, ch, 96, 96, PixelFormats.Bgra32, null, px, cw * 4);
            double k = Math.Min(1.0, (double)Edge / Math.Max(cw, ch));
            BitmapSource result = k < 1 ? new TransformedBitmap(src, new ScaleTransform(k, k)) : src;
            var wb = new WriteableBitmap(result); wb.Freeze(); return wb;
        }
        catch { return null; }
    }
}
