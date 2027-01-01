namespace DupScout.App.Shell.Logic;

/// <summary>An sRGB colour with alpha, 0-255 per channel (no WPF types, so the maths is unit-tested).</summary>
public readonly record struct Rgba(byte A, byte R, byte G, byte B)
{
    public static Rgba Opaque(byte r, byte g, byte b) => new(255, r, g, b);
    public override string ToString() => A == 255 ? $"#{R:X2}{G:X2}{B:X2}" : $"#{A:X2}{R:X2}{G:X2}{B:X2}";
}

/// <summary>WCAG 2.x contrast maths: relative luminance, ratio, alpha compositing. Text needs 4.5:1 (large text and UI components 3:1).</summary>
public static class Contrast
{
    public const double TextAa = 4.5, UiAa = 3.0;

    private static double Lin(byte c)
    {
        double s = c / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    public static double Luminance(Rgba c) => 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);

    /// <summary>Contrast ratio (1 to 21) of two OPAQUE colours; composite translucent ones first with <see cref="Over"/>.</summary>
    public static double Ratio(Rgba a, Rgba b)
    {
        double la = Luminance(a), lb = Luminance(b);
        double hi = Math.Max(la, lb), lo = Math.Min(la, lb);
        return (hi + 0.05) / (lo + 0.05);
    }

    /// <summary>The colour <paramref name="top"/> (possibly translucent) looks like when drawn over the opaque <paramref name="below"/>.</summary>
    public static Rgba Over(Rgba top, Rgba below)
    {
        double a = top.A / 255.0;
        byte Mix(byte t, byte b) => (byte)Math.Round(t * a + b * (1 - a));
        return Rgba.Opaque(Mix(top.R, below.R), Mix(top.G, below.G), Mix(top.B, below.B));
    }
}
