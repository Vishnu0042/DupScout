using DupScout.Accuracy;

namespace DupScout.Tests.AccuracyHarness;

/// <summary>The synthetic scale library (`scalegen`) is a function of (count, seed): same plan, unique paths, copies of distinct pictures, the intended composition. Nothing here touches the real LFW / Commons sources.</summary>
public class ScaleGenTests
{
    [Theory]
    [InlineData(1000)]
    [InlineData(10000)]
    [InlineData(100000)]
    public void The_plan_has_the_intended_composition_and_unique_paths(int n)
    {
        var plan = ScaleGen.MakePlan(n, 51);
        var c = plan.Kinds.GroupBy(k => k).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(n, plan.Kinds.Length);
        Assert.Equal((int)Math.Round(n * 0.10), c[ScaleGen.Kind.Copy]); Assert.Equal((int)Math.Round(n * 0.10), c[ScaleGen.Kind.Reenc]); Assert.Equal((int)Math.Round(n * 0.10), c[ScaleGen.Kind.Scene]);
        Assert.Equal(Math.Min((int)Math.Round(n * 0.08), 3000), c[ScaleGen.Kind.Large]);                      // large photos are capped so generation stays fast
        Assert.InRange(c[ScaleGen.Kind.Lfw], (int)(n * 0.54), (int)(n * 0.70));
        var other = new[] { ScaleGen.Kind.Tiny, ScaleGen.Kind.Trunc, ScaleGen.Kind.Corrupt, ScaleGen.Kind.Zero, ScaleGen.Kind.BadExt, ScaleGen.Kind.DupName }.Sum(k => c[k]);
        Assert.InRange(other, (int)(n * 0.065), (int)(n * 0.075));
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < n; i++)
        {
            var ext = plan.Kinds[i] == ScaleGen.Kind.Copy ? Path.GetExtension(ScaleGen.RelPath(plan, plan.SrcOf[i])).TrimStart('.') : null;
            Assert.True(paths.Add(ScaleGen.RelPath(plan, i, ext)), $"duplicate path for item {i}");
        }
    }

    [Fact]
    public void Every_copy_and_re_encode_comes_from_a_different_existing_picture_and_no_picture_is_copied_twice()
    {
        var plan = ScaleGen.MakePlan(20000, 7); var bases = plan.Bases.ToHashSet();
        foreach (var kind in new[] { ScaleGen.Kind.Copy, ScaleGen.Kind.Reenc })
        {
            var src = Enumerable.Range(0, plan.Count).Where(i => plan.Kinds[i] == kind).Select(i => plan.SrcOf[i]).ToList();
            Assert.All(src, s => Assert.Contains(s, bases));
            Assert.Equal(src.Count, src.Distinct().Count());                                                // injective: two copies of one picture would collide on name
        }
    }

    [Fact]
    public void The_same_seed_gives_the_same_plan_and_another_seed_a_different_one()
    {
        var a = ScaleGen.MakePlan(5000, 51); var b = ScaleGen.MakePlan(5000, 51); var c = ScaleGen.MakePlan(5000, 52);
        Assert.Equal(a.Kinds, b.Kinds); Assert.Equal(a.SrcOf, b.SrcOf);
        Assert.NotEqual(a.Kinds, c.Kinds);
        for (int i = 0; i < 5000; i += 97) Assert.Equal(ScaleGen.RelPath(a, i), ScaleGen.RelPath(b, i));
    }

    [Fact]
    public void The_exif_orientation_segment_is_readable_by_the_product_s_own_reader()
    {
        using var m = new OpenCvSharp.Mat(40, 60, OpenCvSharp.MatType.CV_8UC3, new OpenCvSharp.Scalar(10, 120, 200));
        OpenCvSharp.Cv2.ImEncode(".jpg", m, out var jpg);
        var path = Path.Combine(Path.GetTempPath(), "dupscout-scalegen-" + Guid.NewGuid().ToString("N") + ".jpg");
        try
        {
            File.WriteAllBytes(path, ScaleGen.WithOrientation(jpg, 6));
            Assert.Equal(6, DupScout.Core.Ai.Faces.ExifOrient.Read(path));
            using var back = OpenCvSharp.Cv2.ImRead(path, OpenCvSharp.ImreadModes.Unchanged);
            Assert.False(back.Empty());                                                                      // still a valid JPEG for other decoders
        }
        finally { File.Delete(path); }
    }
}
