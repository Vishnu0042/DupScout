using DupScout.App.RefSearch.Logic;
using DupScout.Core.Models;
using DupScout.Core.Search;

namespace DupScout.Tests.Search;

/// <summary>"Why was this matched?" wording: measured evidence (identical bytes) versus estimates; a score is never called a probability or proof.</summary>
public class RefSearchWhyTests
{
    private static RefMatch M(MatchClass c, double? score = null, string rel = "Resized", string method = "pHash+dHash") =>
        new(new FileRecord { Path = @"C:\x\a.jpg", Size = 100, Extension = ".jpg", Category = FileCategory.Image }, c, rel, method, score, "closeness of image hashes", "Analysed");

    [Fact]
    public void Only_byte_identical_files_are_called_measured()
    {
        var w = RefSearchText.Why(M(MatchClass.ExactBinary, null, "Identical bytes", "SHA-256"));
        Assert.Equal(RefSearchText.EvidenceKind.Measured, w.Kind);
        Assert.StartsWith("Measured", w.Headline);
        Assert.Contains("SHA-256", w.Detail);
        foreach (var c in new[] { MatchClass.ContentEquivalent, MatchClass.HighlySimilar, MatchClass.PartialContent })
        {
            var e = RefSearchText.Why(M(c, 0.93));
            Assert.Equal(RefSearchText.EvidenceKind.Estimate, e.Kind);
            Assert.StartsWith("Estimate", e.Headline);
            Assert.DoesNotContain("Measured", e.Headline);
        }
        var weak = RefSearchText.Why(M(MatchClass.NeedsVerification, 0.7));
        Assert.Equal(RefSearchText.EvidenceKind.Weak, weak.Kind);
        Assert.Contains("check", weak.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_score_is_shown_as_closeness_never_as_probability_confidence_or_proof()
    {
        var w = RefSearchText.Why(M(MatchClass.HighlySimilar, 0.94));
        Assert.Contains("94%", w.Detail);
        Assert.Contains("not proof", w.Detail);
        Assert.Contains("pHash+dHash", w.Detail);          // the method is named
        foreach (var c in new[] { MatchClass.ExactBinary, MatchClass.ContentEquivalent, MatchClass.HighlySimilar, MatchClass.PartialContent, MatchClass.NeedsVerification })
        {
            var all = RefSearchText.Why(M(c, 0.9)).Detail + RefSearchText.Why(M(c, 0.9)).Headline + RefSearchText.GroupBlurb(c) + RefSearchText.GroupTitle(c);
            Assert.DoesNotContain("confidence", all, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("probab", all, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("guarantee", all, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("certain", all, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Without_a_score_no_closeness_sentence_is_invented()
    {
        var w = RefSearchText.Why(M(MatchClass.ContentEquivalent, null));
        Assert.DoesNotContain("Closeness measured", w.Detail);
    }

    [Fact]
    public void Every_class_has_a_friendly_group_title_and_an_honest_blurb()
    {
        foreach (var c in RefMatchOrdering.AllClasses)
        {
            Assert.False(string.IsNullOrWhiteSpace(RefSearchText.GroupTitle(c)));
            Assert.False(string.IsNullOrWhiteSpace(RefSearchText.GroupBlurb(c)));
        }
        Assert.Contains("Verified", RefSearchText.GroupBlurb(MatchClass.ExactBinary));
        Assert.Contains("estimate", RefSearchText.GroupBlurb(MatchClass.HighlySimilar), StringComparison.OrdinalIgnoreCase);
    }
}
