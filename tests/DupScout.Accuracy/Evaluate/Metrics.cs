using System.Text.Json.Serialization;

namespace DupScout.Accuracy;

/// <summary>One file the search returned, with the haystack-relative path normalised to forward slashes.</summary>
public sealed record ObservedMatch(string RelPath, int Class, string Relation = "", string Method = "", double? Score = null, string AbsPath = "");

/// <summary>What a search over one haystack produced (the service result flattened for scoring).</summary>
public sealed class SearchObservation
{
    public List<ObservedMatch> Matches { get; set; } = new();
    public TimeSpan Duration { get; set; }
    public long FilesExamined { get; set; }
    public long DeeplyAnalyzed { get; set; }
    public long PeakWorkingSetBytes { get; set; }
    public List<string> Warnings { get; set; } = new();
    public string? Error { get; set; }
}

/// <summary>Counters with derived precision/recall/F1. All ratios are NaN when undefined (never silently 0 or 1).</summary>
public sealed class Tally
{
    public long Tp { get; set; }
    public long Fp { get; set; }
    public long Fn { get; set; }
    public long Tn { get; set; }
    [JsonIgnore] public double Precision => Tp + Fp == 0 ? double.NaN : (double)Tp / (Tp + Fp);
    [JsonIgnore] public double Recall => Tp + Fn == 0 ? double.NaN : (double)Tp / (Tp + Fn);
    [JsonIgnore] public double F1 => double.IsNaN(Precision) || double.IsNaN(Recall) || Precision + Recall == 0 ? double.NaN : 2 * Precision * Recall / (Precision + Recall);
    public static double Ratio(long num, long den) => den == 0 ? double.NaN : (double)num / den;
}

/// <summary>Metrics of one (category, transform) cell, or of a whole category when Transform == "*".</summary>
public sealed class CellMetrics
{
    public string Category { get; set; } = "";
    public string Transform { get; set; } = "";
    public long Cases { get; set; }                 // expected items
    public long ExpectedMissCases { get; set; }     // of which labelled unsupported-expected-miss
    public Tally Strict { get; set; } = new();      // assertion = class 1-3
    public Tally Loose { get; set; } = new();       // assertion = class 1-5
    public long ClassCorrect { get; set; }          // found with class <= expectedMinClass
    public long Found { get; set; }                 // found with any class
    public long LevelHits { get; set; }             // see SupportRules.LevelHit
    public int Level { get; set; } = 3;             // assertion level L = max(3, weakest class any case allows)
    public double LevelPrecision { get; set; } = double.NaN;
    public double LevelRecall { get; set; } = double.NaN;
    public long ExactExpected { get; set; }         // cases that must come back ExactBinary
    public long ExactCorrect { get; set; }
    public string SupportLevel { get; set; } = "Untested";
    public Dictionary<string, long> SupportLabels { get; set; } = new();
}

public sealed class FalsePositive
{
    public string ReferenceId { get; set; } = "";
    public string ReferencePath { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string RelPath { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Class { get; set; }
    public string Relation { get; set; } = "";
    public string Method { get; set; } = "";
    public double? Score { get; set; }
}

public sealed class FalseNegative
{
    public string ReferenceId { get; set; } = "";
    public string ReferencePath { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string RelPath { get; set; } = "";
    public string Transform { get; set; } = "";
    public string Support { get; set; } = "";
    public int? ObservedClass { get; set; }   // null = not returned at all; set = returned but class too weak for the strict level
}

public sealed class ExactViolation
{
    public string ReferenceId { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string Detail { get; set; } = "";
}

public sealed class ReferenceRow
{
    public string ReferenceId { get; set; } = "";
    public string Category { get; set; } = "";
    public string Haystack { get; set; } = "";
    public int Expected { get; set; }
    public int Negatives { get; set; }
    public int Returned { get; set; }
    public int StrictTp { get; set; }
    public int StrictFp { get; set; }
    public int LooseFp { get; set; }
    public double Seconds { get; set; }
    public long FilesExamined { get; set; }
    public string? Error { get; set; }
}

/// <summary>Result of scoring one reference (merged into <see cref="AccuracyAggregate"/>).</summary>
public sealed class ReferenceScore
{
    public ReferenceRow Row { get; set; } = new();
    public List<(ExpectedItem Item, int? Observed)> ExpectedOutcomes { get; } = new();
    public List<(NegativeItem Item, int Observed, ObservedMatch Match)> NegativeReturns { get; } = new();
    public int NegativeTotal { get; set; }
    public Dictionary<string, int> NegativeTotalByKind { get; } = new();
    public List<ExactViolation> Violations { get; } = new();
    public List<ObservedMatch> Unknown { get; } = new();   // returned files that are in neither list (treated as negatives, kind "unknown")
}

public static class SupportRules
{
    public const double FullRecall = 0.95, FullPrecision = 0.99, BestEffortRecall = 0.5;
    public const int FullMinCases = 10;

    /// <summary>Assertion level of a cell: 3 unless some case tolerates a weaker class (4/5/any), then that class.</summary>
    public static int Level(IEnumerable<int> maxClasses) => Math.Max(3, maxClasses.DefaultIfEmpty(3).Max());

    /// <summary>A case counts as found for support purposes when it came back with class &lt;= max(3, its own weakest acceptable class).</summary>
    public static bool LevelHit(int? observed, int maxClass) => observed is int o && o <= Math.Max(3, maxClass);

    /// <summary>
    /// Computed support level. Untested without data; Fully needs recall &gt;= 0.95, precision &gt;= 0.99 on &gt;= 10 cases;
    /// Best effort recall &gt;= 0.5; otherwise Unsupported. Cells whose every case is labelled expected-miss are reported as
    /// Unsupported (expected miss) when they indeed miss, and as "Best effort (better than expected)" if they unexpectedly work.
    /// </summary>
    public static string Classify(long cases, long expectedMissCases, double recall, double precision, int level)
    {
        if (cases == 0 || double.IsNaN(recall)) return "Untested";
        bool allMiss = expectedMissCases == cases;
        string suffix = level > 3 ? $" (class <= {level})" : "";
        if (recall >= FullRecall && (double.IsNaN(precision) || precision >= FullPrecision) && cases >= FullMinCases && !allMiss)
            return "Fully supported" + suffix;
        if (recall >= BestEffortRecall)
            return allMiss ? "Best effort (better than expected)" + suffix : "Best effort" + suffix;
        return allMiss ? "Unsupported (expected miss)" : "Unsupported";
    }
}

/// <summary>Merges per-reference scores into per-category / per-transform metrics, confusion tables and worst-offender lists.</summary>
public sealed class AccuracyAggregate
{
    public sealed class CategoryAcc
    {
        public long NegTotal;
        public long[] NegReturnedByClass = new long[6];                 // index 1..5
        public Dictionary<string, long> NegTotalByKind = new();
        public Dictionary<string, long[]> NegReturnedByKind = new();
        public Dictionary<string, TransformAcc> Transforms = new();
        public long References, Errors;
        public double Seconds; public long FilesExamined; public long PeakWs;
    }
    public sealed class TransformAcc
    {
        public long Cases, ExpectedMiss, Found, ClassCorrect, LevelHits, StrictHits, LooseHits, ExactExpected, ExactCorrect;
        public int MaxClass = 3;
        public Dictionary<string, long> Labels = new();
    }

    public Dictionary<string, CategoryAcc> Categories { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Confusion rows: key = ground-truth role ("expected: class 1", "expected: class <= 2", ..., "negative"), value = counts by observed class (index 0 = not returned).</summary>
    public SortedDictionary<string, long[]> Confusion { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, SortedDictionary<string, long[]>> ConfusionByCategory { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<FalsePositive> FalsePositives { get; } = new();
    public List<FalseNegative> FalseNegatives { get; } = new();
    public List<ExactViolation> Violations { get; } = new();
    public List<ReferenceRow> Rows { get; } = new();
    public int MaxListed { get; set; } = 400;

    public static string RoleKey(ExpectedItem e) => e.ExpectedMinClass == "any" ? "expected: any class" : $"expected: class <= {e.MaxClass}";

    public void Add(ReferenceScore s, string referencePath, Func<string, string> absPath)
    {
        var cat = s.Row.Category;
        if (!Categories.TryGetValue(cat, out var c)) Categories[cat] = c = new CategoryAcc();
        if (!ConfusionByCategory.TryGetValue(cat, out var confCat)) ConfusionByCategory[cat] = confCat = new(StringComparer.Ordinal);
        Rows.Add(s.Row);
        c.References++;
        if (s.Row.Error != null) c.Errors++;
        c.Seconds += s.Row.Seconds; c.FilesExamined += s.Row.FilesExamined;

        foreach (var (item, obs) in s.ExpectedOutcomes)
        {
            if (!c.Transforms.TryGetValue(item.Transform, out var t)) c.Transforms[item.Transform] = t = new TransformAcc();
            t.Cases++;
            if (item.Support == Support.ExpectedMiss) t.ExpectedMiss++;
            t.Labels[item.Support] = t.Labels.GetValueOrDefault(item.Support) + 1;
            t.MaxClass = Math.Max(t.MaxClass, item.MaxClass);
            if (obs != null) { t.Found++; if (obs <= 3) t.StrictHits++; if (obs <= 5) t.LooseHits++; if (obs <= item.MaxClass) t.ClassCorrect++; }
            if (SupportRules.LevelHit(obs, item.MaxClass)) t.LevelHits++;
            if (item.MaxClass == 1) { t.ExactExpected++; if (obs == 1) t.ExactCorrect++; }
            var row = (Confusion.TryGetValue(RoleKey(item), out var r1) ? r1 : Confusion[RoleKey(item)] = new long[6]);
            var rowC = (confCat.TryGetValue(RoleKey(item), out var r2) ? r2 : confCat[RoleKey(item)] = new long[6]);
            row[obs ?? 0]++; rowC[obs ?? 0]++;
            if (obs == null || obs > Math.Max(3, item.MaxClass))
                if (FalseNegatives.Count < 100000)
                    FalseNegatives.Add(new FalseNegative { ReferenceId = s.Row.ReferenceId, ReferencePath = referencePath, RelPath = item.RelPath, FilePath = absPath(item.RelPath), Transform = item.Transform, Support = item.Support, ObservedClass = obs });
        }

        c.NegTotal += s.NegativeTotal;
        foreach (var (k, v) in s.NegativeTotalByKind) c.NegTotalByKind[k] = c.NegTotalByKind.GetValueOrDefault(k) + v;
        var negRow = (Confusion.TryGetValue("negative", out var n1) ? n1 : Confusion["negative"] = new long[6]);
        var negRowC = (confCat.TryGetValue("negative", out var n2) ? n2 : confCat["negative"] = new long[6]);
        long returned = 0;
        foreach (var (item, obs, m) in s.NegativeReturns)
        {
            returned++;
            c.NegReturnedByClass[obs]++;
            if (!c.NegReturnedByKind.TryGetValue(item.Kind, out var arr)) c.NegReturnedByKind[item.Kind] = arr = new long[6];
            arr[obs]++;
            negRow[obs]++; negRowC[obs]++;
            if (FalsePositives.Count < 100000)
                FalsePositives.Add(new FalsePositive { ReferenceId = s.Row.ReferenceId, ReferencePath = referencePath, RelPath = item.RelPath, FilePath = absPath(item.RelPath), Kind = item.Kind, Class = obs, Relation = m.Relation, Method = m.Method, Score = m.Score });
        }
        foreach (var m in s.Unknown)   // not in manifest: counted as negative of kind "unknown"
        {
            c.NegTotal++; c.NegTotalByKind["unknown"] = c.NegTotalByKind.GetValueOrDefault("unknown") + 1;
            c.NegReturnedByClass[m.Class]++;
            if (!c.NegReturnedByKind.TryGetValue("unknown", out var arr)) c.NegReturnedByKind["unknown"] = arr = new long[6];
            arr[m.Class]++; negRow[m.Class]++; negRowC[m.Class]++;
            FalsePositives.Add(new FalsePositive { ReferenceId = s.Row.ReferenceId, ReferencePath = referencePath, RelPath = m.RelPath, FilePath = m.AbsPath, Kind = "unknown", Class = m.Class, Relation = m.Relation, Method = m.Method, Score = m.Score });
        }
        long notReturned = s.NegativeTotal - s.NegativeReturns.Count;
        negRow[0] += notReturned; negRowC[0] += notReturned;
        Violations.AddRange(s.Violations);
    }

    /// <summary>Negatives returned with class &lt;= <paramref name="maxClass"/> in a category.</summary>
    public long NegReturned(string category, int maxClass)
    {
        if (!Categories.TryGetValue(category, out var c)) return 0;
        long n = 0; for (int k = 1; k <= Math.Min(5, maxClass); k++) n += c.NegReturnedByClass[k]; return n;
    }

    public CellMetrics Cell(string category, string transform)
    {
        var c = Categories[category];
        if (transform == "*") return CategoryCell(category);
        var t = c.Transforms[transform];
        return MakeCell(category, transform, c, t.Cases, t.ExpectedMiss, t.StrictHits, t.LooseHits, t.Found, t.ClassCorrect, t.LevelHits, t.MaxClass, t.ExactExpected, t.ExactCorrect, t.Labels);
    }

    private CellMetrics CategoryCell(string category)
    {
        var c = Categories[category];
        var agg = new TransformAcc();
        foreach (var t in c.Transforms.Values)
        {
            agg.Cases += t.Cases; agg.ExpectedMiss += t.ExpectedMiss; agg.Found += t.Found; agg.ClassCorrect += t.ClassCorrect; agg.LevelHits += t.LevelHits;
            agg.StrictHits += t.StrictHits; agg.LooseHits += t.LooseHits; agg.ExactExpected += t.ExactExpected; agg.ExactCorrect += t.ExactCorrect; agg.MaxClass = Math.Max(agg.MaxClass, t.MaxClass);
            foreach (var (k, v) in t.Labels) agg.Labels[k] = agg.Labels.GetValueOrDefault(k) + v;
        }
        return MakeCell(category, "*", c, agg.Cases, agg.ExpectedMiss, agg.StrictHits, agg.LooseHits, agg.Found, agg.ClassCorrect, agg.LevelHits, agg.MaxClass, agg.ExactExpected, agg.ExactCorrect, agg.Labels);
    }

    /// <summary>Metrics of a category excluding every case labelled unsupported-expected-miss (the "what we promise" view).</summary>
    public CellMetrics CategoryCellExcludingExpectedMiss(string category)
    {
        var c = Categories[category];
        var agg = new TransformAcc();
        foreach (var t in c.Transforms.Values)
        {
            // expected-miss labels are per case; transforms are label-homogeneous by construction, but handle mixed by proportion-free rule: skip transforms that are all expected-miss
            if (t.ExpectedMiss == t.Cases) continue;
            agg.Cases += t.Cases; agg.Found += t.Found; agg.ClassCorrect += t.ClassCorrect; agg.LevelHits += t.LevelHits;
            agg.StrictHits += t.StrictHits; agg.LooseHits += t.LooseHits; agg.ExactExpected += t.ExactExpected; agg.ExactCorrect += t.ExactCorrect; agg.MaxClass = Math.Max(agg.MaxClass, t.MaxClass);
        }
        return MakeCell(category, "* (excl. expected-miss)", c, agg.Cases, 0, agg.StrictHits, agg.LooseHits, agg.Found, agg.ClassCorrect, agg.LevelHits, agg.MaxClass, agg.ExactExpected, agg.ExactCorrect, agg.Labels);
    }

    private CellMetrics MakeCell(string category, string transform, CategoryAcc c, long cases, long miss, long strictHits, long looseHits, long found, long classCorrect, long levelHits,
        int maxClass, long exactExp, long exactOk, Dictionary<string, long> labels)
    {
        long fpStrict = 0, fpLoose = 0, fpLevel = 0;
        for (int k = 1; k <= 5; k++) { if (k <= 3) fpStrict += c.NegReturnedByClass[k]; fpLoose += c.NegReturnedByClass[k]; if (k <= Math.Max(3, maxClass)) fpLevel += c.NegReturnedByClass[k]; }
        long level = Math.Max(3, maxClass);
        var cell = new CellMetrics
        {
            Category = category, Transform = transform, Cases = cases, ExpectedMissCases = miss,
            Strict = new Tally { Tp = strictHits, Fn = cases - strictHits, Fp = fpStrict, Tn = c.NegTotal - fpStrict },
            Loose = new Tally { Tp = looseHits, Fn = cases - looseHits, Fp = fpLoose, Tn = c.NegTotal - fpLoose },
            ClassCorrect = classCorrect, Found = found, LevelHits = levelHits, Level = (int)level,
            ExactExpected = exactExp, ExactCorrect = exactOk, SupportLabels = new Dictionary<string, long>(labels),
        };
        cell.LevelRecall = Tally.Ratio(levelHits, cases);
        cell.LevelPrecision = levelHits + fpLevel == 0 ? double.NaN : (double)levelHits / (levelHits + fpLevel);
        cell.SupportLevel = SupportRules.Classify(cases, miss, cell.LevelRecall, cell.LevelPrecision, cell.Level);
        return cell;
    }

    public IEnumerable<CellMetrics> AllCells()
    {
        foreach (var cat in Categories.Keys.OrderBy(x => x))
        {
            yield return CategoryCell(cat);
            foreach (var tr in Categories[cat].Transforms.Keys.OrderBy(x => x)) yield return Cell(cat, tr);
        }
    }
}

/// <summary>Pure scoring of one search observation against a manifest.</summary>
public static class Scorer
{
    public static ReferenceScore Score(ReferenceManifest m, SearchObservation obs)
    {
        var s = new ReferenceScore();
        var expected = new Dictionary<string, ExpectedItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in m.Expected) expected[DataRoot.Norm(e.RelPath)] = e;
        var negatives = new Dictionary<string, NegativeItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in m.Negatives) negatives[DataRoot.Norm(n.RelPath)] = n;

        // one result per path: the strongest class wins (a file cannot be returned twice)
        var best = new Dictionary<string, ObservedMatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in obs.Matches)
        {
            var key = DataRoot.Norm(o.RelPath);
            if (!best.TryGetValue(key, out var prev) || o.Class < prev.Class) best[key] = o;
        }

        s.NegativeTotal = negatives.Count;
        foreach (var n in negatives.Values) s.NegativeTotalByKind[n.Kind] = s.NegativeTotalByKind.GetValueOrDefault(n.Kind) + 1;

        int strictTp = 0;
        foreach (var (rel, e) in expected)
        {
            int? o = best.TryGetValue(rel, out var m1) ? Math.Clamp(m1.Class, 1, 5) : null;
            s.ExpectedOutcomes.Add((e, o));
            if (o != null && o <= 3) strictTp++;
            if (o == 1 && e.MaxClass != 1)
                s.Violations.Add(new ExactViolation { ReferenceId = m.ReferenceId, FilePath = m1!.AbsPath.Length > 0 ? m1.AbsPath : rel, Detail = $"expected transform '{e.Transform}' (not byte-identical) returned as ExactBinary" });
        }
        int strictFp = 0, looseFp = 0;
        foreach (var (rel, o) in best)
        {
            if (expected.ContainsKey(rel)) continue;
            int cls = Math.Clamp(o.Class, 1, 5);
            if (negatives.TryGetValue(rel, out var neg))
            {
                s.NegativeReturns.Add((neg, cls, o));
                if (cls <= 3) strictFp++;
                looseFp++;
                if (cls == 1) s.Violations.Add(new ExactViolation { ReferenceId = m.ReferenceId, FilePath = o.AbsPath.Length > 0 ? o.AbsPath : rel, Detail = $"negative ({neg.Kind}) returned as ExactBinary" });
            }
            else
            {
                s.Unknown.Add(o with { Class = cls });
                if (cls <= 3) strictFp++;
                looseFp++;
                if (cls == 1) s.Violations.Add(new ExactViolation { ReferenceId = m.ReferenceId, FilePath = o.AbsPath.Length > 0 ? o.AbsPath : rel, Detail = "file not in manifest returned as ExactBinary" });
            }
        }
        s.Row = new ReferenceRow
        {
            ReferenceId = m.ReferenceId, Category = m.Category, Haystack = m.Haystack, Expected = m.Expected.Count, Negatives = m.Negatives.Count,
            Returned = best.Count, StrictTp = strictTp, StrictFp = strictFp, LooseFp = looseFp,
            Seconds = obs.Duration.TotalSeconds, FilesExamined = obs.FilesExamined, Error = obs.Error,
        };
        return s;
    }
}
