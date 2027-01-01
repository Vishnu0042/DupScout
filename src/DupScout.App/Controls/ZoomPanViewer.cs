using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DupScout.App.Controls;

/// <summary>
/// View state shared by several <see cref="ZoomPanViewer"/>s so they zoom and pan together.
/// Zoom is relative to "fit in the pane"; the centre is the normalised image point shown in the middle of the pane.
/// </summary>
public sealed class ZoomPanState
{
    public double Zoom { get; private set; } = 1;
    public double CenterX { get; private set; } = 0.5;
    public double CenterY { get; private set; } = 0.5;
    public event Action? Changed;

    public const double MinZoom = 0.1, MaxZoom = 64;

    public void Set(double zoom, double cx, double cy)
    {
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        cx = Math.Clamp(cx, 0, 1); cy = Math.Clamp(cy, 0, 1);
        if (zoom == Zoom && cx == CenterX && cy == CenterY) return;
        Zoom = zoom; CenterX = cx; CenterY = cy; Changed?.Invoke();
    }

    public void Fit() => Set(1, 0.5, 0.5);
}

/// <summary>Maps image-normalised coordinates (0..1) to view DIPs for annotation drawing. <see cref="PixelsPerImagePixel"/> is screen pixels per image pixel.</summary>
public readonly struct ViewerMap
{
    public Rect ImageRect { get; }
    public double PixelsPerImagePixel { get; }
    public ViewerMap(Rect r, double ppp) { ImageRect = r; PixelsPerImagePixel = ppp; }
    public Point ToView(double nx, double ny) => new(ImageRect.X + nx * ImageRect.Width, ImageRect.Y + ny * ImageRect.Height);
    public Rect ToView(double nx, double ny, double nw, double nh) => new(ImageRect.X + nx * ImageRect.Width, ImageRect.Y + ny * ImageRect.Height, nw * ImageRect.Width, nh * ImageRect.Height);
}

/// <summary>
/// Lightweight image viewer: wheel zoom (anchored at the cursor), drag pan, optional before/after split overlay.
/// Renders directly (no child elements) so very large images stay cheap.
/// </summary>
public sealed class ZoomPanViewer : FrameworkElement
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source), typeof(ImageSource), typeof(ZoomPanViewer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty Source2Property = DependencyProperty.Register(nameof(Source2), typeof(ImageSource), typeof(ZoomPanViewer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SplitProperty = DependencyProperty.Register(nameof(Split), typeof(double), typeof(ZoomPanViewer),
        new FrameworkPropertyMetadata(0.5, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(nameof(State), typeof(ZoomPanState), typeof(ZoomPanViewer),
        new FrameworkPropertyMetadata(null, (d, e) => ((ZoomPanViewer)d).OnStateChanged((ZoomPanState?)e.OldValue, (ZoomPanState?)e.NewValue)));

    public static readonly DependencyProperty LayerProperty = DependencyProperty.Register(nameof(Layer), typeof(ImageSource), typeof(ZoomPanViewer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LayerOpacityProperty = DependencyProperty.Register(nameof(LayerOpacity), typeof(double), typeof(ZoomPanViewer),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SourceOpacityProperty = DependencyProperty.Register(nameof(SourceOpacity), typeof(double), typeof(ZoomPanViewer),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Optional picture drawn over <see cref="Source"/> in the same rectangle (heat map, aligned second image, masks). Not used with <see cref="Source2"/>.</summary>
    public ImageSource? Layer { get => (ImageSource?)GetValue(LayerProperty); set => SetValue(LayerProperty, value); }
    public double LayerOpacity { get => (double)GetValue(LayerOpacityProperty); set => SetValue(LayerOpacityProperty, value); }
    /// <summary>Dims the primary picture so a layer reads better (1 = normal).</summary>
    public double SourceOpacity { get => (double)GetValue(SourceOpacityProperty); set => SetValue(SourceOpacityProperty, value); }

    /// <summary>Draws vector annotations (rectangles, quads, lines) in image-normalised coordinates over the picture. Call <see cref="InvalidateOverlay"/> after changing what it draws.</summary>
    public Action<DrawingContext, ViewerMap>? OverlayRenderer { get; set; }
    public void InvalidateOverlay() => InvalidateVisual();

    /// <summary>Zooms and centres so the normalised rectangle (0..1 of the picture) fills about 70% of the pane.</summary>
    public void ZoomToNormalizedRect(double nx, double ny, double nw, double nh)
    {
        var st = State; var s = Source; if (st == null || s == null || ActualHeight < 1) return;
        var (pw, ph) = PixelSize(s);
        var (z, cx, cy) = DupScout.App.Compare.CompareModes.FocusOn(nx, ny, nw, nh, pw / Math.Max(1, ph), ActualWidth / ActualHeight);
        st.Set(z, cx, cy);
    }

    /// <summary>Primary image (left of the split when <see cref="Source2"/> is set).</summary>
    public ImageSource? Source { get => (ImageSource?)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    /// <summary>Optional second image shown right of the split line (before/after mode).</summary>
    public ImageSource? Source2 { get => (ImageSource?)GetValue(Source2Property); set => SetValue(Source2Property, value); }
    public double Split { get => (double)GetValue(SplitProperty); set => SetValue(SplitProperty, value); }
    public ZoomPanState? State { get => (ZoomPanState?)GetValue(StateProperty); set => SetValue(StateProperty, value); }

    private bool _panning, _splitting; private Point _last;

    public ZoomPanViewer()
    {
        ClipToBounds = true; Focusable = true; SnapsToDevicePixels = true;
        State = new ZoomPanState();
        Cursor = Cursors.SizeAll;
    }

    private void OnStateChanged(ZoomPanState? o, ZoomPanState? n)
    {
        if (o != null) o.Changed -= InvalidateVisual;
        if (n != null) n.Changed += InvalidateVisual;
        InvalidateVisual();
    }

    protected override void OnInitialized(EventArgs e) { base.OnInitialized(e); Unloaded += (_, _) => { if (State != null) State.Changed -= InvalidateVisual; }; Loaded += (_, _) => { if (State != null) { State.Changed -= InvalidateVisual; State.Changed += InvalidateVisual; } }; }

    private static (double W, double H) PixelSize(ImageSource s) => s is BitmapSource b ? (b.PixelWidth, b.PixelHeight) : (s.Width, s.Height);
    private double Dpi => VisualTreeHelper.GetDpi(this).DpiScaleX;

    /// <summary>DIPs per image pixel when fitted to this pane (zoom = 1).</summary>
    public double FitScale(ImageSource? s = null)
    {
        s ??= Source; if (s == null || ActualWidth < 1 || ActualHeight < 1) return 1;
        var (w, h) = PixelSize(s); if (w < 1 || h < 1) return 1;
        return Math.Min(ActualWidth / w, ActualHeight / h);
    }

    /// <summary>Sets zoom so one image pixel equals <paramref name="factor"/> screen pixels (1 = 100%).</summary>
    public void ZoomToActual(double factor)
    {
        var st = State; if (st == null) return;
        double k = NativePixelWidth > 0 && Source is BitmapSource b && b.PixelWidth > 0 ? (double)b.PixelWidth / NativePixelWidth : 1;
        st.Set(factor / Dpi / (FitScale() * k), st.CenterX, st.CenterY);
    }

    /// <summary>Real width in pixels of the file when <see cref="Source"/> is a reduced decode of it (0 = Source is the real size), so 100% means real pixels.</summary>
    public int NativePixelWidth { get; set; }

    private Rect ImageRect(ImageSource s, ZoomPanState st)
    {
        var (pw, ph) = PixelSize(s);
        double sc = FitScale(s) * st.Zoom;
        double dw = pw * sc, dh = ph * sc;
        return new Rect(ActualWidth / 2 - st.CenterX * dw, ActualHeight / 2 - st.CenterY * dh, dw, dh);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));   // hit-testable
        var st = State; var a = Source;
        if (st == null) return;
        if (a == null) { return; }
        double effective = FitScale(a) * st.Zoom * Dpi;       // screen pixels per image pixel
        var mode = effective >= 3 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality;

        void Draw(ImageSource s, Rect? clip)
        {
            var dg = new DrawingGroup();
            RenderOptions.SetBitmapScalingMode(dg, mode);
            using (var c = dg.Open()) c.DrawImage(s, ImageRect(s, st));
            if (clip != null) dc.PushClip(new RectangleGeometry(clip.Value));
            dc.DrawDrawing(dg);
            if (clip != null) dc.Pop();
        }

        var b = Source2;
        if (b == null)
        {
            double so = SourceOpacity;
            if (so < 0.999) dc.PushOpacity(so);
            Draw(a, null);
            if (so < 0.999) dc.Pop();
            var layer = Layer;
            if (layer != null && LayerOpacity > 0.001)
            {
                var lg = new DrawingGroup();
                RenderOptions.SetBitmapScalingMode(lg, effective >= 3 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.Linear);
                using (var c = lg.Open()) c.DrawImage(layer, ImageRect(a, st));
                dc.PushOpacity(Math.Clamp(LayerOpacity, 0, 1));
                dc.DrawDrawing(lg);
                dc.Pop();
            }
            if (OverlayRenderer != null)
            {
                dc.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)));
                OverlayRenderer(dc, new ViewerMap(ImageRect(a, st), effective));
                dc.Pop();
            }
            return;
        }

        double sx = Math.Clamp(Split, 0, 1) * ActualWidth;
        Draw(a, new Rect(0, 0, sx, ActualHeight));
        Draw(b, new Rect(sx, 0, Math.Max(0, ActualWidth - sx), ActualHeight));
        var line = new Pen(Brushes.White, 2);
        dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)), 4), new Point(sx, 0), new Point(sx, ActualHeight));
        dc.DrawLine(line, new Point(sx, 0), new Point(sx, ActualHeight));
        var cy = ActualHeight / 2;
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(230, 30, 30, 30)), new Pen(Brushes.White, 2), new Point(sx, cy), 14, 14);
        var tri = new StreamGeometry();
        using (var g = tri.Open())
        {
            g.BeginFigure(new Point(sx - 8, cy), true, true); g.LineTo(new Point(sx - 3, cy - 5), true, false); g.LineTo(new Point(sx - 3, cy + 5), true, false);
            g.BeginFigure(new Point(sx + 8, cy), true, true); g.LineTo(new Point(sx + 3, cy - 5), true, false); g.LineTo(new Point(sx + 3, cy + 5), true, false);
        }
        tri.Freeze();
        dc.DrawGeometry(Brushes.White, null, tri);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var st = State; var s = Source;
        if (st == null || s == null) return;
        var p = e.GetPosition(this);
        var r = ImageRect(s, st);
        double nx = r.Width > 0 ? (p.X - r.X) / r.Width : 0.5, ny = r.Height > 0 ? (p.Y - r.Y) / r.Height : 0.5;     // image point under the cursor
        double factor = Math.Pow(1.0015, e.Delta);
        double nz = Math.Clamp(st.Zoom * factor, ZoomPanState.MinZoom, ZoomPanState.MaxZoom);
        // keep (nx,ny) under the cursor: centre = n - (p - viewCentre) / newSize
        double sc = FitScale(s) * nz; var (pw, ph) = PixelSize(s);
        double dw = pw * sc, dh = ph * sc;
        st.Set(nz, nx - (p.X - ActualWidth / 2) / dw, ny - (p.Y - ActualHeight / 2) / dh);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        var p = e.GetPosition(this);
        if (e.ClickCount == 2 && !(Source2 != null && Math.Abs(p.X - Split * ActualWidth) <= 16)) { State?.Fit(); e.Handled = true; return; }
        if (Source2 != null && Math.Abs(p.X - Split * ActualWidth) <= 16) _splitting = true; else _panning = true;
        _last = p; CaptureMouse(); e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (Source2 != null && !_panning && !_splitting) Cursor = Math.Abs(p.X - Split * ActualWidth) <= 16 ? Cursors.SizeWE : Cursors.SizeAll;
        if (_splitting) { Split = Math.Clamp(p.X / Math.Max(1, ActualWidth), 0.02, 0.98); return; }
        if (!_panning) return;
        var st = State; var s = Source; if (st == null || s == null) return;
        var r = ImageRect(s, st);
        if (r.Width > 0 && r.Height > 0) st.Set(st.Zoom, st.CenterX - (p.X - _last.X) / r.Width, st.CenterY - (p.Y - _last.Y) / r.Height);
        _last = p;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) { base.OnLostMouseCapture(e); _panning = _splitting = false; }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { base.OnMouseLeftButtonUp(e); _panning = _splitting = false; ReleaseMouseCapture(); }
    protected override void OnRenderSizeChanged(SizeChangedInfo info) { base.OnRenderSizeChanged(info); InvalidateVisual(); }
    protected override Size MeasureOverride(Size a) => new(double.IsInfinity(a.Width) ? 200 : a.Width, double.IsInfinity(a.Height) ? 200 : a.Height);
}
