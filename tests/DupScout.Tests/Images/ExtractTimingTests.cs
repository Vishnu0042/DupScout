using System.Diagnostics;
using DupScout.Core.Analysis.Images;
using Microsoft.Win32;
using Xunit.Abstractions;

namespace DupScout.Tests.Images;

public class ExtractTimingTests
{
    private readonly ITestOutputHelper _out;
    public ExtractTimingTests(ITestOutputHelper o) { _out = o; }

    double TimeExtract(string path, int reps)
    {
        var a = new ImageAnalyzer();
        ImageFactory.Extract(a, path, 1);   // warm
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < reps; i++) ImageFactory.Extract(a, path, 1);
        return sw.Elapsed.TotalMilliseconds / reps;
    }

    [Fact]
    public void Extract_timing_12MP_jpeg_and_1MP_png()
    {
        var dir = ImageFactory.TempDir();
        try
        {
            var big = ImageFactory.Render(77, 4000, 3000);
            var jpg = Path.Combine(dir, "12mp.jpg"); ImageFactory.Save(big, jpg, 92);
            var png = Path.Combine(dir, "1mp.png"); ImageFactory.Save(ImageFactory.Resize(big, 1280, 800), png);
            double jms = TimeExtract(jpg, 10), pms = TimeExtract(png, 10);
            _out.WriteLine($"Extract 12MP JPEG ({new FileInfo(jpg).Length / 1024} KB): {jms:F1} ms; 1MP PNG ({new FileInfo(png).Length / 1024} KB): {pms:F1} ms");
            Assert.True(jms < 1500 && pms < 1500);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Extract_scales_with_threads()
    {
        var dir = ImageFactory.TempDir();
        try
        {
            var jpg = Path.Combine(dir, "12mp.jpg"); ImageFactory.Save(ImageFactory.Render(78, 4000, 3000), jpg, 92);
            var a = new ImageAnalyzer(); ImageFactory.Extract(a, jpg, 1);
            var sw = Stopwatch.StartNew();
            Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => ImageFactory.Extract(a, jpg, i));
            _out.WriteLine($"64 x 12MP JPEG on 8 threads: {sw.ElapsedMilliseconds} ms ({sw.Elapsed.TotalMilliseconds / 64:F1} ms/image effective)");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Installed_WIC_decoders_report()
    {
        // WIC decoder category {7ED96837-96F0-4812-B211-F13C24117ED3}
        using var cat = Registry.ClassesRoot.OpenSubKey(@"CLSID\{7ED96837-96F0-4812-B211-F13C24117ED3}\Instance");
        Assert.NotNull(cat);
        foreach (var id in cat!.GetSubKeyNames())
        {
            using var k = Registry.ClassesRoot.OpenSubKey($@"CLSID\{id}");
            _out.WriteLine($"{k?.GetValue("FriendlyName")} | {k?.GetValue("FileExtensions")}");
        }
    }
}
