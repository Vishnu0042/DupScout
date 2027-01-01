using System.Globalization;
using DupScout.App.Results.Logic;
using DupScout.Core.Models;
using DupScout.Core.Search;

namespace DupScout.App.RefSearch.Logic;

/// <summary>Plain-language wording for the "Find similar to file" page. Pure (no WPF), unit-tested.</summary>
public static class RefSearchText
{
    public const string ScoreCaveat = "This is an algorithm-specific closeness measure, NOT the probability that the files are duplicates.";

    public static string ClassChip(MatchClass c) => c switch
    {
        MatchClass.ExactBinary => "Identical copy",
        MatchClass.ContentEquivalent => "Same content",
        MatchClass.HighlySimilar => "Highly similar",
        MatchClass.PartialContent => "Partial match",
        _ => "Please check"
    };

    /// <summary>Header shown above each group of results.</summary>
    public static string ClassTitle(MatchClass c) => c switch
    {
        MatchClass.ExactBinary => "Identical copies (byte-for-byte)",
        MatchClass.ContentEquivalent => "Same content, different file (re-saved, resized, converted...)",
        MatchClass.HighlySimilar => "Highly similar (clearly the same source with changes)",
        MatchClass.PartialContent => "Partial match (shares part of the content, e.g. cropped or trimmed)",
        _ => "Possible match - please check yourself"
    };

    public static string ClassExplain(MatchClass c) => c switch
    {
        MatchClass.ExactBinary => "Every byte is the same as your reference file (verified with SHA-256). The name or folder may differ.",
        MatchClass.ContentEquivalent => "The bytes differ, but the picture, sound or text is the same. Typical for a re-saved, resized or converted copy.",
        MatchClass.HighlySimilar => "Clearly made from the same source, with visible, audible or textual changes such as a rotation or small edits.",
        MatchClass.PartialContent => "Shares a substantial part of the content, for example a cropped picture, a trimmed clip or a partly identical text.",
        _ => "A weak signal. It may be a different file that only looks alike. Please open and compare it yourself before deciding anything."
    };

    public static string Plural(long n, string one, string many) => n == 1 ? one : many;

    public static string StageText(RefSearchStage s) => s switch
    {
        RefSearchStage.Preparing => "Reading your reference file",
        RefSearchStage.Enumerating => "Finding files in the chosen locations",
        RefSearchStage.ExactMatching => "Looking for identical copies",
        RefSearchStage.Analyzing => "Looking at the content of candidate files",
        RefSearchStage.Matching => "Comparing with your reference",
        RefSearchStage.Saving => "Saving the results",
        RefSearchStage.Done => "Finished",
        RefSearchStage.Cancelled => "Stopped",
        RefSearchStage.Failed => "Problem",
        _ => "Getting ready"
    };

    /// <summary>True when only byte-identical copies can be found for this reference (from ReferenceInfo.AnalysisSupport).</summary>
    public static bool IsExactOnly(string? analysisSupport)
    {
        if (string.IsNullOrWhiteSpace(analysisSupport)) return false;
        var s = analysisSupport.ToLowerInvariant();
        if (s.Contains("not available")) return false;
        return s.Contains("only") || !(s.Contains('+') || s.Contains("similar"));
    }

    public static bool IsUnavailable(string? analysisSupport) =>
        analysisSupport != null && analysisSupport.Contains("not available", StringComparison.OrdinalIgnoreCase);

    public static string ScoreWord(FileCategory c) => c switch
    {
        FileCategory.Image => "hash similarity", FileCategory.Video => "frame-hash similarity",
        FileCategory.Audio => "fingerprint similarity", FileCategory.Document => "text similarity", _ => "similarity"
    };

    /// <summary>"hash similarity 94%" - only when the method defined a score.</summary>
    public static string? ScoreText(RefMatch m)
    {
        var pct = UiFormat.ScorePercent(m.Score);
        return pct == null ? null : $"{ScoreWord(m.File.Category)} {pct}";
    }

    public static string ScoreTooltip(RefMatch m)
    {
        var note = string.IsNullOrWhiteSpace(m.ScoreNote) ? "" : m.ScoreNote.Trim().TrimEnd('.') + ". ";
        return note + ScoreCaveat + (string.IsNullOrWhiteSpace(m.Method) ? "" : " Method: " + m.Method + ".");
    }

    public static string StrictnessName(Strictness s) => s switch { Strictness.Strict => "Strict", Strictness.Loose => "Loose", _ => "Recommended" };

    public static string StrictnessExplain(Strictness s) => s switch
    {
        Strictness.Strict => "Strict: fewer matches, very few wrong ones. You may miss copies that were edited a lot.",
        Strictness.Loose => "Loose: finds more related files, but more of them will be wrong matches. Look at each result yourself.",
        _ => "Recommended: a good balance for most people. Finds resized, re-saved and lightly edited copies."
    };

    /// <summary>The file facts line for a result row, e.g. "2.4 MB - JPEG - 4000x3000 - 2024-05-01 10:12".</summary>
    public static string FactsLine(FileRecord f)
    {
        var parts = new List<string> { UiFormat.Bytes(f.Size) };
        var fmt = UiFormat.FormatName(f); if (fmt.Length > 0) parts.Add(fmt);
        var res = UiFormat.Resolution(f.Meta); if (res.Length > 0) parts.Add(res);
        var dur = UiFormat.Duration(f.Meta?.DurationMs); if (dur.Length > 0) parts.Add(dur);
        if (!string.IsNullOrWhiteSpace(f.Meta?.Info)) parts.Add(f.Meta!.Info!);
        var mod = UiFormat.Date(f.ModifiedUtc); if (mod.Length > 0) parts.Add(mod);
        return string.Join("  ·  ", parts);
    }

    /// <summary>Labelled facts for the reference card.</summary>
    public static List<(string Label, string Value)> ReferenceFacts(FileRecord f)
    {
        var l = new List<(string, string)> { ("Size", f.Size > 0 ? $"{UiFormat.Bytes(f.Size)} ({f.Size.ToString("N0", CultureInfo.CurrentCulture)} bytes)" : "") };
        var fmt = UiFormat.FormatName(f); if (fmt.Length > 0) l.Add(("Format", fmt));
        var res = UiFormat.Resolution(f.Meta); if (res.Length > 0) l.Add(("Resolution", res));
        var dur = UiFormat.Duration(f.Meta?.DurationMs); if (dur.Length > 0) l.Add(("Duration", dur));
        if (!string.IsNullOrWhiteSpace(f.Meta?.Info)) l.Add(("Details", f.Meta!.Info!));
        var mod = UiFormat.Date(f.ModifiedUtc); if (mod.Length > 0) l.Add(("Modified", mod));
        var cre = UiFormat.Date(f.CreatedUtc); if (cre.Length > 0) l.Add(("Created", cre));
        return l.Where(x => x.Item2.Length > 0).ToList();
    }

    /// <summary>One-per-line summary of the options a search ran with (for exports and the results header).</summary>
    public static List<string> OptionsSummary(ReferenceSearchOptions o)
    {
        var l = new List<string>
        {
            o.Mode == SearchMode.ExactOnly ? "Mode: exact duplicates only" : "Mode: exact + similar files",
            "Search subfolders: " + (o.Recursive ? "yes" : "no"),
            "Hidden files: " + (o.IncludeHidden ? "included" : "skipped"),
            "Windows/system folders: " + (o.ExcludeSystemFolders ? "skipped" : "included"),
        };
        if (o.Mode == SearchMode.ExactAndSimilar)
        {
            var sim = o.Similarity;
            l.Add($"Strictness: {StrictnessName(RefSearchRules.StrictnessOf(sim))} (image distance {sim.ImageMaxHamming}/64, video {sim.VideoMinSimilarity:P0}, audio {sim.AudioMinSimilarity:P0}, document {sim.DocumentMinSimilarity:P0})");
        }
        if (o.IncludeExtensions.Count > 0) l.Add("Only file types: " + string.Join(" ", o.IncludeExtensions));
        if (o.ExcludeExtensions.Count > 0) l.Add("Skipped file types: " + string.Join(" ", o.ExcludeExtensions));
        l.Add("Speed: " + o.Performance.Mode + (o.Performance.Mode == PerformanceMode.Custom ? $" ({o.Performance.Threads} threads)" : ""));
        return l;
    }

    /// <summary>The honest explanation shown when nothing was found.</summary>
    public static string NoMatchNote(RefSearchStats s, FileCategory category, bool exactOnlyRun)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"DupScout looked at {s.FilesEnumerated:N0} file{(s.FilesEnumerated == 1 ? "" : "s")}. ");
        sb.Append($"{s.ExactCandidates:N0} had exactly the same size as your reference and {(s.ExactCandidates == 1 ? "was" : "were")} compared byte for byte. ");
        if (!exactOnlyRun)
            sb.Append($"{s.SimilarityCandidates:N0} {RefSearchRules.CategoryLabel(category)} file{(s.SimilarityCandidates == 1 ? "" : "s")} {(s.SimilarityCandidates == 1 ? "was" : "were")} compared for similar content. ");
        sb.Append("Similar files may still exist in formats this tool cannot analyse, in places you did not choose, or in a form changed too much to recognise.");
        return sb.ToString();
    }

    public static string ElapsedText(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    // ------------- "why was this matched?" (measured evidence vs estimate) -------------

    public enum EvidenceKind { Measured, Estimate, Weak }

    /// <summary>The plain-language reason a file was listed. <see cref="Kind"/> says whether this is a measurement (identical bytes) or an estimate.</summary>
    public sealed record WhyInfo(string Headline, string Detail, EvidenceKind Kind);

    /// <summary>
    /// Wording rules: only byte-identical files (SHA-256) are called "measured". Everything else says "Estimate" and names the method;
    /// a closeness score is never called a probability or confidence, and is always labelled as not being proof.
    /// </summary>
    public static WhyInfo Why(RefMatch m)
    {
        var how = string.IsNullOrWhiteSpace(m.Method) ? "" : $" Found by: {m.Method}.";
        var rel = string.IsNullOrWhiteSpace(m.Relation) ? "" : m.Relation.Trim().TrimEnd('.');
        var score = ScoreText(m) is { } st ? $" Closeness measured: {st}. It shows how alike the content looks; it is not proof that this is a copy." : "";
        return m.Class switch
        {
            MatchClass.ExactBinary => new WhyInfo("Measured: identical file",
                "Same size and the same SHA-256 fingerprint as your reference, so every byte is equal. Only the name or the folder can differ.", EvidenceKind.Measured),
            MatchClass.ContentEquivalent => new WhyInfo("Estimate: same content, saved differently",
                (rel.Length > 0 ? $"{rel}. " : "") + "The picture, sound or text matches your file but the bytes differ (for example re-saved, resized or converted)." + how + score, EvidenceKind.Estimate),
            MatchClass.HighlySimilar => new WhyInfo("Estimate: clearly the same source, with changes",
                (rel.Length > 0 ? $"{rel}. " : "") + "It looks made from your file with visible, audible or textual changes." + how + score, EvidenceKind.Estimate),
            MatchClass.PartialContent => new WhyInfo("Estimate: shares part of your file",
                (rel.Length > 0 ? $"{rel}. " : "") + "A substantial part of the content matches, for example a crop or a trimmed clip." + how + score, EvidenceKind.Estimate),
            _ => new WhyInfo("Weak signal: please check it yourself",
                (rel.Length > 0 ? $"{rel}. " : "") + "Only a weak resemblance was found. It may be a different file that merely looks alike." + how + score, EvidenceKind.Weak),
        };
    }

    /// <summary>Friendlier group headers used by the redesigned page (the older ClassTitle strings stay for exports and tests).</summary>
    public static string GroupTitle(MatchClass c) => c switch
    {
        MatchClass.ExactBinary => "Identical copies",
        MatchClass.ContentEquivalent => "Modified copies: same content, saved differently",
        MatchClass.HighlySimilar => "Modified copies: same source with changes",
        MatchClass.PartialContent => "Partial matches: share part of your file",
        _ => "Possible matches: please check these yourself",
    };

    public static string GroupBlurb(MatchClass c) => c switch
    {
        MatchClass.ExactBinary => "Verified byte for byte with SHA-256. Safe to treat as the same file.",
        MatchClass.ContentEquivalent => "The bytes differ but the content looks the same. An estimate based on the method named on each file.",
        MatchClass.HighlySimilar => "Looks made from your file, with visible changes. An estimate: open the comparison to judge it yourself.",
        MatchClass.PartialContent => "Shares a substantial part of your file, such as a crop or a trimmed clip. An estimate.",
        _ => "A weak signal. Do not rely on it without opening and comparing the file.",
    };
}
