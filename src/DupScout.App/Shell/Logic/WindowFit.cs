namespace DupScout.App.Shell.Logic;

/// <summary>Size limits for the main window after fitting it to the usable screen area.</summary>
public readonly record struct WindowLimits(double MinWidth, double MinHeight, double Width, double Height);

/// <summary>
/// Pure rule (no WPF): the window must never be larger than the usable screen area, otherwise the status bar and the bottom of every page end up off screen.
/// At 150 % or 200 % scaling on a 1080p or 768p laptop the work area is only about 960x500 or 910x470 DIPs, smaller than the nominal 900x600 minimum.
/// The minimum shrinks to the work area (never above the nominal minimum) and the starting size keeps a small margin when it can.
/// </summary>
public static class WindowFit
{
    public const double Margin = 24;

    public static WindowLimits Compute(double minWidth, double minHeight, double width, double height, double workWidth, double workHeight)
    {
        if (workWidth <= 0 || workHeight <= 0) return new WindowLimits(minWidth, minHeight, width, height);
        double minW = Math.Min(minWidth, workWidth), minH = Math.Min(minHeight, workHeight);
        double w = Math.Min(width, Math.Max(minW, workWidth - Margin));
        double h = Math.Min(height, Math.Max(minH, workHeight - Margin));
        return new WindowLimits(minW, minH, w, h);
    }
}
