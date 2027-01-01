using System.Collections.Concurrent;

namespace DupScout.Tests.Media;

/// <summary>Generates a library of distinct synthetic videos plus re-encoded/resized/trimmed variants once per test class.</summary>
public sealed class VideoFixture : IDisposable
{
    public string Dir { get; } = MediaEnv.NewTempDir("vid");
    public const int Seconds = 12;

    // name -> lavfi source with {W}x{H} placeholders
    public static readonly (string name, string src)[] Sources =
    {
        ("testsrc2", "testsrc2=s={W}x{H}:r=25"),
        ("mandel", "mandelbrot=s={W}x{H}:r=25"),
        ("life", "life=s={W}x{H}:r=25:mold=10:ratio=0.1:seed=5:life_color=#00ff00:death_color=#aa3030"),
        ("cellauto", "cellauto=s={W}x{H}:r=25:rule=110:random_seed=3:scroll=1"),
        // was lavfi "gradients=...:seed=7": that source ignores its seed and produced different pictures on every run (six runs, six checksums), which made one source unmatchable in some runs
        ("geqE", "color=c=gray:s={W}x{H}:r=25,format=yuv420p,geq=lum='128+100*sin(atan2(Y-H/2,X-W/2)*3+hypot(X-W/2,Y-H/2)/W*6.28*3-T*0.8)'"),
        ("mandel2", "mandelbrot=s={W}x{H}:r=25:start_x=-0.7436438870:start_y=0.1318259042:start_scale=0.5:end_scale=0.01:maxiter=200"),
        ("geqA", "color=c=gray:s={W}x{H}:r=25,format=yuv420p,geq=lum='128+100*sin(X/W*6.28*2+T*0.7)*cos(Y/H*6.28*3+T*0.5)'"),
        ("geqB", "color=c=gray:s={W}x{H}:r=25,format=yuv420p,geq=lum='128+110*sin((X+Y)/W*6.28*3-T*0.9)'"),
        ("geqC", "color=c=gray:s={W}x{H}:r=25,format=yuv420p,geq=lum='128+100*cos(hypot(X-W/2,Y-H/2)/W*6.28*6-T*1.1)'"),
        ("geqD", "color=c=gray:s={W}x{H}:r=25,format=yuv420p,geq=lum='128+100*sin(X/W*6.28*5)*sin(Y/H*6.28*1+T*0.4)'"),
    };

    /// <summary>All generated files: key = "name|variant".</summary>
    public ConcurrentDictionary<string, string> Files { get; } = new();

    public bool Ready { get; }

    public VideoFixture()
    {
        if (!MediaEnv.ToolsPresent) return;
        Parallel.ForEach(Sources, new ParallelOptions { MaxDegreeOfParallelism = 4 }, s =>
        {
            string src = s.src.Replace("{W}", "320").Replace("{H}", "240");
            string orig = Path.Combine(Dir, s.name + "_orig.mp4");
            MediaEnv.Ffmpeg("-f", "lavfi", "-i", src, "-t", Seconds.ToString(), "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", orig);
            Files[s.name + "|orig"] = orig;

            string small = Path.Combine(Dir, s.name + "_small.avi");   // other codec, container, resolution, quality
            MediaEnv.Ffmpeg("-i", orig, "-vf", "scale=160:120", "-c:v", "mpeg4", "-q:v", "8", small);
            Files[s.name + "|small"] = small;

            string big = Path.Combine(Dir, s.name + "_big.webm");      // upscaled VP9
            MediaEnv.Ffmpeg("-i", orig, "-vf", "scale=640:480", "-c:v", "libvpx-vp9", "-crf", "42", "-b:v", "0", "-deadline", "realtime", "-cpu-used", "8", big);
            Files[s.name + "|big"] = big;

            string lowq = Path.Combine(Dir, s.name + "_lowq.mkv");     // same size, much lower bitrate
            MediaEnv.Ffmpeg("-i", orig, "-c:v", "libx264", "-preset", "ultrafast", "-crf", "42", lowq);
            Files[s.name + "|lowq"] = lowq;

            string trimmed = Path.Combine(Dir, s.name + "_trim70.mp4"); // first 70 %
            MediaEnv.Ffmpeg("-i", orig, "-t", (Seconds * 0.7).ToString(System.Globalization.CultureInfo.InvariantCulture), "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-pix_fmt", "yuv420p", trimmed);
            Files[s.name + "|trim70"] = trimmed;
        });
        Ready = true;
    }

    public void Dispose() { try { Directory.Delete(Dir, true); } catch { } }
}

// Serial on purpose: the analyzer enforces per-call ffmpeg time limits (10 s) that a fully loaded machine can legitimately hit,
// so these tests must not compete with the rest of the suite for CPU.
[CollectionDefinition("VideoMedia", DisableParallelization = true)]
public sealed class VideoCollection : ICollectionFixture<VideoFixture> { }
