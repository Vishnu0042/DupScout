using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DupScout.Core.Compare;

namespace DupScout.App.Compare;

/// <summary>
/// Draws the two pictures side by side with a line for every matched local detail: green = agrees with the one alignment that was found (inlier),
/// red = does not (outlier). Coordinates are native pixels of each file, so the lines stay right whatever size the previews are decoded at.
/// </summary>
public sealed class MatchesView : FrameworkElement
{
    private BitmapSource? _a, _b;
    private int _wa, _ha, _wb, _hb;
    private IReadOnlyList<MatchPair> _matches = Array.Empty<MatchPair>();
    private bool _showOutliers = true;
    private static readonly Pen Inlier = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(215, 64, 200, 96)), 1.3));
    private static readonly Pen Outlier = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(150, 232, 72, 72)), 1.0));
    private static Pen Freeze(Pen p) { if (p.Brush.CanFreeze) p.Brush.Freeze(); p.Freeze(); return p; }

    public bool ShowOutliers { get => _showOutliers; set { _showOutliers = value; InvalidateVisual(); } }

    public void Set(BitmapSource? a, int nativeWa, int nativeHa, BitmapSource? b, int nativeWb, int nativeHb, IReadOnlyList<MatchPair> matches)
    {
        _a = a; _b = b; _wa = nativeWa; _ha = nativeHa; _wb = nativeWb; _hb = nativeHb; _matches = matches;
        InvalidateVisual();
    }

    public void Clear() => Set(null, 0, 0, null, 0, 0, Array.Empty<MatchPair>());

    protected override Size MeasureOverride(Size a) => new(double.IsInfinity(a.Width) ? 300 : a.Width, double.IsInfinity(a.Height) ? 200 : a.Height);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_a == null || _b == null || _wa <= 0 || _wb <= 0) return;
        const double gap = 18;
        double half = (ActualWidth - gap) / 2;
        Rect Fit(int w, int h, double x0)
        {
            double s = Math.Min(half / w, ActualHeight / h);
            double dw = w * s, dh = h * s;
            return new Rect(x0 + (half - dw) / 2, (ActualHeight - dh) / 2, dw, dh);
        }
        var ra = Fit(_wa, _ha, 0); var rb = Fit(_wb, _hb, half + gap);
        dc.DrawImage(_a, ra); dc.DrawImage(_b, rb);
        var frame = new Pen(new SolidColorBrush(Color.FromArgb(90, 128, 128, 128)), 1);
        dc.DrawRectangle(null, frame, ra); dc.DrawRectangle(null, frame, rb);
        foreach (var m in _matches.Where(m => !m.Inlier && _showOutliers)) Line(dc, m, ra, rb, Outlier);
        foreach (var m in _matches.Where(m => m.Inlier)) Line(dc, m, ra, rb, Inlier);

        var tf = new Typeface("Segoe UI");
        var fg = TryFindResource("TextFillColorSecondaryBrush") as Brush ?? Brushes.Gray;
        double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawText(new FormattedText("A", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 12, fg, ppd), new Point(ra.X + 4, ra.Y + 2));
        dc.DrawText(new FormattedText("B", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 12, fg, ppd), new Point(rb.X + 4, rb.Y + 2));
    }

    private void Line(DrawingContext dc, MatchPair m, Rect ra, Rect rb, Pen pen)
    {
        var p1 = new Point(ra.X + m.Ax / (double)_wa * ra.Width, ra.Y + m.Ay / (double)_ha * ra.Height);
        var p2 = new Point(rb.X + m.Bx / (double)_wb * rb.Width, rb.Y + m.By / (double)_hb * rb.Height);
        dc.DrawLine(pen, p1, p2);
        dc.DrawEllipse(pen.Brush, null, p1, 2, 2); dc.DrawEllipse(pen.Brush, null, p2, 2, 2);
    }
}
