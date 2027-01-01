using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Tests.Images;

/// <summary>Generates synthetic photo-like test images (gradient + random shapes + noise) and variants. Runs WPF on a dedicated STA thread.</summary>
public static class ImageFactory
{
    public static T Sta<T>(Func<T> f)
    {
        T result = default!; Exception? err = null;
        var t = new Thread(() => { try { result = f(); } catch (Exception e) { err = e; } });
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
        if (err != null) throw new InvalidOperationException("STA work failed", err);
        return result;
    }

    static BitmapSource Freeze(BitmapSource b) { b.Freeze(); return b; }

    public static BitmapSource Render(int seed, int w, int h) => Sta(() =>
    {
        var r = new Random(seed);
        Color C(int alpha = 255) => Color.FromArgb((byte)alpha, (byte)r.Next(256), (byte)r.Next(256), (byte)r.Next(256));
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(C(), C(), r.NextDouble() * 360), null, new Rect(0, 0, w, h));
            int shapes = 8 + r.Next(6);
            for (int i = 0; i < shapes; i++)
            {
                var brush = new SolidColorBrush(C(150 + r.Next(106)));
                double cx = r.NextDouble() * w, cy = r.NextDouble() * h, sx = (0.08 + r.NextDouble() * 0.3) * w, sy = (0.08 + r.NextDouble() * 0.3) * h;
                switch (r.Next(3))
                {
                    case 0: dc.DrawEllipse(brush, null, new Point(cx, cy), sx, sy); break;
                    case 1: dc.DrawRectangle(brush, null, new Rect(cx - sx, cy - sy, 2 * sx, 2 * sy)); break;
                    default:
                        var g = new StreamGeometry();
                        using (var gc = g.Open())
                        {
                            gc.BeginFigure(new Point(cx, cy - sy), true, true);
                            gc.LineTo(new Point(cx + sx, cy + sy), true, false); gc.LineTo(new Point(cx - sx * (r.NextDouble() + .2), cy + sy), true, false);
                        }
                        dc.DrawGeometry(brush, null, g); break;
                }
            }
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var px = new byte[w * h * 4]; rtb.CopyPixels(px, w * 4, 0);
        var nr = new Random(seed * 7919 + 1);
        for (int i = 0; i < px.Length; i += 4)
            for (int c = 0; c < 3; c++) px[i + c] = (byte)Math.Clamp(px[i + c] + nr.Next(-5, 6), 0, 255);
        return Freeze(BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, px, w * 4));
    });

    public static BitmapSource Flat(int w, int h, Color c) => Sta(() =>
    {
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R; px[i + 3] = 255; }
        return Freeze(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4));
    });

    public static BitmapSource Resize(BitmapSource src, int w, int h) => Sta(() =>
    {
        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        using (var dc = dv.RenderOpen()) dc.DrawImage(src, new Rect(0, 0, w, h));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32); rtb.Render(dv); return Freeze(rtb);
    });

    public static BitmapSource Transform(BitmapSource src, Func<Transform> t) => Sta(() => Freeze(new TransformedBitmap(src, t())));
    public static BitmapSource Rotate(BitmapSource s, int deg) => Transform(s, () => new RotateTransform(deg));
    public static BitmapSource MirrorH(BitmapSource s) => Transform(s, () => new ScaleTransform(-1, 1));
    public static BitmapSource MirrorV(BitmapSource s) => Transform(s, () => new ScaleTransform(1, -1));

    /// <summary>Crop to the given fractional rectangle of the source.</summary>
    public static BitmapSource Crop(BitmapSource s, double fx, double fy, double fw, double fh) => Sta(() =>
        Freeze(new CroppedBitmap(s, new Int32Rect((int)(fx * s.PixelWidth), (int)(fy * s.PixelHeight), (int)(fw * s.PixelWidth), (int)(fh * s.PixelHeight)))));

    /// <summary>out = (in-128)*contrast + 128 + brightness</summary>
    public static BitmapSource Tweak(BitmapSource s, double contrast, int brightness) => Sta(() =>
    {
        int w = s.PixelWidth, h = s.PixelHeight; var px = new byte[w * h * 4];
        new FormatConvertedBitmap(s, PixelFormats.Bgra32, null, 0).CopyPixels(px, w * 4, 0);
        for (int i = 0; i < px.Length; i += 4)
            for (int c = 0; c < 3; c++) px[i + c] = (byte)Math.Clamp((int)((px[i + c] - 128) * contrast + 128 + brightness), 0, 255);
        return Freeze(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4));
    });

    public static void Save(BitmapSource src, string path, int jpegQuality = 90) => Sta(() =>
    {
        BitmapEncoder enc = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" => new JpegBitmapEncoder { QualityLevel = jpegQuality },
            ".png" => new PngBitmapEncoder(),
            ".bmp" => new BmpBitmapEncoder(),
            ".tif" => new TiffBitmapEncoder(),
            ".gif" => new GifBitmapEncoder(),
            _ => throw new ArgumentException(path)
        };
        enc.Frames.Add(BitmapFrame.Create(src));
        using var fs = File.Create(path); enc.Save(fs);
        return 0;
    });

    // ---- analyzer plumbing ----

    public static FeatureItem Extract(ImageAnalyzer a, string path, long id, string? sha = null)
    {
        var rec = new FileRecord { Id = id, Path = path, Size = new FileInfo(path).Length, Extension = Path.GetExtension(path).ToLowerInvariant(), Category = FileCategory.Image, Sha256 = sha };
        var r = a.Extract(new AnalysisInput { File = rec, Tools = new ToolLocator(), Log = NullLog.Instance, Limits = new PerformanceSettings().Resolve() }, CancellationToken.None);
        if (r == null) throw new InvalidOperationException("extract returned null for " + path);
        rec.Meta = r.Meta;
        return new FeatureItem(id, rec, r.Data);
    }

    public static IReadOnlyList<SimilarPair> Match(ImageAnalyzer a, IReadOnlyList<FeatureItem> items, SimilaritySettings? s = null) =>
        a.Match(items, new MatchContext { Settings = s ?? new SimilaritySettings(), Log = NullLog.Instance }, CancellationToken.None);

    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "dupscout-img-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d); return d;
    }
}
