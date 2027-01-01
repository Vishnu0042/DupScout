using DupScout.Core.Ai;
using OpenCvSharp;

namespace DupScout.Accuracy;

/// <summary>Calibration of the technical-quality flags on real photographs with generated degradations. Sharp sources: Commons photos (sources\images\commons-mixed, sharp by selection) and LFW; degradations: gaussian blur sigma 1.5/3/5 px at 1000 px long side, darkening, brightening.</summary>
public static class QualityEvalCommand
{
    public static int Run(string[] a)
    {
        var dir = @"C:\dev\dupscout-testdata\sources\images\commons-mixed"; var tmp = Path.Combine(Path.GetTempPath(), "dupscout-q-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
        var files = Directory.GetFiles(dir, "*.jpg", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
        var lfw = Directory.GetDirectories(@"C:\dev\dupscout-v5\faces\lfw").OrderBy(d => d, StringComparer.Ordinal).Take(400).Select(d => Directory.GetFiles(d, "*.jpg").First()).ToList();
        void Report(string title, List<string> src)
        {
            Console.WriteLine($"\n{title}: {src.Count} photos");
            Console.WriteLine("variant            sharpness p5 / median / p95     flagged blurry   flagged dark   flagged over-exposed");
            foreach (var v in new[] { "original", "blur1.5", "blur3", "blur5", "dark", "bright" })
            {
                var qs = new List<PhotoQuality>(); int i = 0;
                foreach (var f in src)
                {
                    string p = f;
                    if (v != "original")
                    {
                        using var m = Cv2.ImRead(f); if (m.Empty()) continue; double k = Math.Min(1.0, 1000.0 / Math.Max(m.Width, m.Height)); using var s = k < 1 ? m.Resize(new Size((int)(m.Width * k), (int)(m.Height * k))) : m.Clone();
                        if (v.StartsWith("blur")) Cv2.GaussianBlur(s, s, new Size(0, 0), double.Parse(v[4..]) * (s.Width / 1000.0 > 0.5 ? 1 : 0.5));
                        else if (v == "dark") s.ConvertTo(s, MatType.CV_8UC3, 0.30, 0); else s.ConvertTo(s, MatType.CV_8UC3, 1.0, 120);
                        p = Path.Combine(tmp, $"{i++}.jpg"); Cv2.ImWrite(p, s);
                    }
                    if (PhotoQuality.Measure(p) is { } q) qs.Add(q);
                }
                var sh = qs.Select(q => q.Sharpness).OrderBy(x => x).ToList();
                Console.WriteLine($"{v,-16}   {sh[sh.Count / 20],9:0} / {sh[sh.Count / 2],7:0} / {sh[sh.Count * 19 / 20],7:0}      {100.0 * qs.Count(q => q.Blurry) / qs.Count,6:0}%          {100.0 * qs.Count(q => q.Dark) / qs.Count,6:0}%        {100.0 * qs.Count(q => q.Overexposed) / qs.Count,6:0}%");
            }
        }
        Report("Commons photos (natural scenes)", files); Report("LFW (250 px press photos)", lfw);
        try { Directory.Delete(tmp, true); } catch { }
        return 0;
    }
}
