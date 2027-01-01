using DupScout.Accuracy;
using DupScout.Core.Models;
using DupScout.Core.Search;

namespace DupScout.Tests.AccuracyHarness;

public sealed class HarnessTemp : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dupscout-acc-" + Guid.NewGuid().ToString("N"));
    public HarnessTemp() { Directory.CreateDirectory(Path); }
    public string Combine(params string[] p) => System.IO.Path.Combine(new[] { Path }.Concat(p).ToArray());
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public class MetricsTests
{
    static ReferenceManifest Manifest() => new()
    {
        ReferenceId = "r1", ReferencePath = @"C:\ref.png", Category = "images", Haystack = "images",
        Expected =
        {
            new ExpectedItem { RelPath = "a/e1.jpg", Transform = "jpeg-q90", ExpectedMinClass = "2", Support = Support.Fully },
            new ExpectedItem { RelPath = "a/e2.jpg", Transform = "jpeg-q90", ExpectedMinClass = "2", Support = Support.Fully },
            new ExpectedItem { RelPath = "b/e3.png", Transform = "crop-center-80", ExpectedMinClass = "4", Support = Support.BestEffort },
        },
        Negatives =
        {
            new NegativeItem { RelPath = "n1.png", Kind = NegKind.Unrelated },
            new NegativeItem { RelPath = "n2.png", Kind = NegKind.SameSubject },
            new NegativeItem { RelPath = "n3.png", Kind = NegKind.Unrelated },
            new NegativeItem { RelPath = "n4.png", Kind = NegKind.SameSubject },
        },
    };

    static SearchObservation Obs(params (string rel, int cls)[] m) => new() { Matches = m.Select(x => new ObservedMatch(x.rel, x.cls, "rel", "meth", 0.9, @"C:\h\" + x.rel)).ToList() };

    static AccuracyAggregate Aggregate(ReferenceManifest m, SearchObservation o)
    {
        var s = Scorer.Score(m, o);
        var a = new AccuracyAggregate();
        a.Add(s, m.ReferencePath, rel => @"C:\h\" + rel);
        return a;
    }

    [Fact]
    public void StrictAndLooseCounts_AreComputedFromClassThresholds()
    {
        // e1 -> class 2 (strict hit), e2 missed, e3 -> class 4 (loose only); n1 class 5, n2 class 2, unknown file class 3
        var a = Aggregate(Manifest(), Obs(("a/e1.jpg", 2), ("b/e3.png", 4), ("n1.png", 5), ("n2.png", 2), ("zz/unknown.bin", 3)));
        var c = a.Cell("images", "*");
        Assert.Equal(3, c.Cases);
        Assert.Equal((1, 2, 2, 3), (c.Strict.Tp, c.Strict.Fn, c.Strict.Fp, c.Strict.Tn));     // negatives judged: 4 + 1 unknown = 5
        Assert.Equal((2, 1, 3, 2), (c.Loose.Tp, c.Loose.Fn, c.Loose.Fp, c.Loose.Tn));
        Assert.Equal(1.0 / 3, c.Strict.Precision, 6);
        Assert.Equal(1.0 / 3, c.Strict.Recall, 6);
        Assert.Equal(1.0 / 3, c.Strict.F1, 6);
        Assert.Equal(2.0 / 5, c.Loose.Precision, 6);
        Assert.Equal(2.0 / 3, c.Loose.Recall, 6);
        Assert.Equal(2 * (2.0 / 5) * (2.0 / 3) / (2.0 / 5 + 2.0 / 3), c.Loose.F1, 6);
    }

    [Fact]
    public void PerTransform_UsesCategoryNegatives_AndLevelRules()
    {
        var a = Aggregate(Manifest(), Obs(("a/e1.jpg", 2), ("b/e3.png", 4), ("n1.png", 5), ("n2.png", 2), ("zz/unknown.bin", 3)));
        var jpeg = a.Cell("images", "jpeg-q90");
        Assert.Equal(2, jpeg.Cases);
        Assert.Equal(3, jpeg.Level);
        Assert.Equal(0.5, jpeg.LevelRecall, 6);
        Assert.Equal(1.0 / 3, jpeg.LevelPrecision, 6);    // 1 hit, 2 negatives returned at class <= 3
        var crop = a.Cell("images", "crop-center-80");
        Assert.Equal(4, crop.Level);                       // weakest acceptable class 4 raises the assertion level
        Assert.Equal(1.0, crop.LevelRecall, 6);            // class 4 counts as found for a transform that allows class 4
        Assert.Equal(0, crop.Strict.Tp);
        Assert.Equal(1, crop.Loose.Tp);
        Assert.Equal(1, crop.ClassCorrect);
    }

    [Fact]
    public void ClassCorrectness_And_ExactViolations()
    {
        var m = Manifest();
        m.Expected.Add(new ExpectedItem { RelPath = "copy.png", Transform = "exact-copy", ExpectedMinClass = "1" });
        // exact copy returned as class 2 (not exact), a re-encode and a negative wrongly returned as ExactBinary
        var s = Scorer.Score(m, Obs(("copy.png", 2), ("a/e1.jpg", 1), ("n3.png", 1)));
        Assert.Equal(2, s.Violations.Count);
        Assert.Contains(s.Violations, v => v.Detail.Contains("jpeg-q90"));
        Assert.Contains(s.Violations, v => v.Detail.Contains("negative"));
        var a = new AccuracyAggregate(); a.Add(s, m.ReferencePath, r => r);
        var exact = a.Cell("images", "exact-copy");
        Assert.Equal(1, exact.ExactExpected);
        Assert.Equal(0, exact.ExactCorrect);
        Assert.Equal(1, exact.Found);
        Assert.Equal(0, exact.ClassCorrect);               // class 2 is weaker than the required 1
    }

    [Fact]
    public void Confusion_CountsRolesAgainstObservedClass()
    {
        var a = Aggregate(Manifest(), Obs(("a/e1.jpg", 2), ("n1.png", 5), ("n2.png", 2)));
        Assert.Equal(1, a.Confusion["expected: class <= 2"][0]);     // e2 not returned
        Assert.Equal(1, a.Confusion["expected: class <= 2"][2]);     // e1 returned as 2
        Assert.Equal(1, a.Confusion["expected: class <= 4"][0]);     // e3 missed
        Assert.Equal(2, a.Confusion["negative"][0]);                 // n3, n4 not returned
        Assert.Equal(1, a.Confusion["negative"][2]);
        Assert.Equal(1, a.Confusion["negative"][5]);
    }

    [Fact]
    public void DuplicateReturns_KeepStrongestClass()
    {
        var s = Scorer.Score(Manifest(), Obs(("a/e1.jpg", 5), ("a/e1.jpg", 2), ("A/E1.JPG", 3)));
        Assert.Equal(2, s.ExpectedOutcomes.First(e => e.Item.RelPath == "a/e1.jpg").Observed);
        Assert.Equal(1, s.Row.Returned);
    }

    [Theory]
    [InlineData(10, 0, 0.96, 0.995, 3, "Fully supported")]
    [InlineData(9, 0, 0.96, 0.995, 3, "Best effort")]               // fewer than 10 cases never earns "fully"
    [InlineData(10, 0, 0.95, 0.98, 3, "Best effort")]               // precision below 0.99
    [InlineData(10, 0, 0.949, 1.0, 3, "Best effort")]
    [InlineData(10, 0, 0.5, 1.0, 3, "Best effort")]
    [InlineData(10, 0, 0.49, 1.0, 3, "Unsupported")]
    [InlineData(0, 0, double.NaN, double.NaN, 3, "Untested")]
    [InlineData(10, 10, 0.0, 1.0, 3, "Unsupported (expected miss)")]
    [InlineData(10, 10, 0.9, 1.0, 3, "Best effort (better than expected)")]
    [InlineData(20, 0, 1.0, 1.0, 4, "Fully supported (class <= 4)")]
    public void SupportLevel_FollowsTheRules(long cases, long miss, double recall, double precision, int level, string expected) =>
        Assert.Equal(expected, SupportRules.Classify(cases, miss, recall, precision, level));

    [Fact]
    public void Level_IsAtLeastThree_And_LevelHitUsesTheWeakestAcceptableClass()
    {
        Assert.Equal(3, SupportRules.Level(new[] { 1, 2 }));
        Assert.Equal(5, SupportRules.Level(new[] { 2, 5 }));
        Assert.True(SupportRules.LevelHit(3, 2));
        Assert.False(SupportRules.LevelHit(4, 2));
        Assert.True(SupportRules.LevelHit(4, 4));
        Assert.False(SupportRules.LevelHit(null, 5));
    }

    [Fact]
    public void Undefined_Ratios_AreNaN_NotZero()
    {
        var t = new Tally();
        Assert.True(double.IsNaN(t.Precision)); Assert.True(double.IsNaN(t.Recall)); Assert.True(double.IsNaN(t.F1));
        t.Tp = 0; t.Fn = 3; Assert.Equal(0.0, t.Recall);
    }

    [Fact]
    public void ExpectedMiss_CasesAreCounted_AndExcludableInTheSecondView()
    {
        var m = Manifest();
        m.Expected.Add(new ExpectedItem { RelPath = "rot5.png", Transform = "rotate-5deg", ExpectedMinClass = "any", Support = Support.ExpectedMiss });
        var a = Aggregate(m, Obs(("a/e1.jpg", 2), ("a/e2.jpg", 2), ("b/e3.png", 4)));
        Assert.Equal(4, a.Cell("images", "*").Cases);
        Assert.Equal(2, a.Cell("images", "*").Strict.Tp);
        Assert.Equal(3, a.Cell("images", "*").Loose.Tp);
        var promised = a.CategoryCellExcludingExpectedMiss("images");
        Assert.Equal(3, promised.Cases);
        Assert.Equal(1.0, promised.LevelRecall, 6);
        Assert.Equal("Unsupported (expected miss)", a.Cell("images", "rotate-5deg").SupportLevel);
    }

    [Fact]
    public void Aggregate_SumsAcrossReferences()
    {
        var a = new AccuracyAggregate();
        for (int i = 0; i < 3; i++)
        {
            var m = Manifest(); m.ReferenceId = "r" + i;
            a.Add(Scorer.Score(m, Obs(("a/e1.jpg", 2), ("a/e2.jpg", 2))), m.ReferencePath, r => r);
        }
        var c = a.Cell("images", "jpeg-q90");
        Assert.Equal(6, c.Cases); Assert.Equal(6, c.Strict.Tp);
        Assert.Equal(12, a.Categories["images"].NegTotal);
        Assert.Equal(3, a.Rows.Count);
    }
}
