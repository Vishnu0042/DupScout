using System.IO.Compression;
using DupScout.Core.Analysis.Archives;
using DupScout.Core.Search;
using DupScout.Core.Models;

namespace DupScout.Tests.Search;

/// <summary>Behaviour added by the accuracy calibration (docs/ACCURACY.md): trim class by kept fraction, document cut, archive data verification.</summary>
public class CalibrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-cal-" + Guid.NewGuid().ToString("N"));
    public CalibrationTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static SimilarPair Pair(string rel, double score) => new(1, 2, score, rel, "t");

    [Theory]
    [InlineData("audio", "Trimmed", 0.90, MatchClass.HighlySimilar)]
    [InlineData("audio", "Trimmed", 0.50, MatchClass.PartialContent)]
    [InlineData("video", "Trimmed", 0.85, MatchClass.HighlySimilar)]
    [InlineData("video", "Trimmed/edited", 0.30, MatchClass.PartialContent)]
    public void Trim_class_depends_on_how_much_is_kept(string kind, string rel, double kept, MatchClass expected)
        => Assert.Equal(expected, MatchClassifier.Classify(kind, Pair(rel, 0.9), kept).Class);

    [Fact]
    public void Trim_without_known_durations_stays_partial()
        => Assert.Equal(MatchClass.PartialContent, MatchClassifier.Classify("audio", Pair("Trimmed", 0.9)).Class);

    [Theory]
    [InlineData(0.75, MatchClass.HighlySimilar)]
    [InlineData(0.69, MatchClass.NeedsVerification)]
    public void Document_similar_text_cut(double score, MatchClass expected)
        => Assert.Equal(expected, MatchClassifier.Classify("document", Pair("Similar text", score)).Class);

    [Fact]
    public void Production_defaults_use_the_calibrated_thresholds()
    {
        Assert.Equal(0.70, new ReferenceSearchOptions().Similarity.DocumentMinSimilarity);   // reference search (what the UI "Recommended" and the accuracy harness use)
        Assert.Equal(0.80, new SimilaritySettings().DocumentMinSimilarity);                  // library scans unchanged
        Assert.Equal(0.80, MatchClassifier.TrimHighlySimilarMinKept);
        Assert.Equal(0.70, MatchClassifier.DocSimilarMinScore);
    }

    private string MakeZip(string name, byte[] content)
    {
        var p = Path.Combine(_dir, name);
        using (var z = ZipFile.Open(p, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("a.bin", CompressionLevel.NoCompression);
            using var s = e.Open(); s.Write(content);
        }
        return p;
    }

    [Fact]
    public void Intact_zip_verifies_and_altered_data_does_not()
    {
        var data = new byte[5000]; new Random(7).NextBytes(data);
        var good = MakeZip("good.zip", data);
        Assert.True(ArchiveVerifier.VerifyMembers(good, default));

        var bad = Path.Combine(_dir, "bad.zip");
        var bytes = File.ReadAllBytes(good);
        int at = bytes.AsSpan().IndexOf(data.AsSpan(100, 16)) + 3;   // inside the stored member data
        bytes[at] ^= 0xFF;
        File.WriteAllBytes(bad, bytes);
        Assert.False(ArchiveVerifier.VerifyMembers(bad, default));
    }

    [Fact]
    public void Non_zip_formats_need_no_extra_verification()
    {
        var p = Path.Combine(_dir, "x.bin"); File.WriteAllBytes(p, new byte[100]);
        Assert.True(ArchiveVerifier.VerifyMembers(p, default));
    }
}
