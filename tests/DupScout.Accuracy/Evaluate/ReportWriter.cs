using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DupScout.Accuracy;

public static class ReportWriter
{
    static string P(double v) => double.IsNaN(v) ? "n/a" : (v * 100).ToString("F1", CultureInfo.InvariantCulture) + "%";
    static string F(double v) => double.IsNaN(v) ? "n/a" : v.ToString("F3", CultureInfo.InvariantCulture);

    public static (string json, string md) Write(EvaluationResult r, string reportDir, string? timestamp = null)
    {
        Directory.CreateDirectory(reportDir);
        timestamp ??= DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var jsonPath = Path.Combine(reportDir, $"accuracy-{timestamp}.json");
        var mdPath = Path.Combine(reportDir, $"accuracy-{timestamp}.md");
        File.WriteAllText(jsonPath, ToJson(r));
        File.WriteAllText(mdPath, ToMarkdown(r, docsReady: false));
        File.WriteAllText(Path.Combine(reportDir, "accuracy-latest-docs.md"), ToMarkdown(r, docsReady: true));
        return (jsonPath, mdPath);
    }

    public static string ToJson(EvaluationResult r)
    {
        var a = r.Aggregate;
        var obj = new
        {
            generatedUtc = r.StartedUtc, cpuOnly = r.CpuOnly, service = r.ServiceName, notes = r.Notes, codecs = r.CodecNotes, skipped = r.Skipped,
            categories = a.Categories.Keys.OrderBy(x => x).Select(cat => new
            {
                category = cat, references = a.Categories[cat].References, errors = a.Categories[cat].Errors, seconds = a.Categories[cat].Seconds,
                filesExamined = a.Categories[cat].FilesExamined, negatives = a.Categories[cat].NegTotal,
                negativesReturnedByClass = a.Categories[cat].NegReturnedByClass.Skip(1).ToArray(),
                negativesByKind = a.Categories[cat].NegTotalByKind,
                summary = a.Cell(cat, "*"), excludingExpectedMiss = a.CategoryCellExcludingExpectedMiss(cat),
                transforms = a.Categories[cat].Transforms.Keys.OrderBy(x => x).Select(t => a.Cell(cat, t)).ToList(),
                confusion = a.ConfusionByCategory.GetValueOrDefault(cat),
            }).ToList(),
            confusionAll = a.Confusion,
            references = a.Rows,
            exactViolations = a.Violations.Take(500).ToList(),
            worstFalsePositives = WorstFp(a).Take(200).ToList(),
            worstFalseNegatives = WorstFn(a).Take(200).ToList(),
        };
        return JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });
    }

    static IEnumerable<FalsePositive> WorstFp(AccuracyAggregate a) =>
        a.FalsePositives.OrderBy(x => x.Class).ThenByDescending(x => x.Score ?? 0).ThenBy(x => x.FilePath, StringComparer.Ordinal);
    static IEnumerable<FalseNegative> WorstFn(AccuracyAggregate a) =>
        a.FalseNegatives.OrderBy(x => x.Support == Support.ExpectedMiss ? 1 : x.Support == Support.BestEffort ? 0 : -1).ThenBy(x => x.ObservedClass == null ? 0 : 1).ThenBy(x => x.Transform).ThenBy(x => x.FilePath, StringComparer.Ordinal);

    public static string ToMarkdown(EvaluationResult r, bool docsReady)
    {
        var a = r.Aggregate; var sb = new StringBuilder();
        sb.AppendLine("# DupScout reference-search accuracy report");
        sb.AppendLine();
        sb.AppendLine($"Generated {r.StartedUtc:yyyy-MM-dd HH:mm} UTC, service `{r.ServiceName}`, mode ExactAndSimilar with default settings, {(r.CpuOnly ? "CPU only" : "GPU auto")}. Machine: {Environment.ProcessorCount} logical cores.");
        sb.AppendLine();
        sb.AppendLine("Definitions. **Strict** counts only classes 1-3 (ExactBinary, ContentEquivalent, HighlySimilar) as an assertion of duplicate / near-duplicate. **Loose** counts classes 1-5 (adds PartialContent and NeedsVerification). Per-transform precision uses all negatives of the category (false positives cannot be attributed to a transform). A case counts as *found for support purposes* when it came back with class <= max(3, its weakest acceptable class); *class-correct* means class <= its expectedMinClass. Support levels are computed from these numbers, never asserted: Fully supported = recall >= 0.95 and precision >= 0.99 on >= 10 cases; Best effort = recall >= 0.5; otherwise Unsupported; Untested = no data.");
        sb.AppendLine();

        sb.AppendLine("## Summary per category");
        sb.AppendLine();
        sb.AppendLine("| Category | Refs | Cases | Negatives | Strict P | Strict R | Strict F1 | Loose P | Loose R | Loose F1 | Strict FP | Loose FP | Exact copies as ExactBinary | Exact violations | Avg search s | Support (all cases) |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var cat in a.Categories.Keys.OrderBy(x => x))
        {
            var c = a.Cell(cat, "*"); var acc = a.Categories[cat];
            int viol = a.Violations.Count(v => a.Rows.Any(rw => rw.ReferenceId == v.ReferenceId && rw.Category == cat));
            sb.AppendLine($"| {cat} | {acc.References} | {c.Cases} | {acc.NegTotal} | {P(c.Strict.Precision)} | {P(c.Strict.Recall)} | {F(c.Strict.F1)} | {P(c.Loose.Precision)} | {P(c.Loose.Recall)} | {F(c.Loose.F1)} | {c.Strict.Fp} | {c.Loose.Fp} | {c.ExactCorrect}/{c.ExactExpected} | {viol} | {(acc.References > 0 ? acc.Seconds / acc.References : 0):F1} | {c.SupportLevel} |");
        }
        sb.AppendLine();
        sb.AppendLine("Excluding cases labelled `unsupported-expected-miss` (what the product promises):");
        sb.AppendLine();
        sb.AppendLine("| Category | Cases | Strict R | Loose R | Level recall | Level precision | Class-correct |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var cat in a.Categories.Keys.OrderBy(x => x))
        {
            var c = a.CategoryCellExcludingExpectedMiss(cat);
            sb.AppendLine($"| {cat} | {c.Cases} | {P(c.Strict.Recall)} | {P(c.Loose.Recall)} | {P(c.LevelRecall)} | {P(c.LevelPrecision)} | {P(Tally.Ratio(c.ClassCorrect, c.Cases))} |");
        }
        sb.AppendLine();

        foreach (var cat in a.Categories.Keys.OrderBy(x => x))
        {
            sb.AppendLine($"## {cat}");
            sb.AppendLine();
            sb.AppendLine("| Transform | Label | Cases | Strict TP/FN | Loose TP/FN | Strict R | Loose R | Strict P | Loose P | Strict F1 | Loose F1 | Class-correct | Exact | Support (computed) |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
            foreach (var tr in a.Categories[cat].Transforms.Keys.OrderBy(x => x))
            {
                var c = a.Cell(cat, tr);
                var label = string.Join("/", c.SupportLabels.Keys.Select(k => k == Support.ExpectedMiss ? "expected-miss" : k));
                sb.AppendLine($"| {tr} | {label} | {c.Cases} | {c.Strict.Tp}/{c.Strict.Fn} | {c.Loose.Tp}/{c.Loose.Fn} | {P(c.Strict.Recall)} | {P(c.Loose.Recall)} | {P(c.Strict.Precision)} | {P(c.Loose.Precision)} | {F(c.Strict.F1)} | {F(c.Loose.F1)} | {P(Tally.Ratio(c.ClassCorrect, c.Cases))} | {(c.ExactExpected > 0 ? c.ExactCorrect + "/" + c.ExactExpected : "-")} | {c.SupportLevel} |");
            }
            sb.AppendLine();
            var acc = a.Categories[cat];
            sb.AppendLine($"Negatives: {acc.NegTotal} judged. Returned by class (1..5): {string.Join(", ", acc.NegReturnedByClass.Skip(1))}. TN strict = {a.Cell(cat, "*").Strict.Tn}, TN loose = {a.Cell(cat, "*").Loose.Tn}.");
            sb.AppendLine();
            sb.AppendLine("| Negative kind | Judged | Returned (any class) | Returned strict (1-3) |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var (k, total) in acc.NegTotalByKind.OrderBy(x => x.Key))
            {
                var arr = acc.NegReturnedByKind.GetValueOrDefault(k) ?? new long[6];
                sb.AppendLine($"| {k} | {total} | {arr.Skip(1).Sum()} | {arr[1] + arr[2] + arr[3]} |");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Class confusion (ground-truth role vs returned class)");
        sb.AppendLine();
        sb.AppendLine("| Ground truth | not returned | 1 Exact | 2 Equivalent | 3 Highly similar | 4 Partial | 5 Verify |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var (k, v) in a.Confusion) sb.AppendLine($"| {k} | {string.Join(" | ", v)} |");
        sb.AppendLine();

        sb.AppendLine("## ExactBinary correctness");
        sb.AppendLine();
        sb.AppendLine(a.Violations.Count == 0 ? "No file with different bytes was ever returned as ExactBinary." : $"**{a.Violations.Count} violation(s)**: a file that is not byte-identical was classified ExactBinary.");
        sb.AppendLine();
        if (!docsReady)
        {
            foreach (var v in a.Violations.Take(30)) sb.AppendLine($"- {v.ReferenceId}: {v.FilePath} - {v.Detail}");
            if (a.Violations.Count > 0) sb.AppendLine();

            sb.AppendLine("## Worst false positives (strongest class first)");
            sb.AppendLine();
            if (a.FalsePositives.Count == 0) sb.AppendLine("None.");
            else
            {
                sb.AppendLine("| Class | Kind | Relation / method | Score | Reference | Returned file |");
                sb.AppendLine("|---|---|---|---|---|---|");
                foreach (var f in WorstFp(a).Take(25)) sb.AppendLine($"| {f.Class} | {f.Kind} | {f.Relation} / {f.Method} | {(f.Score?.ToString("F3", CultureInfo.InvariantCulture) ?? "-")} | `{f.ReferencePath}` | `{f.FilePath}` |");
                sb.AppendLine($"\n({a.FalsePositives.Count} false positives at any class in total.)");
            }
            sb.AppendLine();
            sb.AppendLine("## Worst false negatives");
            sb.AppendLine();
            var fnl = WorstFn(a).Where(x => x.Support != Support.ExpectedMiss).Take(25).ToList();
            if (fnl.Count == 0) sb.AppendLine("None among cases not labelled expected-miss.");
            else
            {
                sb.AppendLine("| Transform | Label | Observed | Reference | Missed file |");
                sb.AppendLine("|---|---|---|---|---|");
                foreach (var f in fnl) sb.AppendLine($"| {f.Transform} | {f.Support} | {(f.ObservedClass?.ToString() ?? "not returned")} | `{f.ReferencePath}` | `{f.FilePath}` |");
            }
            sb.AppendLine();
            sb.AppendLine("## Per reference");
            sb.AppendLine();
            sb.AppendLine("| Reference | Category | Expected | Returned | Strict TP | Strict FP | Loose FP | Seconds | Files examined | Error |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
            foreach (var rw in a.Rows) sb.AppendLine($"| {rw.ReferenceId} | {rw.Category} | {rw.Expected} | {rw.Returned} | {rw.StrictTp} | {rw.StrictFp} | {rw.LooseFp} | {rw.Seconds:F1} | {rw.FilesExamined} | {rw.Error ?? ""} |");
            sb.AppendLine();
        }

        sb.AppendLine("## Notes and limitations");
        sb.AppendLine();
        foreach (var kv in r.CodecNotes) sb.AppendLine($"- {kv.Key}: {kv.Value}");
        foreach (var n in r.Notes) sb.AppendLine($"- service warning: {n}");
        foreach (var s in r.Skipped) sb.AppendLine($"- skipped: {s}");
        sb.AppendLine("- Ground truth is never weakened: transforms expected to miss are labelled `unsupported-expected-miss` and still counted as cases (see the table excluding them above).");
        sb.AppendLine("- All haystack files carry hash names in nested folders, so file names, extensions aside, leak nothing about roles.");
        sb.AppendLine("- Databases are reused between references of one run, so later references benefit from cached features (warm cache); durations of the first reference per haystack include cold analysis.");
        return sb.ToString();
    }
}
