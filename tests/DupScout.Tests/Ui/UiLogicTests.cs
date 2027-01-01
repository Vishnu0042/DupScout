using DupScout.App.Results.Logic;
using DupScout.Core.Models;

namespace DupScout.Tests.Ui;

public class CsvWriterTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("line1\nline2", "\"line1\nline2\"")]
    [InlineData(" lead", "\" lead\"")]
    [InlineData("", "")]
    public void Escape_follows_rfc4180(string input, string expected) => Assert.Equal(expected, CsvWriter.Escape(input));

    [Fact]
    public void Null_is_empty() { Assert.Equal("", CsvWriter.Escape(null)); Assert.Equal("", CsvWriter.Cell(null)); }

    [Theory]
    [InlineData("=SUM(A1)", "'=SUM(A1)")]
    [InlineData("+1", "'+1")]
    [InlineData("-cmd", "'-cmd")]
    [InlineData("@x", "'@x")]
    public void Cell_defuses_formula_prefixes(string input, string expected) => Assert.Equal(expected, CsvWriter.Cell(input));

    [Fact]
    public void Windows_paths_pass_through_and_commas_are_quoted()
    {
        Assert.Equal(@"C:\Users\me\a.jpg", CsvWriter.Cell(@"C:\Users\me\a.jpg"));
        Assert.Equal("\"C:\\a, b\\c.txt\"", CsvWriter.Cell(@"C:\a, b\c.txt"));
    }

    [Fact]
    public void Row_round_trips_through_a_simple_parser()
    {
        var cells = new[] { "a", "b,c", "d\"e", "f\ng", "" };
        var line = CsvWriter.Line(cells);
        Assert.Equal(cells, Parse(line));
    }

    [Fact]
    public void WriteRow_ends_with_crlf()
    {
        var sw = new StringWriter();
        CsvWriter.WriteRow(sw, new[] { "x", "y" });
        Assert.Equal("x,y\r\n", sw.ToString());
    }

    private static List<string> Parse(string line)
    {
        var res = new List<string>(); var sb = new System.Text.StringBuilder(); bool q = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (q) { if (c == '"') { if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else q = false; } else sb.Append(c); }
            else if (c == '"') q = true;
            else if (c == ',') { res.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        res.Add(sb.ToString());
        return res;
    }
}

public class SelectionStateTests
{
    private static SelectedFile F(string p, long size = 10, long g = 1, int n = 3) => new(p, GroupKind.Exact, size, g, n);

    [Fact]
    public void Starts_empty()
    {
        var s = new SelectionState();
        Assert.Equal(0, s.Count); Assert.Equal(0, s.TotalBytes); Assert.Empty(s.ToPlanInput());
    }

    [Fact]
    public void Add_remove_tracks_bytes_and_ignores_case_duplicates()
    {
        var s = new SelectionState(); int changes = 0; s.Changed += () => changes++;
        Assert.True(s.Add(F(@"C:\a.txt", 100)));
        Assert.False(s.Add(F(@"c:\A.TXT", 100)));
        Assert.Equal(1, s.Count); Assert.Equal(100, s.TotalBytes); Assert.Equal(1, changes);
        Assert.True(s.Remove(@"C:\A.txt"));
        Assert.Equal(0, s.TotalBytes); Assert.False(s.Remove(@"C:\a.txt"));
    }

    [Fact]
    public void AddRange_raises_one_change()
    {
        var s = new SelectionState(); int changes = 0; s.Changed += () => changes++;
        s.AddRange(new[] { F("a", 1), F("b", 2), F("c", 3) });
        Assert.Equal(1, changes); Assert.Equal(6, s.TotalBytes);
        s.Clear(); Assert.Equal(2, changes); Assert.Equal(0, s.TotalBytes);
        s.Clear(); Assert.Equal(2, changes);
    }

    [Fact]
    public void FullySelectedGroups_flags_groups_where_nothing_stays()
    {
        var s = new SelectionState();
        s.AddRange(new[] { F("a", 1, 1, 2), F("b", 1, 1, 2), F("c", 1, 2, 3), F("d", 1, 2, 3) });
        Assert.Equal(new long[] { 1 }, s.FullySelectedGroups());
    }

    [Fact]
    public void AllExceptKeeper_skips_the_flagged_keeper()
    {
        var m = new[] { ("k", false), ("a", true), ("b", false) };
        var pick = SelectionState.AllExceptKeeper(m, x => x.Item2);
        Assert.Equal(new[] { "k", "b" }, pick.Select(x => x.Item1));
    }

    [Fact]
    public void AllExceptKeeper_without_flag_keeps_the_first_and_skips_unselectable()
    {
        var m = new[] { ("a", false), ("b", false), ("c", false) };
        var pick = SelectionState.AllExceptKeeper(m, x => x.Item2, x => x.Item1 != "b");
        Assert.Equal(new[] { "c" }, pick.Select(x => x.Item1));
        Assert.Empty(SelectionState.AllExceptKeeper(Array.Empty<(string, bool)>(), x => x.Item2));
    }

    [Fact]
    public void Plan_input_carries_group_kind()
    {
        var s = new SelectionState();
        s.Add(new SelectedFile("x", GroupKind.SimilarImage, 1, 9, 2));
        Assert.Equal(("x", GroupKind.SimilarImage), s.ToPlanInput().Single());
    }
}

public class RelationAndFormatTests
{
    [Theory]
    [InlineData("Exact", GroupKind.Exact, RelationClass.Exact)]
    [InlineData("", GroupKind.Exact, RelationClass.Exact)]
    [InlineData("", GroupKind.SimilarImage, RelationClass.Similar)]
    [InlineData("Resized", GroupKind.SimilarImage, RelationClass.Resized)]
    [InlineData("Re-compressed", GroupKind.SimilarImage, RelationClass.Recompressed)]
    [InlineData("Re-encoded", GroupKind.SimilarVideo, RelationClass.Recompressed)]
    [InlineData("Cropped", GroupKind.SimilarImage, RelationClass.Cropped)]
    [InlineData("Rotated 90", GroupKind.SimilarImage, RelationClass.Rotated)]
    [InlineData("Mirrored", GroupKind.SimilarImage, RelationClass.Mirrored)]
    [InlineData("Visually similar", GroupKind.SimilarImage, RelationClass.Similar)]
    public void Classify(string rel, GroupKind kind, RelationClass expected) => Assert.Equal(expected, RelationInfo.Classify(rel, kind));

    [Fact]
    public void Similar_never_reads_as_identical()
    {
        var label = RelationInfo.Label(RelationClass.Similar, GroupKind.SimilarImage);
        Assert.Contains("different photo", label);
        Assert.DoesNotContain("duplicate", label, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(RelationClass.Exact, RelationInfo.Classify("Similar", GroupKind.SimilarImage));
    }

    [Fact]
    public void Summary_filter_matches_dominant_relations()
    {
        Assert.True(RelationInfo.SummaryMatches("Resized / re-compressed", RelationClass.Resized));
        Assert.True(RelationInfo.SummaryMatches("Resized / re-compressed", RelationClass.Recompressed));
        Assert.False(RelationInfo.SummaryMatches("Resized / re-compressed", RelationClass.Cropped));
        Assert.True(RelationInfo.SummaryMatches("Rotated, mirrored", RelationClass.Mirrored));
        Assert.True(RelationInfo.SummaryMatches("", RelationClass.Similar));
    }

    [Fact]
    public void Chips_split_and_capitalize()
    {
        Assert.Equal(new[] { "Resized", "Re-compressed" }, RelationInfo.Chips("resized / re-compressed"));
        Assert.Empty(RelationInfo.Chips(null));
    }

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(1023L, "1023 B")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(3L * 1024 * 1024, "3 MB")]
    public void Bytes(long b, string expected) => Assert.Equal(expected.Replace('.', System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator[0]), UiFormat.Bytes(b));

    [Fact]
    public void Duration_and_resolution()
    {
        Assert.Equal("1:05", UiFormat.Duration(65_000));
        Assert.Equal("1:01:01", UiFormat.Duration(3_661_000));
        Assert.Equal("", UiFormat.Duration(null));
        Assert.Equal("4032\u00D73024", UiFormat.Resolution(new FileMeta(4032, 3024)));
        Assert.Equal("", UiFormat.Resolution(null));
    }

    [Theory]
    [InlineData(0.94, "94%")]
    [InlineData(1.0, "100%")]
    [InlineData(87.4, "87%")]
    [InlineData(150.0, "100%")]
    public void Score_percent(double score, string expected) => Assert.Equal(expected, UiFormat.ScorePercent(score));

    [Fact]
    public void Score_is_hidden_when_not_defined() { Assert.Null(UiFormat.ScorePercent(null)); Assert.Null(UiFormat.ScorePercent(double.NaN)); }

    [Fact]
    public void Restore_target_uses_numbered_suffix_and_never_overwrites()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\x\a.jpg", @"C:\x\a (restored 1).jpg" };
        Assert.Equal(@"C:\x\b.jpg", UiFormat.RestoreTarget(@"C:\x\b.jpg", taken.Contains));
        Assert.Equal(@"C:\x\a (restored 2).jpg", UiFormat.RestoreTarget(@"C:\x\a.jpg", taken.Contains));
    }
}
