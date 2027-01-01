using System.Windows;
using System.Windows.Media;

namespace DupScout.App.Shell;

/// <summary>Minimal line + area chart for rolling samples (drawn with plain WPF geometry; no chart library).</summary>
public sealed class SparklineChart : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(nameof(Values), typeof(IReadOnlyList<double>), typeof(SparklineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MaxValueProperty = DependencyProperty.Register(nameof(MaxValue), typeof(double), typeof(SparklineChart),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(SparklineChart),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(nameof(GridBrush), typeof(Brush), typeof(SparklineChart),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SlotsProperty = DependencyProperty.Register(nameof(Slots), typeof(int), typeof(SparklineChart),
        new FrameworkPropertyMetadata(240, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double>? Values { get => (IReadOnlyList<double>?)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    /// <summary>Fixed upper bound (e.g. 100 for percent). 0 = scale to the data.</summary>
    public double MaxValue { get => (double)GetValue(MaxValueProperty); set => SetValue(MaxValueProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public Brush GridBrush { get => (Brush)GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }
    /// <summary>Number of samples that span the full width (the right edge is "now").</summary>
    public int Slots { get => (int)GetValue(SlotsProperty); set => SetValue(SlotsProperty, value); }

    public void Refresh() => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 4 || h < 4) return;
        var gridPen = new Pen(GridBrush, 1) { DashStyle = DashStyles.Dot }; gridPen.Freeze();
        for (int i = 1; i < 4; i++) { double y = Math.Round(h * i / 4) + 0.5; dc.DrawLine(gridPen, new Point(0, y), new Point(w, y)); }
        dc.DrawRectangle(null, new Pen(GridBrush, 1), new Rect(0.5, 0.5, w - 1, h - 1));

        var v = Values;
        if (v == null || v.Count < 2) return;
        double max = MaxValue > 0 ? MaxValue : Math.Max(1e-9, v.Max() * 1.15);
        int slots = Math.Max(2, Slots);
        double step = w / (slots - 1);
        double x0 = w - (v.Count - 1) * step;
        var pts = new List<Point>(v.Count);
        for (int i = 0; i < v.Count; i++)
            pts.Add(new Point(x0 + i * step, h - 2 - Math.Clamp(v[i] / max, 0, 1) * (h - 4)));

        var fill = new StreamGeometry();
        using (var c = fill.Open())
        {
            c.BeginFigure(new Point(pts[0].X, h), true, true);
            foreach (var p in pts) c.LineTo(p, true, false);
            c.LineTo(new Point(pts[^1].X, h), true, false);
        }
        fill.Freeze();
        var areaBrush = Stroke.Clone(); areaBrush.Opacity = 0.18;
        dc.DrawGeometry(areaBrush, null, fill);

        var line = new StreamGeometry();
        using (var c = line.Open())
        {
            c.BeginFigure(pts[0], false, false);
            c.PolyLineTo(pts.Skip(1).ToList(), true, true);
        }
        line.Freeze();
        dc.DrawGeometry(null, new Pen(Stroke, 2) { LineJoin = PenLineJoin.Round }, line);
    }
}
