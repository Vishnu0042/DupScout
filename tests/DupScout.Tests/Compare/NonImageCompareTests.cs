using DupScout.Core.Compare;
using DupScout.Core.Models;
using DupScout.Core.Scanning;

namespace DupScout.Tests.Compare;

public sealed class NonImageCompareTests : IDisposable
{
    readonly string _dir = SynthPhoto.TempDir();
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Text_diff_finds_changed_added_and_removed_lines_and_matches_the_app_copy()
    {
        var a = new[] { "one", "two", "three", "four", "five" };
        var b = new[] { "one", "TWO", "three", "five", "six" };
        var r = TextCompare.Diff(a, b);
        Assert.False(r.Identical);
        Assert.Equal(1, r.ChangedLines); Assert.Equal(1, r.OnlyInA); Assert.Equal(1, r.OnlyInB);
        Assert.Contains(r.Rows, x => x.Kind == TextDiffKind.Changed && x.Left == "two" && x.Right == "TWO");
        Assert.Contains(r.Rows, x => x.Kind == TextDiffKind.Removed && x.Left == "four");
        Assert.Contains(r.Rows, x => x.Kind == TextDiffKind.Added && x.Right == "six");
        // the app's LineDiff (still used by the current compare window) must agree row for row
        var app = DupScout.App.Results.Logic.LineDiff.Compute(a, b);
        Assert.Equal(app.Rows.Select(x => ((int)x.Kind, x.Left, x.Right)), r.Rows.Select(x => ((int)x.Kind, x.Left, x.Right)));
        Assert.True(TextCompare.SameLineFraction(r) is > 0.3 and < 1);
    }

    [Fact]
    public void Text_diff_is_bounded_and_reads_files()
    {
        var big = Enumerable.Range(0, 30000).Select(i => "l" + i).ToArray();
        Assert.True(TextCompare.Diff(big, big).TooLarge);
        var pa = Path.Combine(_dir, "a.txt"); var pb = Path.Combine(_dir, "b.txt");
        File.WriteAllText(pa, "alpha\nbeta\ngamma"); File.WriteAllText(pb, "alpha\nBETA\ngamma");
        var r = TextCompare.Compare(pa, pb);
        Assert.Equal(1, r.ChangedLines);
        Assert.True(TextCompare.Compare(pa, Path.Combine(_dir, "missing.txt")).TooLarge);
        Assert.True(TextCompare.Compare(pa, pa).Identical);
    }

    static FileRecord Doc(string name, string format, string info, long size, DateTime mod) =>
        new() { Path = @"C:\d\" + name, Size = size, Extension = Path.GetExtension(name), Category = FileCategory.Document, Meta = new FileMeta(Format: format, Info: info), ModifiedUtc = mod, CreatedUtc = mod };

    [Fact]
    public void Media_info_rows_say_which_side_is_better_only_when_that_is_meaningful()
    {
        var a = new FileRecord { Path = @"C:\v\a.mp4", Size = 90_000_000, Extension = ".mp4", Category = FileCategory.Video, Meta = new FileMeta(1920, 1080, 120_000, "h264 1920x1080", "8000 kbps, 30 fps"), ModifiedUtc = new DateTime(2024, 1, 1), CreatedUtc = new DateTime(2024, 1, 1) };
        var b = new FileRecord { Path = @"C:\v\b.mp4", Size = 40_000_000, Extension = ".mp4", Category = FileCategory.Video, Meta = new FileMeta(1280, 720, 120_500, "hevc 1280x720", "3000 kbps, 24 fps"), ModifiedUtc = new DateTime(2024, 2, 1), CreatedUtc = new DateTime(2024, 2, 1) };
        var rows = MediaInfoCompare.Compare(a, b).ToDictionary(r => r.Property);
        Assert.Equal(BetterSide.A, rows["Resolution"].Better);
        Assert.Equal(BetterSide.A, rows["Bitrate"].Better);
        Assert.Contains("not directly comparable", rows["Bitrate"].Note);
        Assert.Equal(BetterSide.Same, rows["Duration"].Better);                          // within 1%
        Assert.Equal(BetterSide.A, rows["Frame rate"].Better);
        Assert.Equal(BetterSide.Unknown, rows["File size"].Better);                      // smaller/larger is not "better"
        Assert.Equal(BetterSide.Unknown, rows["Modified"].Better);
        Assert.Equal("1920x1080", rows["Resolution"].ValueA); Assert.Equal("1280x720", rows["Resolution"].ValueB);

        var d1 = MediaInfoCompare.Compare(Doc("a.docx", "Word", "5,200 words, 12 pages", 100, DateTime.UtcNow), Doc("b.docx", "Word", "3,100 words, 7 pages", 100, DateTime.UtcNow)).ToDictionary(r => r.Property);
        Assert.Equal(BetterSide.A, d1["Words"].Better); Assert.Equal(BetterSide.A, d1["Pages"].Better); Assert.Equal(BetterSide.Same, d1["File size"].Better);

        var au = MediaInfoCompare.Compare(
            new FileRecord { Path = "a.flac", Size = 1, Extension = ".flac", Category = FileCategory.Audio, Meta = new FileMeta(DurationMs: 1000, Format: "flac") },
            new FileRecord { Path = "b.mp3", Size = 1, Extension = ".mp3", Category = FileCategory.Audio, Meta = new FileMeta(DurationMs: 1000, Format: "mp3 320 kbps") }).ToDictionary(r => r.Property);
        Assert.Equal(BetterSide.A, au["Bitrate"].Better);                                // lossless beats any lossy bitrate
    }

    [Fact]
    public void KeeperSuggester_deep_mode_uses_the_measured_recommendation_and_keeps_the_cheap_mode_intact()
    {
        using var big = SynthPhoto.Scene(41, 2000, 1400); using var small = SynthPhoto.Resize(big, 0.4);
        var pa = SynthPhoto.Save(big, Path.Combine(_dir, "photo.jpg"), 92); var pb = SynthPhoto.Save(small, Path.Combine(_dir, "photo_copy.jpg"), 92);
        FileRecord Rec(long id, string p) => new() { Id = id, Path = p, Size = new FileInfo(p).Length, Extension = ".jpg", Category = FileCategory.Image, Meta = new FileMeta(id == 1 ? 2000 : 800, id == 1 ? 1400 : 560), CreatedUtc = DateTime.UtcNow, ModifiedUtc = DateTime.UtcNow };
        DuplicateGroup Group() => new() { Kind = GroupKind.SimilarImage, Category = FileCategory.Image, Members = { new GroupMember { File = Rec(2, pb) }, new GroupMember { File = Rec(1, pa) } } };

        var g = Group();
        KeeperSuggester.Apply(g);                                                         // existing public API unchanged
        Assert.Single(g.Members, m => m.IsSuggestedKeeper);

        var g2 = Group();
        var rec = KeeperSuggester.ApplyDeep(g2);
        Assert.NotNull(rec);
        var keeper = Assert.Single(g2.Members, m => m.IsSuggestedKeeper);
        Assert.Equal(pa, keeper.File.Path);
        Assert.Contains("Higher resolution", keeper.KeeperReason);
        Assert.Contains("Suggestion only", keeper.KeeperReason);
        Assert.Equal(new FileInfo(pb).Length, g2.ReclaimableBytes);
    }
}
