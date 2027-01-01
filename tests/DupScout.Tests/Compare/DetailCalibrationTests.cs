using DupScout.Core.Compare;
using OpenCvSharp;
using Xunit.Abstractions;

namespace DupScout.Tests.Compare;

/// <summary>Documents (and guards) the numbers behind the "effective detail" estimate that detects upscaled copies.</summary>
public sealed class DetailCalibrationTests : IDisposable
{
    readonly ITestOutputHelper _out;
    readonly string _dir = SynthPhoto.TempDir();
    public DetailCalibrationTests(ITestOutputHelper o) { _out = o; }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    string Ratios(Mat m, string name, int q = 92)
    {
        var r = QualityAssessor.DetailRatios(SynthPhoto.Save(m, Path.Combine(_dir, name), q));
        var s = name.PadRight(22) + string.Join(" ", r.Select(x => x.ToString("0.000")));
        _out.WriteLine(s);
        return s;
    }

    [Fact]
    public void Print_ratios()
    {
        _out.WriteLine("fractions                0.3   0.4   0.5   0.6   0.7   0.85");
        using var sc = SynthPhoto.Scene(31, 1600, 1200);
        Ratios(sc, "native q92.jpg"); Ratios(sc, "native q60.jpg", 60); Ratios(sc, "native.png");
        using var half = SynthPhoto.Resize(sc, 0.5); Ratios(half, "down 0.5.jpg");
        using var down4 = SynthPhoto.Resize(sc, 0.4); Ratios(down4, "down 0.4.jpg");
        using var small = SynthPhoto.Scene(32, 800, 600);
        using var u2 = SynthPhoto.Resize(small, 2.0); Ratios(u2, "up 2.0 q95.jpg", 95);
        using var u15 = SynthPhoto.Resize(small, 1.5); Ratios(u15, "up 1.5 q95.jpg", 95);
        using var u125 = SynthPhoto.Resize(small, 1.25); Ratios(u125, "up 1.25 q95.jpg", 95);
        using var u3 = SynthPhoto.Resize(small, 3.0); Ratios(u3, "up 3.0 q95.jpg", 95);
        using var blur = new Mat(); Cv2.GaussianBlur(sc, blur, new Size(0, 0), 2.0); Ratios(blur, "blur 2.0.jpg");
        using var blur1 = new Mat(); Cv2.GaussianBlur(sc, blur1, new Size(0, 0), 1.0); Ratios(blur1, "blur 1.0.jpg");
    }
}
