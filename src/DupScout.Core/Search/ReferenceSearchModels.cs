using DupScout.Core.Models;

namespace DupScout.Core.Search;

/// <summary>
/// How strongly a candidate relates to the reference file. Ordered from strongest to weakest.
/// None of these is a probability of "being a duplicate"; scores are algorithm-specific.
/// </summary>
public enum MatchClass
{
    ExactBinary = 1,        // byte-identical (size + SHA-256)
    ContentEquivalent = 2,  // same content, different bytes (re-encode, resize, format change, same document text...)
    HighlySimilar = 3,      // clearly the same source with a visible/audible/textual change (rotated, minor edits...)
    PartialContent = 4,     // shares a substantial part (crop, trimmed clip, overlapping archive, partly same text)
    NeedsVerification = 5   // weak signal: a human must look
}

public enum SearchMode { ExactOnly, ExactAndSimilar }

public sealed class ReferenceSearchOptions
{
    public string ReferencePath { get; set; } = "";
    public List<string> Roots { get; set; } = new();          // folders and/or whole drives
    public bool Recursive { get; set; } = true;
    public bool IncludeHidden { get; set; }
    public bool ExcludeSystemFolders { get; set; } = true;
    public bool FollowReparsePoints { get; set; }
    public List<string> IncludeExtensions { get; set; } = new(); // empty => every extension compatible with the reference
    public List<string> ExcludeExtensions { get; set; } = new();
    public List<string> ExcludeFolders { get; set; } = new();
    public SearchMode Mode { get; set; } = SearchMode.ExactAndSimilar;
    public SimilaritySettings Similarity { get; set; } = SimilaritySettings.ForReferenceSearch(); // strictness; defaults are the conservative recommended values
    public PerformanceSettings Performance { get; set; } = new();
}

/// <summary>One candidate file related to the reference.</summary>
public sealed record RefMatch(
    FileRecord File,
    MatchClass Class,
    string Relation,        // "Identical bytes", "Resized", "Cropped", "Rotated", "Re-encoded", "Same text content", ...
    string Method,          // "SHA-256", "pHash+dHash", "frame hashes", "audio fingerprint", ...
    double? Score,          // only when the method defines one; see ScoreNote
    string ScoreNote,       // plain-language meaning of Score (never "probability")
    string Status);         // "Verified by SHA-256", "Analysed", ...

public enum RefSearchStage { Idle, Preparing, Enumerating, ExactMatching, Analyzing, Matching, Saving, Done, Cancelled, Failed }

public sealed record RefSearchProgress(
    RefSearchStage Stage, long FilesFound, long FilesDone, long FilesTotal, long MatchesSoFar, long Errors,
    string? CurrentPath, TimeSpan Elapsed, string Message, IReadOnlyList<RefMatch> NewMatches)
{
    public double Fraction => FilesTotal > 0 ? Math.Clamp((double)FilesDone / FilesTotal, 0, 1) : 0;
}

public sealed record RefSearchStats(
    long FilesEnumerated, long ExactCandidates, long SimilarityCandidates, long DeeplyAnalyzed, long CacheHits,
    long Errors, TimeSpan Elapsed, long PeakWorkingSetBytes);

public sealed record ReferenceSearchResult(
    long SearchId, FileRecord Reference, FileCategory Category, IReadOnlyList<RefMatch> Matches, RefSearchStats Stats,
    bool Cancelled, IReadOnlyList<string> Warnings);   // Warnings: skipped dirs, missing ffmpeg, unsupported reference, ...

/// <summary>What the UI shows after the user picks a reference file (before any search).</summary>
public sealed record ReferenceInfo(
    FileRecord File, FileCategory Category, string TypeName, string AnalysisSupport,   // e.g. "Exact + visual similarity"
    IReadOnlyList<string> Warnings);                                                   // e.g. "ffmpeg not found: video similarity unavailable"

public sealed record RefSearchRow(long Id, DateTime CreatedUtc, string ReferencePath, string Category, int Matches, string Status, string Roots);
