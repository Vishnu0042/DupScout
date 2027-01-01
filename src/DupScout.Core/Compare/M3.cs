using OpenCvSharp;

namespace DupScout.Core.Compare;

/// <summary>3x3 homogeneous matrix (row-major), double precision. Pixel-centre convention: a sampled grid scaled by k maps x to k*x + (k-1)/2.</summary>
internal readonly struct M3
{
    public readonly double A, B, C, D, E, F, G, H, I;
    public M3(double a, double b, double c, double d, double e, double f, double g, double h, double i) { A = a; B = b; C = c; D = d; E = e; F = f; G = g; H = h; I = i; }
    public static readonly M3 Identity = new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    public static M3 Scale(double kx, double ky) => new(kx, 0, (kx - 1) / 2, 0, ky, (ky - 1) / 2, 0, 0, 1);
    /// <summary>Horizontal mirror of a grid that is <paramref name="w"/> pixels wide: x -> w-1-x.</summary>
    public static M3 FlipX(int w) => new(-1, 0, w - 1, 0, 1, 0, 0, 0, 1);

    public static M3 operator *(M3 p, M3 q) => new(
        p.A * q.A + p.B * q.D + p.C * q.G, p.A * q.B + p.B * q.E + p.C * q.H, p.A * q.C + p.B * q.F + p.C * q.I,
        p.D * q.A + p.E * q.D + p.F * q.G, p.D * q.B + p.E * q.E + p.F * q.H, p.D * q.C + p.E * q.F + p.F * q.I,
        p.G * q.A + p.H * q.D + p.I * q.G, p.G * q.B + p.H * q.E + p.I * q.H, p.G * q.C + p.H * q.F + p.I * q.I);

    public double Det => A * (E * I - F * H) - B * (D * I - F * G) + C * (D * H - E * G);

    public M3? Inverse()
    {
        double det = Det;
        if (Math.Abs(det) < 1e-12) return null;
        double k = 1 / det;
        return new M3((E * I - F * H) * k, (C * H - B * I) * k, (B * F - C * E) * k,
                      (F * G - D * I) * k, (A * I - C * G) * k, (C * D - A * F) * k,
                      (D * H - E * G) * k, (B * G - A * H) * k, (A * E - B * D) * k);
    }

    public (double X, double Y) Apply(double x, double y)
    {
        double w = G * x + H * y + I;
        if (Math.Abs(w) < 1e-12) w = 1e-12;
        return ((A * x + B * y + C) / w, (D * x + E * y + F) / w);
    }

    public bool IsAffine => Math.Abs(G) < 1e-9 && Math.Abs(H) < 1e-9 && Math.Abs(I - 1) < 1e-9;

    public double[] ToArray() => new[] { A, B, C, D, E, F, G, H, I };

    public static M3 FromMat(Mat m)
    {
        if (m.Rows == 2) return new M3(m.At<double>(0, 0), m.At<double>(0, 1), m.At<double>(0, 2), m.At<double>(1, 0), m.At<double>(1, 1), m.At<double>(1, 2), 0, 0, 1);
        return new M3(m.At<double>(0, 0), m.At<double>(0, 1), m.At<double>(0, 2), m.At<double>(1, 0), m.At<double>(1, 1), m.At<double>(1, 2),
                      m.At<double>(2, 0), m.At<double>(2, 1), m.At<double>(2, 2));
    }

    /// <summary>Matrix for cv::warpAffine (2x3) or cv::warpPerspective (3x3). Caller disposes.</summary>
    public Mat ToMat(bool affine) => affine
        ? Mat.FromPixelData(2, 3, MatType.CV_64FC1, new[] { A, B, C, D, E, F }).Clone()
        : Mat.FromPixelData(3, 3, MatType.CV_64FC1, ToArray()).Clone();

    /// <summary>Image corners as pixel EDGES (-0.5..w-0.5), mapped; add 0.5 to get 0..W edge coordinates.</summary>
    public (double X, double Y)[] MapCorners(int w, int h) => new[]
    {
        Apply(-0.5, -0.5), Apply(w - 0.5, -0.5), Apply(w - 0.5, h - 0.5), Apply(-0.5, h - 0.5)
    };
}

internal static class Poly
{
    public static double Area((double X, double Y)[] p)
    {
        double s = 0;
        for (int i = 0; i < p.Length; i++) { var a = p[i]; var b = p[(i + 1) % p.Length]; s += a.X * b.Y - b.X * a.Y; }
        return Math.Abs(s) / 2;
    }

    public static double SignedArea((double X, double Y)[] p)
    {
        double s = 0;
        for (int i = 0; i < p.Length; i++) { var a = p[i]; var b = p[(i + 1) % p.Length]; s += a.X * b.Y - b.X * a.Y; }
        return s / 2;
    }

    public static bool IsConvex((double X, double Y)[] p)
    {
        int sign = 0;
        for (int i = 0; i < p.Length; i++)
        {
            var a = p[i]; var b = p[(i + 1) % p.Length]; var c = p[(i + 2) % p.Length];
            double cr = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
            int s = cr > 1e-9 ? 1 : cr < -1e-9 ? -1 : 0;
            if (s == 0) continue;
            if (sign == 0) sign = s; else if (s != sign) return false;
        }
        return sign != 0;
    }

    /// <summary>Sutherland-Hodgman clip of a (convex) polygon against the rectangle [x0,x1]x[y0,y1].</summary>
    public static List<(double X, double Y)> ClipRect((double X, double Y)[] poly, double x0, double y0, double x1, double y1)
    {
        var cur = poly.ToList();
        cur = Clip(cur, p => p.X >= x0, (a, b) => { double t = (x0 - a.X) / (b.X - a.X); return (x0, a.Y + t * (b.Y - a.Y)); });
        cur = Clip(cur, p => p.X <= x1, (a, b) => { double t = (x1 - a.X) / (b.X - a.X); return (x1, a.Y + t * (b.Y - a.Y)); });
        cur = Clip(cur, p => p.Y >= y0, (a, b) => { double t = (y0 - a.Y) / (b.Y - a.Y); return (a.X + t * (b.X - a.X), y0); });
        cur = Clip(cur, p => p.Y <= y1, (a, b) => { double t = (y1 - a.Y) / (b.Y - a.Y); return (a.X + t * (b.X - a.X), y1); });
        return cur;
    }

    static List<(double X, double Y)> Clip(List<(double X, double Y)> input, Func<(double X, double Y), bool> inside,
        Func<(double X, double Y), (double X, double Y), (double X, double Y)> isect)
    {
        var o = new List<(double X, double Y)>();
        if (input.Count == 0) return o;
        var prev = input[^1];
        foreach (var cur in input)
        {
            bool ci = inside(cur), pi = inside(prev);
            if (ci) { if (!pi) o.Add(isect(prev, cur)); o.Add(cur); }
            else if (pi) o.Add(isect(prev, cur));
            prev = cur;
        }
        return o;
    }
}
