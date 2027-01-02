using DupScout.Core.Quarantine;
using DupScout.Tests.Engine;
using Xunit;

namespace DupScout.Tests.Safety;

/// <summary>The findings 5.3.1 left open or only partly fixed.</summary>
public sealed class RemainingFindingsTests
{
    // a hand-made plan with SameVolume = false forces the copy, verify, remove-the-source path on one disk
    private static QuarantinePlan CrossPlan(TestEnv e, string src)
    {
        var fi = new FileInfo(src);
        var dest = Path.Combine(e.Review, "20260101-000000", "ExactDuplicates", "0001_" + fi.Name);
        return new QuarantinePlan("cross", e.Review, new[] { new PlannedMove(Path.GetFullPath(src), dest, fi.Length, "ExactDuplicates", false, "Different drive") }, Array.Empty<string>());
    }

    // ---------------- F103: the source is removed through the handle that was checked ----------------
    [Fact]
    public void The_source_cannot_be_swapped_between_the_last_check_and_its_removal()
    {
        using var e = new TestEnv();
        var src = e.Write("a/x.bin", TestEnv.Bytes(6, 100_000));
        bool? swapped = null;
        e.Quarantine.FaultInjection = (point, path) =>
        {
            if (point != "before-delete") return;
            try { File.Move(path, path + ".aside"); File.WriteAllText(path, "somebody else's new file"); swapped = true; }
            catch (IOException) { swapped = false; }
            catch (UnauthorizedAccessException) { swapped = false; }
        };
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.False(swapped, "another program could replace the file after it was checked");
        Assert.Equal(1, res.Succeeded);
        Assert.False(File.Exists(src));
    }

    [Fact]
    public void A_source_that_was_replaced_by_another_file_with_the_same_size_and_time_is_not_removed()
    {
        using var e = new TestEnv();
        var src = e.Write("a/big.bin", new byte[(64 << 20) + 1]);          // over the limit up to which the content is hashed again
        var stamp = File.GetLastWriteTimeUtc(src);
        e.Quarantine.FaultInjection = (point, _) =>
        {
            if (point != "before-source-delete") return;
            File.Move(src, src + ".aside");
            var other = new byte[(64 << 20) + 1]; other[0] = 1;
            File.WriteAllBytes(src, other); File.SetLastWriteTimeUtc(src, stamp);
        };
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.Equal(0, res.Succeeded);
        Assert.True(File.Exists(src), "a file that was never copied was removed");
    }

    [Fact]
    public void A_read_only_source_is_still_moved()
    {
        using var e = new TestEnv();
        var src = e.Write("a/ro.bin", TestEnv.Bytes(6, 1000));
        File.SetAttributes(src, FileAttributes.ReadOnly);
        var res = e.Quarantine.Execute(CrossPlan(e, src));
        Assert.Equal(1, res.Succeeded);
        Assert.False(File.Exists(src));
        var held = Assert.Single(e.Quarantine.GetItems(res.OpId)).QuarantinePath;
        Assert.True((File.GetAttributes(held) & FileAttributes.ReadOnly) != 0);
        File.SetAttributes(held, FileAttributes.Normal);
    }
}
