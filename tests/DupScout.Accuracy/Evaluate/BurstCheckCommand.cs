using DupScout.Core;
using DupScout.Core.Models;
using DupScout.Core.Storage;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;

namespace DupScout.Accuracy;

/// <summary>
/// Burst-photo safety check. Burst frames are DIFFERENT photographs (a moment apart): same scene, slight camera shake, a subject that moved. The duplicate engine must not call them duplicates of each other.
/// Synthetic bursts: Commons background (scene) + an LFW face (subject) pasted at a different place in every frame, camera shake of a few pixels and tiny rotation, fresh sensor noise per frame, saved as separate JPEGs.
/// Reported: how many burst pairs end up in a CONFIRMED group (a duplicate claim), a Possible group (shown for review, never called a copy) or nowhere. Also reports exact duplicates and a resized copy of each frame as positive controls.
///   burstcheck [--scenes N] [--frames K] [--subject-width W]
/// </summary>
public static class BurstCheckCommand
{
    /// <summary>JPEG (quality 92) with EXIF DateTimeOriginal and SubSecTimeOriginal when a time is given.</summary>
    static void WriteJpeg(Mat m, string path, DateTime? t, int subMs)
    {
        using var bgr = m.Channels() == 3 ? m.Clone() : m.CvtColor(ColorConversionCodes.GRAY2BGR); var data = new byte[bgr.Width * bgr.Height * 3];
        for (int y = 0; y < bgr.Height; y++) System.Runtime.InteropServices.Marshal.Copy(bgr.Ptr(y), data, y * bgr.Width * 3, bgr.Width * 3);
        var src = BitmapSource.Create(bgr.Width, bgr.Height, 96, 96, PixelFormats.Bgr24, null, data, bgr.Width * 3);
        BitmapMetadata? md = null;
        if (t != null) { md = new BitmapMetadata("jpg"); md.SetQuery("/app1/ifd/exif/{ushort=36867}", t.Value.ToString("yyyy:MM:dd HH:mm:ss")); md.SetQuery("/app1/ifd/exif/{ushort=37521}", subMs.ToString("000")); }
        var enc = new JpegBitmapEncoder { QualityLevel = 92 }; enc.Frames.Add(BitmapFrame.Create(src, null, md, null));
        using var fs = File.Create(path); enc.Save(fs);
    }

    static string Arg(string[] a, string n, string d) { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; }
    public static int Run(string[] a)
    {
        double noiseSigma = double.Parse(Arg(a, "--noise", "3")); double resizeFrac = double.Parse(Arg(a, "--resize", "0.6")); bool withExif = Arg(a, "--exif", "1") == "1"; int burstMs = int.Parse(Arg(a, "--burst-ms", "100")); int scenes = int.Parse(Arg(a, "--scenes", "30")), frames = int.Parse(Arg(a, "--frames", "4")); double subjectFrac = double.Parse(Arg(a, "--subject-width", "0.12"));
        var bgs = Directory.GetFiles(@"C:\dev\dupscout-testdata\sources\images\commons-mixed", "*.jpg", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
        var faces = Directory.GetDirectories(@"C:\dev\dupscout-v5\faces\lfw").OrderBy(d => d, StringComparer.Ordinal).Take(scenes * 3).Select(d => Directory.GetFiles(d, "*.jpg").First()).ToList();
        var dir = Path.Combine(Path.GetTempPath(), "dupscout-burst-" + Guid.NewGuid().ToString("N")); var lib = Path.Combine(dir, "lib"); Directory.CreateDirectory(lib);
        var tmp = Path.Combine(dir, "data"); var rnd = new Random(77); var truth = new Dictionary<string, (int Scene, string Kind)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (int s = 0; s < scenes; s++)
            {
                using var bg0 = Cv2.ImRead(bgs[s % bgs.Count]); double k = 1600.0 / Math.Max(bg0.Width, bg0.Height); using var bg = bg0.Resize(new Size((int)(bg0.Width * k), (int)(bg0.Height * k)));
                using var face = Cv2.ImRead(faces[s]); int fw = (int)(bg.Width * subjectFrac); using var fs = face.Resize(new Size(fw, fw));
                for (int f = 0; f < frames; f++)
                {
                    using var frame = bg.Clone();
                    // camera shake: tiny translation and rotation of the whole frame
                    using var m = Cv2.GetRotationMatrix2D(new Point2f(frame.Width / 2f, frame.Height / 2f), (rnd.NextDouble() - .5) * 0.8, 1.0); m.Set(0, 2, m.At<double>(0, 2) + rnd.Next(-5, 6)); m.Set(1, 2, m.At<double>(1, 2) + rnd.Next(-5, 6));
                    using var shaken = new Mat(); Cv2.WarpAffine(frame, shaken, m, frame.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
                    // the subject is somewhere else in each frame
                    int x = (int)(shaken.Width * (0.1 + 0.2 * f) + rnd.Next(0, 40)), y = (int)(shaken.Height * (0.35 + 0.1 * (f % 2))) + rnd.Next(0, 40);
                    x = Math.Min(x, shaken.Width - fw - 1); y = Math.Min(y, shaken.Height - fw - 1);
                    fs.CopyTo(new Mat(shaken, new Rect(x, y, fw, fw)));
                    using var noise = new Mat(shaken.Size(), shaken.Type()); if (noiseSigma > 0) { Cv2.Randn(noise, Scalar.All(0), Scalar.All(noiseSigma)); Cv2.Add(shaken, noise, shaken); }
                    var p = Path.Combine(lib, $"scene{s:00}_{f}.jpg"); var when = withExif ? new DateTime(2026, 6, 1, 10, 0, 0).AddSeconds(s * 60).AddMilliseconds(f * burstMs) : (DateTime?)null; WriteJpeg(shaken, p, when, (int)(when?.Millisecond ?? 0)); truth[p] = (s, "burst");
                    if (f == 0) { var c = Path.Combine(lib, $"scene{s:00}_0_exactcopy.jpg"); File.Copy(p, c); truth[c] = (s, "exact"); using var small = shaken.Resize(new Size((int)(shaken.Width * resizeFrac), (int)(shaken.Height * resizeFrac))); var rz = Path.Combine(lib, $"scene{s:00}_0_resized.jpg"); WriteJpeg(small, rz, new DateTime(2026, 6, 1, 10, 0, 0).AddSeconds(s * 60).Date == default ? null : (withExif ? new DateTime(2026, 6, 1, 10, 0, 0).AddSeconds(s * 60) : (DateTime?)null), 0); truth[rz] = (s, "resized"); }
                }
            }
            using var svc = new AppServices(tmp);
            var o = new ScanOptions { Roots = { lib }, AnalyzeVideos = false, AnalyzeAudio = false, AnalyzeDocuments = false, AnalyzeArchives = false };
            var sum = svc.Engine.RunAsync(o).GetAwaiter().GetResult();
            var groups = svc.Store.QueryGroups(new GroupQuery { ScanId = sum.ScanId, Take = 100000 }).Select(g => svc.Store.LoadGroup(g.Id)!).ToList();
            int pairsBurst = scenes * frames * (frames - 1) / 2, confirmedBurst = 0, possibleBurst = 0; int exactOk = 0; var resizedScenes = new HashSet<int>();
            var examples = new List<string>();
            foreach (var g in groups)
            {
                var m = g.Members.Select(x => (x, t: truth.GetValueOrDefault(x.File.Path))).ToList(); bool confirmed = g.Kind == GroupKind.Exact || g.Members.All(x => x.Relation != "Similar");
                var burstMembers = m.Where(x => x.t.Kind == "burst").ToList();
                for (int i = 0; i < burstMembers.Count; i++) for (int j = i + 1; j < burstMembers.Count; j++)
                    if (burstMembers[i].t.Scene == burstMembers[j].t.Scene) { if (confirmed) { confirmedBurst++; if (examples.Count < 4) examples.Add($"{Path.GetFileName(burstMembers[i].x.File.Path)} ~ {Path.GetFileName(burstMembers[j].x.File.Path)} ({burstMembers[j].x.Relation}, {g.Summary})"); } else possibleBurst++; }
                if (g.Kind == GroupKind.Exact && m.Any(x => x.t.Kind == "exact")) exactOk++;
                if (g.Kind == GroupKind.SimilarImage && confirmed) foreach (var sc in m.Where(x => x.t.Kind == "resized").Select(x => x.t.Scene)) if (m.Any(x => x.t.Scene == sc && x.t.Kind != "resized")) resizedScenes.Add(sc);
            }
            Console.WriteLine($"EXIF capture times written: {withExif}, frame spacing {burstMs} ms");
            Console.WriteLine($"{scenes} scenes x {frames} burst frames (subject {subjectFrac:P0} of the width), {truth.Count} files, scan {sum.FilesIndexed} files");
            Console.WriteLine($"burst pairs (different photographs): {pairsBurst}; claimed as duplicates (confirmed groups): {confirmedBurst}; shown as possible matches: {possibleBurst}; not grouped: {pairsBurst - confirmedBurst - possibleBurst}");
            Console.WriteLine($"controls: exact copies grouped as exact {exactOk}/{scenes}; resized copies confirmed together with their original {resizedScenes.Count}/{scenes}");
            foreach (var g in groups.Where(g => g.Kind == GroupKind.SimilarImage).Take(6)) Console.WriteLine($"  group {g.Kind} '{g.Summary}': " + string.Join(", ", g.Members.Select(x => Path.GetFileName(x.File.Path) + "[" + x.Relation + ": " + x.Method + "]")));
            foreach (var e in examples) Console.WriteLine("  confirmed burst pair: " + e);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        return 0;
    }
}
