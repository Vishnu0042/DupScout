using DupScout.App.Results.Logic;

namespace DupScout.Tests.Ui;

public class LineDiffTests
{
    private static string[] L(params string[] s) => s;

    private static (List<string> A, List<string> B) Rebuild(DiffResult r)
    {
        var a = new List<string>(); var b = new List<string>();
        foreach (var row in r.Rows)
        {
            if (row.Left != null) a.Add(row.Left);
            if (row.Right != null) b.Add(row.Right);
        }
        return (a, b);
    }

    [Fact]
    public void Identical_texts_are_identical()
    {
        var r = LineDiff.Compute(L("a", "b", "c"), L("a", "b", "c"));
        Assert.True(r.Identical);
        Assert.All(r.Rows, x => Assert.Equal(DiffKind.Same, x.Kind));
        Assert.Equal(3, r.Rows.Count);
    }

    [Fact]
    public void Empty_inputs()
    {
        Assert.True(LineDiff.Compute(L(), L()).Identical);
        var r = LineDiff.Compute(L(), L("x", "y"));
        Assert.Equal(2, r.OnlyInB); Assert.Equal(0, r.OnlyInA);
        var r2 = LineDiff.Compute(L("x"), L());
        Assert.Equal(1, r2.OnlyInA);
    }

    [Fact]
    public void Single_changed_line_is_paired()
    {
        var r = LineDiff.Compute(L("a", "b", "c"), L("a", "B", "c"));
        Assert.Equal(1, r.ChangedLines); Assert.Equal(0, r.OnlyInA); Assert.Equal(0, r.OnlyInB);
        var row = r.Rows.Single(x => x.Kind == DiffKind.Changed);
        Assert.Equal("b", row.Left); Assert.Equal("B", row.Right); Assert.Equal(2, row.LeftNo); Assert.Equal(2, row.RightNo);
    }

    [Fact]
    public void Insertions_and_deletions_are_reported()
    {
        var r = LineDiff.Compute(L("a", "b", "c", "d"), L("a", "c", "d", "e"));
        Assert.Equal(1, r.OnlyInA);          // "b"
        Assert.Equal(1, r.OnlyInB);          // "e"
        Assert.Equal(0, r.ChangedLines);
        var (a, b) = Rebuild(r);
        Assert.Equal(new[] { "a", "b", "c", "d" }, a);
        Assert.Equal(new[] { "a", "c", "d", "e" }, b);
    }

    [Fact]
    public void Rows_always_reconstruct_both_inputs()
    {
        var rnd = new Random(7);
        for (int t = 0; t < 200; t++)
        {
            var a = Enumerable.Range(0, rnd.Next(0, 40)).Select(_ => rnd.Next(0, 6).ToString()).ToArray();
            var b = Enumerable.Range(0, rnd.Next(0, 40)).Select(_ => rnd.Next(0, 6).ToString()).ToArray();
            var r = LineDiff.Compute(a, b);
            Assert.False(r.TooLarge);
            var (ra, rb) = Rebuild(r);
            Assert.Equal(a, ra); Assert.Equal(b, rb);
            // line numbers are 1-based and strictly increasing per side
            var ln = r.Rows.Where(x => x.LeftNo != null).Select(x => x.LeftNo!.Value).ToList();
            Assert.Equal(Enumerable.Range(1, a.Length), ln);
        }
    }

    [Fact]
    public void Edit_script_is_minimal_for_simple_case()
    {
        // LCS of ABCABBA / CBABAC has length 4 -> edit distance 5 (Myers' paper example)
        var a = "ABCABBA".Select(c => c.ToString()).ToArray(); var b = "CBABAC".Select(c => c.ToString()).ToArray();
        var r = LineDiff.Compute(a, b);
        int same = r.Rows.Count(x => x.Kind == DiffKind.Same);
        Assert.Equal(4, same);
    }

    [Fact]
    public void Too_many_lines_falls_back_gracefully()
    {
        var big = Enumerable.Range(0, 20001).Select(i => i.ToString()).ToArray();
        var r = LineDiff.Compute(big, big);
        Assert.True(r.TooLarge);
        Assert.False(string.IsNullOrEmpty(r.Reason));
        Assert.False(r.Identical);
    }

    [Fact]
    public void Totally_different_large_texts_fall_back_instead_of_exploding()
    {
        var a = Enumerable.Range(0, 6000).Select(i => "a" + i).ToArray();
        var b = Enumerable.Range(0, 6000).Select(i => "b" + i).ToArray();
        var r = LineDiff.Compute(a, b, maxLines: 20000, maxEdits: 2500);
        Assert.True(r.TooLarge);
        Assert.Empty(r.Rows);
    }

    [Fact]
    public void Large_but_similar_texts_still_diff()
    {
        var a = Enumerable.Range(0, 15000).Select(i => "line " + i).ToArray();
        var b = a.ToArray(); b[7000] = "changed"; b[9000] = "changed too";
        var r = LineDiff.Compute(a, b);
        Assert.False(r.TooLarge);
        Assert.Equal(2, r.ChangedLines);
        Assert.Equal(15000, r.Rows.Count);
    }
}
