using DupScout.Core.Compare;
using DupScout.Core.Models;
using OpenCvSharp;
using Xunit.Abstractions;

namespace DupScout.Tests.Compare;

public sealed class QualityAssessorTests : IDisposable
{
    readonly ITestOutputHelper _out;
    readonly string _dir = SynthPhoto.TempDir();
    long _id;

    public QualityAssessorTests(ITestOutputHelper o) { _out = o; }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    FileRecord Rec(string path, DateTime? when = null)
    {
        var t = when ?? new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        return new FileRecord { Id = ++_id, Path = path, Size = new FileInfo(path).Length, Extension = Path.GetExtension(path).ToLowerInvariant(), Category = FileCategory.Image, CreatedUtc = t, ModifiedUtc = t };
    }

    string Jpg(Mat m, string name, int q) => SynthPhoto.Save(m, Path.Combine(_dir, name), q);

    /// <summary>A file written a moment ago can be held briefly by another process on Windows (real-time antivirus or the search indexer scanning it): wait for the handle instead of failing.</summary>
    static byte[] ReadWhenReleased(string path)
    {
        for (int i = 0; ; i++)
            try { return File.ReadAllBytes(path); }
            catch (IOException) when (i < 50) { Thread.Sleep(100); }
    }

    GroupAssessment Run(params FileRecord[] files)
    {
        var a = QualityAssessor.Assess(files);
        _out.WriteLine($"{a.ElapsedMs} ms  | {a.Recommendation.Headline}  margin {a.Recommendation.Margin}");
        foreach (var f in a.Files) _out.WriteLine($"  #{f.Rank} {f.Name} score {f.Score:0.0}: " + string.Join(" | ", f.Criteria.Select(c => $"{c.Id} {c.Points:0.0}/{c.MaxPoints} [{c.Detail}]")) + $"  [{f.Properties.FirstOrDefault(p => p.Name == "Analysis time")?.Value}] sharp {f.Sharpness:0.0} blk {f.Blockiness:0.00} eff {f.EffectiveScale:0.00} q {f.JpegQuality}");
        foreach (var r in a.Recommendation.Reasons) _out.WriteLine("  + " + r);
        foreach (var r in a.Recommendation.Caveats) _out.WriteLine("  ! " + r);
        foreach (var o in a.Recommendation.Others) _out.WriteLine($"  - {Path.GetFileName(o.Path)}: " + string.Join("; ", o.Reasons));
        return a;
    }

    [Fact]
    public void Higher_resolution_wins_with_the_numbers_in_the_reason()
    {
        using var big = SynthPhoto.Scene(1, 2400, 1600); using var small = SynthPhoto.Resize(big, 0.4);
        var a = Run(Rec(Jpg(big, "big.jpg", 92)), Rec(Jpg(small, "small.jpg", 92)));
        Assert.Equal("big.jpg", Path.GetFileName(a.Recommendation.KeepPath));
        Assert.Equal(KeeperConfidence.Clear, a.Recommendation.Confidence);
        Assert.Contains(a.Recommendation.Reasons, r => r.StartsWith("Higher resolution") && r.Contains("2400x1600") && r.Contains("960x640"));
        Assert.Contains(a.Recommendation.Others.Single().Reasons, r => r.StartsWith("Lower resolution"));
    }

    [Fact]
    public void Bloated_recompressed_larger_file_does_not_win()
    {
        using var orig = SynthPhoto.Scene(2, 1600, 1200);
        var pa = Jpg(orig, "orig.jpg", 80);
        using var low = Cv2.ImRead(Jpg(orig, "tmp_low.jpg", 25));              // heavy compression, then re-saved at q100: bigger file, worse picture
        var pb = Jpg(low, "bloat.jpg", 100);
        Assert.True(new FileInfo(pb).Length > new FileInfo(pa).Length * 1.1, $"setup: the re-save must be larger ({new FileInfo(pb).Length} vs {new FileInfo(pa).Length})");
        var a = Run(Rec(pa), Rec(pb));
        Assert.Equal("orig.jpg", Path.GetFileName(a.Recommendation.KeepPath));
        var bloat = a.Files.Single(f => f.Name == "bloat.jpg"); var good = a.Files.Single(f => f.Name == "orig.jpg");
        Assert.True(bloat.Blockiness > good.Blockiness + 0.05, $"blockiness {bloat.Blockiness} vs {good.Blockiness}");
        Assert.True(bloat.Sharpness <= good.Sharpness * 1.02);                    // sharpness at a common size does not see the inherited blocking: blockiness does
        Assert.True(bloat.JpegQuality > good.JpegQuality, "the quantisation tables alone would have favoured the bloated copy");
        Assert.NotEqual(KeeperConfidence.Tie, a.Recommendation.Confidence);
        Assert.Contains(a.Recommendation.Others.Single().Reasons, r => r.Contains("Larger file"));
    }

    [Fact]
    public void Upscaled_copy_does_not_beat_the_native_picture()
    {
        using var native = SynthPhoto.Scene(3, 900, 600);
        using var up = SynthPhoto.Resize(native, 2.0);
        var a = Run(Rec(Jpg(native, "native.jpg", 92)), Rec(Jpg(up, "upscaled.jpg", 95)));
        var u = a.Files.Single(f => f.Name == "upscaled.jpg"); var n = a.Files.Single(f => f.Name == "native.jpg");
        Assert.True(u.LikelyUpscaled, "effective scale " + u.EffectiveScale);
        Assert.False(n.LikelyUpscaled, "effective scale " + n.EffectiveScale);
        Assert.Equal("native.jpg", Path.GetFileName(a.Recommendation.KeepPath));
        Assert.Contains(a.Recommendation.Reasons, r => r.StartsWith("Native resolution"));
        Assert.Contains(a.Recommendation.Caveats, c => c.Contains("looks upscaled"));
    }

    [Fact]
    public void Exif_rich_file_beats_a_stripped_copy_with_identical_pixels()
    {
        using var m = SynthPhoto.Scene(4, 1200, 800);
        var plain = Jpg(m, "stripped.jpg", 92);
        var rich = Path.Combine(_dir, "rich.jpg");
        File.WriteAllBytes(rich, ExifBuilder.WithExif(File.ReadAllBytes(plain), ExifBuilder.Segment("Canon", "EOS R5", "2023:07:14 10:22:31", true)));
        var a = Run(Rec(plain), Rec(rich));
        Assert.Equal("rich.jpg", Path.GetFileName(a.Recommendation.KeepPath));
        Assert.NotEqual(KeeperConfidence.Tie, a.Recommendation.Confidence);
        var r = a.Files.Single(f => f.Name == "rich.jpg");
        Assert.Equal("Canon", r.Exif.Make); Assert.Equal("EOS R5", r.Exif.Model); Assert.True(r.Exif.HasGps); Assert.StartsWith("2023:07:14", r.Exif.DateTaken);
        Assert.Contains(a.Recommendation.Reasons, x => x.StartsWith("More complete metadata") && x.Contains("camera") && x.Contains("GPS"));
        Assert.Contains(a.Recommendation.Caveats, c => c.Contains("Missing metadata may have been removed"));
    }

    [Fact]
    public void Truncated_and_corrupt_files_are_never_recommended()
    {
        using var big = SynthPhoto.Scene(5, 2000, 1500); using var small = SynthPhoto.Resize(big, 0.5);
        var good = Jpg(small, "ok_small.jpg", 90);
        var full = Jpg(big, "full.jpg", 95);
        var cut = Path.Combine(_dir, "truncated_big.jpg");
        var bytes = ReadWhenReleased(full); File.WriteAllBytes(cut, bytes[..(bytes.Length * 6 / 10)]);
        var garbage = Path.Combine(_dir, "garbage.jpg"); File.WriteAllBytes(garbage, new byte[3000]);
        var a = Run(Rec(cut), Rec(garbage), Rec(good));
        Assert.Equal("ok_small.jpg", Path.GetFileName(a.Recommendation.KeepPath));
        Assert.Equal(KeeperConfidence.Clear, a.Recommendation.Confidence);
        var t = a.Files.Single(f => f.Name == "truncated_big.jpg");
        Assert.Equal(IntegrityStatus.Truncated, t.Integrity); Assert.False(t.Eligible);
        Assert.Equal(IntegrityStatus.Unreadable, a.Files.Single(f => f.Name == "garbage.jpg").Integrity);
        Assert.Equal(3, a.Files.Last().Rank);                                              // damaged files rank last
        Assert.All(a.Recommendation.Others, o => Assert.Contains(o.Reasons, r => r.StartsWith("Damaged")));

        var onlyBad = QualityAssessor.Assess(new[] { Rec(cut), Rec(garbage) });
        Assert.Null(onlyBad.Recommendation.KeepFileId);
        Assert.Contains("damaged", onlyBad.Recommendation.Headline);
    }

    [Fact]
    public void Identical_copies_are_a_tie_even_when_names_differ_slightly()
    {
        using var m = SynthPhoto.Scene(6, 1000, 700);
        var p1 = Jpg(m, "a.jpg", 90); var p2 = Path.Combine(_dir, "b.jpg"); File.Copy(p1, p2);
        var r1 = Rec(p1); r1.Sha256 = "AA"; var r2 = Rec(p2); r2.Sha256 = "aa";
        var a = Run(r1, r2);
        Assert.Equal(KeeperConfidence.Tie, a.Recommendation.Confidence);
        Assert.Contains(a.Recommendation.Reasons, r => r.Contains("byte-identical"));
        // same pixels, different file (no hash known): still a tie because nothing measurable differs
        var a2 = Run(Rec(p1), Rec(p2));
        Assert.Equal(KeeperConfidence.Tie, a2.Recommendation.Confidence);
        Assert.Contains(a2.Recommendation.Caveats, c => c.Contains("No clear winner"));
    }

    [Fact]
    public void Conflicting_criteria_never_produce_a_clear_verdict()
    {
        using var big = SynthPhoto.Scene(7, 2400, 1600); using var small = SynthPhoto.Resize(big, 0.5);
        // large but heavily compressed vs half-size but clean
        var a = Run(Rec(Jpg(big, "large_lossy.jpg", 28)), Rec(Jpg(small, "small_clean.jpg", 96)));
        Assert.NotEqual(KeeperConfidence.Clear, a.Recommendation.Confidence);
        Assert.Contains(a.Recommendation.Caveats, c => c.StartsWith("Criteria disagree"));
        Assert.Equal(2, a.Recommendation.Ranking.Count);                                   // full ranking is always returned for the user to override
    }

    [Fact]
    public void Whatsapp_style_name_loses_against_a_camera_named_copy_with_the_same_pixels()
    {
        using var m = SynthPhoto.Scene(8, 1200, 800);
        var p1 = Jpg(m, "IMG-20230714-WA0001.jpg", 92); var p2 = Path.Combine(_dir, "IMG_20230714_102231.jpg"); File.Copy(p1, p2);
        var a = Run(Rec(p1), Rec(p2));
        Assert.Equal("IMG_20230714_102231.jpg", Path.GetFileName(a.Recommendation.KeepPath));
        Assert.Contains(a.Recommendation.Others.Single().Reasons, r => r.Contains("less original-looking"));
    }

    [Fact]
    public void Earliest_copy_gets_credit_but_newest_does_not_win_by_itself()
    {
        using var m = SynthPhoto.Scene(9, 1200, 800);
        var p1 = Jpg(m, "x1.jpg", 92); var p2 = Path.Combine(_dir, "x2.jpg"); File.Copy(p1, p2);
        var old = Rec(p1, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)); var fresh = Rec(p2, new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        var a = Run(fresh, old);
        Assert.Equal(old.Id, a.Recommendation.KeepFileId);
        Assert.Contains(a.Recommendation.Reasons, r => r.StartsWith("Earliest copy"));
    }

    [Fact]
    public void Score_is_the_sum_of_its_public_criteria_and_is_deterministic_in_any_member_order()
    {
        using var big = SynthPhoto.Scene(10, 1800, 1200); using var small = SynthPhoto.Resize(big, 0.6);
        var r = new[] { Rec(Jpg(big, "p1.jpg", 90)), Rec(Jpg(small, "p2.jpg", 80)), Rec(Jpg(small, "p3 (1).jpg", 60)) };
        var a1 = QualityAssessor.Assess(r); var a2 = QualityAssessor.Assess(r.Reverse().ToArray());
        foreach (var f in a1.Files) Assert.Equal(f.Score, f.Criteria.Sum(c => c.Points), 3);
        Assert.Equal(a1.Recommendation.KeepFileId, a2.Recommendation.KeepFileId);
        Assert.Equal(a1.Files.Select(f => (f.FileId, f.Score)), a2.Files.Select(f => (f.FileId, f.Score)));
        Assert.Equal(a1.Recommendation.Reasons, a2.Recommendation.Reasons);
        Assert.Equal(3, a1.Recommendation.Ranking.Count);
        Assert.Contains(a1.Files.Single(f => f.Name == "p3 (1).jpg").NameHints, h => h.Contains("copy"));
    }

    [Fact]
    public void Jpeg_quality_estimate_and_exif_reader_work_on_real_encoder_output()
    {
        using var m = SynthPhoto.Scene(12, 800, 600);
        foreach (int q in new[] { 95, 85, 70, 50, 30 })
        {
            var s = JpegReader.Read(Jpg(m, $"q{q}.jpg", q));
            Assert.True(s.IsJpeg); Assert.True(s.HasEndMarker); Assert.Equal(800, s.Width); Assert.Equal(600, s.Height);
            Assert.InRange(s.Quality!.Value, q - 1, q + 1); Assert.True(s.QualityExact);
        }
        var ex = JpegReader.Read(Path.Combine(_dir, "q95.jpg"));
        Assert.True(ex.Exif.IsEmpty);
    }

    [Fact]
    public void Ten_twelve_megapixel_jpegs_are_assessed_quickly()
    {
        using var big = SynthPhoto.Scene(13, 4000, 3000);
        var recs = new List<FileRecord>();
        for (int i = 0; i < 10; i++) recs.Add(Rec(Jpg(big, $"p{i}.jpg", 70 + i * 3)));
        QualityAssessor.Assess(recs.Take(2).ToList());                                       // warm-up
        var a = Run(recs.ToArray());
        _out.WriteLine($"10 x 12MP assessed in {a.ElapsedMs} ms");
        Assert.True(a.ElapsedMs < 4000, a.ElapsedMs.ToString());
        Assert.Equal(10, a.Files.Count);
    }

    // ---- other categories ---------------------------------------------------------------------------------------------------------

    static FileRecord Media(long id, string name, FileCategory c, FileMeta meta, long size = 1000, DateTime? mod = null) =>
        new() { Id = id, Path = @"C:\media\" + name, Size = size, Extension = Path.GetExtension(name), Category = c, Meta = meta, CreatedUtc = mod ?? new DateTime(2024, 1, 1), ModifiedUtc = mod ?? new DateTime(2024, 1, 1) };

    [Fact]
    public void Video_prefers_resolution_and_bitrate_and_does_not_reward_a_shorter_cut()
    {
        var hd = Media(1, "a.mp4", FileCategory.Video, new FileMeta(1920, 1080, 60_000, "h264 1920x1080", "8000 kbps, 30 fps"));
        var sd = Media(2, "b.mp4", FileCategory.Video, new FileMeta(1280, 720, 60_000, "h264 1280x720", "3000 kbps, 30 fps"));
        var cut = Media(3, "c.mp4", FileCategory.Video, new FileMeta(1920, 1080, 20_000, "h264 1920x1080", "8000 kbps, 30 fps"));
        var a = QualityAssessor.Assess(new[] { sd, cut, hd });
        Assert.Equal(1, a.Recommendation.KeepFileId);
        Assert.Contains(a.Recommendation.Reasons, r => r.StartsWith("Higher resolution") || r.StartsWith("Longer") || r.StartsWith("Higher bitrate"));
        Assert.Contains(a.Recommendation.Others.Single(o => o.FileId == 3).Reasons, r => r.StartsWith("Shorter"));
    }

    [Fact]
    public void Audio_lossless_beats_lossy_and_documents_prefer_more_text()
    {
        var mp3 = Media(1, "s.mp3", FileCategory.Audio, new FileMeta(DurationMs: 200_000, Format: "mp3 192 kbps", Info: "Artist - Song"));
        var flac = Media(2, "s.flac", FileCategory.Audio, new FileMeta(DurationMs: 200_000, Format: "flac", Info: "Artist - Song"));
        Assert.Equal(2, QualityAssessor.Assess(new[] { mp3, flac }).Recommendation.KeepFileId);

        var full = Media(3, "d.docx", FileCategory.Document, new FileMeta(Format: "Word", Info: "5,200 words, 12 pages"), mod: new DateTime(2024, 3, 1));
        var part = Media(4, "d2.docx", FileCategory.Document, new FileMeta(Format: "Word", Info: "3,100 words, 7 pages"), mod: new DateTime(2024, 4, 1));
        var a = QualityAssessor.Assess(new[] { part, full });
        Assert.Equal(3, a.Recommendation.KeepFileId);                                       // longer text beats the newer, shorter edition
        Assert.Contains(a.Recommendation.Caveats, c => c.Contains("Documents are compared"));
    }
}
