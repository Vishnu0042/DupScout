using System.Globalization;
using System.Windows;
using System.Windows.Media;
using DupScout.Core.Models;

namespace DupScout.App.Controls;

/// <summary>
/// Thumbnail that loads asynchronously (off the UI thread, cached, cancelled when the container is recycled or unloaded).
/// Non-image files, and anything that cannot be decoded, show a type glyph.
/// </summary>
public sealed class ThumbnailImage : FrameworkElement
{
    public static readonly DependencyProperty PathProperty = DependencyProperty.Register(nameof(Path), typeof(string), typeof(ThumbnailImage),
        new FrameworkPropertyMetadata(null, (d, _) => ((ThumbnailImage)d).Reload()));
    public static readonly DependencyProperty CategoryProperty = DependencyProperty.Register(nameof(Category), typeof(FileCategory), typeof(ThumbnailImage),
        new FrameworkPropertyMetadata(FileCategory.Other, (d, _) => ((ThumbnailImage)d).Reload()));
    public static readonly DependencyProperty DecodeWidthProperty = DependencyProperty.Register(nameof(DecodeWidth), typeof(int), typeof(ThumbnailImage),
        new FrameworkPropertyMetadata(96, (d, _) => ((ThumbnailImage)d).Reload()));
    public static readonly DependencyProperty UprightProperty = DependencyProperty.Register(nameof(Upright), typeof(bool), typeof(ThumbnailImage),
        new FrameworkPropertyMetadata(false, (d, _) => ((ThumbnailImage)d).Reload()));
    public static readonly DependencyProperty DurationMsProperty = DependencyProperty.Register(nameof(DurationMs), typeof(long?), typeof(ThumbnailImage),
        new FrameworkPropertyMetadata(null));

    public string? Path { get => (string?)GetValue(PathProperty); set => SetValue(PathProperty, value); }
    public FileCategory Category { get => (FileCategory)GetValue(CategoryProperty); set => SetValue(CategoryProperty, value); }
    public int DecodeWidth { get => (int)GetValue(DecodeWidthProperty); set => SetValue(DecodeWidthProperty, value); }
    /// <summary>Turn the picture by its EXIF orientation (as photo viewers do). Off in duplicate results, where the raw pixels are what is compared.</summary>
    public bool Upright { get => (bool)GetValue(UprightProperty); set => SetValue(UprightProperty, value); }
    public long? DurationMs { get => (long?)GetValue(DurationMsProperty); set => SetValue(DurationMsProperty, value); }

    private ImageSource? _image;
    private CancellationTokenSource? _cts;
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    public ThumbnailImage()
    {
        SnapsToDevicePixels = true;
        Loaded += (_, _) => Reload();
        Unloaded += (_, _) => Cancel();
    }

    private void Cancel()
    {
        var c = _cts; _cts = null;
        if (c != null) { try { c.Cancel(); } catch { } c.Dispose(); }
    }

    private async void Reload()
    {
        Cancel();
        _image = null;
        InvalidateVisual();
        var path = Path; var cat = Category;
        if (string.IsNullOrEmpty(path) || !IsLoaded || (cat != FileCategory.Image && cat != FileCategory.Video)) return;
        if (ThumbnailService.TryGet(path, DecodeWidth, out var hit, Upright)) { _image = hit; InvalidateVisual(); return; }
        var cts = _cts = new CancellationTokenSource();
        try
        {
            var img = await ThumbnailService.LoadAsync(path, DecodeWidth, cat, DurationMs, cts.Token, Upright);
            if (cts.IsCancellationRequested || !ReferenceEquals(_cts, cts)) return;
            _image = img; InvalidateVisual();
        }
        catch (OperationCanceledException) { }
        catch { /* glyph stays */ }
    }

    public static string GlyphFor(FileCategory c) => c switch
    {
        FileCategory.Image => "", FileCategory.Video => "", FileCategory.Audio => "",
        FileCategory.Document => "", FileCategory.Archive => "", _ => ""
    };

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 48 : Math.Min(availableSize.Width, double.IsNaN(Width) ? availableSize.Width : Width),
            double.IsInfinity(availableSize.Height) ? 48 : Math.Min(availableSize.Height, double.IsNaN(Height) ? availableSize.Height : Height));

    protected override void OnRender(DrawingContext dc)
    {
        var rect = new Rect(0, 0, ActualWidth, ActualHeight);
        if (rect.Width < 2 || rect.Height < 2) return;
        var bg = TryFindResource("ControlFillColorSecondaryBrush") as Brush ?? Brushes.Transparent;
        var stroke = TryFindResource("CardStrokeColorDefaultBrush") as Brush ?? Brushes.Gray;
        dc.DrawRoundedRectangle(bg, new Pen(stroke, 1), new Rect(0.5, 0.5, rect.Width - 1, rect.Height - 1), 4, 4);
        if (_image != null)
        {
            double iw = _image.Width, ih = _image.Height;
            if (iw > 0 && ih > 0)
            {
                double s = Math.Min((rect.Width - 2) / iw, (rect.Height - 2) / ih);
                double w = iw * s, h = ih * s;
                var r = new Rect((rect.Width - w) / 2, (rect.Height - h) / 2, w, h);
                dc.PushClip(new RectangleGeometry(new Rect(1, 1, rect.Width - 2, rect.Height - 2), 3, 3));
                dc.DrawImage(_image, r);
                dc.Pop();
            }
            return;
        }
        var fg = TryFindResource("TextFillColorSecondaryBrush") as Brush ?? Brushes.Gray;
        double size = Math.Max(12, Math.Min(rect.Width, rect.Height) * 0.42);
        var ft = new FormattedText(GlyphFor(Category), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(IconFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, fg, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(ft, new Point((rect.Width - ft.Width) / 2, (rect.Height - ft.Height) / 2));
    }
}
