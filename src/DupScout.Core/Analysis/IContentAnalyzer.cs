using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Core.Analysis;

public sealed class AnalysisInput
{
    public required FileRecord File { get; init; }
    public required ToolLocator Tools { get; init; }      // ffmpeg / ffprobe lookup
    public required ILog Log { get; init; }
    public required ResolvedLimits Limits { get; init; }
    public SemaphoreSlim? ExternalProcessGate { get; init; } // analyzers that spawn ffmpeg MUST wait on this
    /// <summary>5.2: when set (hard-disk friendly), an analyser with <see cref="IContentAnalyzer.ReadsThroughGate"/> holds it while it reads the file and releases it before decoding.</summary>
    public SemaphoreSlim? FileReadGate { get; init; }
}

public sealed record FeatureResult(byte[] Data, FileMeta Meta);

public sealed class MatchContext
{
    public required SimilaritySettings Settings { get; init; }
    public required ILog Log { get; init; }
    /// <summary>When set (reference search), only pairs involving this file id are wanted; analyzers may skip expensive work for other pairs.</summary>
    public long? FocusFileId { get; init; }
    public IProgress<double>? Progress { get; init; }      // 0..1 within the current match phase for this analyzer
    /// <summary>Announces that the matcher moves on to phase <c>index</c> of <see cref="IContentAnalyzer.MatchPhases"/>; later Progress values belong to it. The second argument is how many items the phase will work through (0 = unknown).</summary>
    public Action<int, long>? BeginPhase { get; init; }
    /// <summary>Optional cache of pair verification verdicts (library scans only). Null = verify every pair every time.</summary>
    public IPairVerdictStore? Verdicts { get; init; }
    /// <summary>5.1.3: when set (hard-disk friendly scans), a matcher that reads scanned files again holds this gate around every such read. Null = no limit.</summary>
    public SemaphoreSlim? FileReadGate { get; init; }
    /// <summary>5.2: memory for feature sets shared by the picture-verification threads (each picture is then read and decoded about once instead of once per candidate pair).</summary>
    public long SharedFeatureBytes { get; init; } = 128L << 20;
    /// <summary>5.1.3: blocks while the user has paused the scan (throws on cancel). Matchers call it between units of work.</summary>
    public Action? WaitIfPaused { get; init; }
}

/// <summary>
/// One analyzer per content family. Extract() runs once per file (result cached in SQLite, keyed by Kind+Version);
/// Match() runs over all cached features of that family in a scan and returns candidate-similar pairs.
/// Contract: never throw for bad input (return null from Extract); never execute or modify the file; honour ct.
/// Exact duplicates are handled by the engine; Match() should NOT report pairs of byte-identical files unless the
/// relation is different-bytes-same-meaning (e.g. same document text in a different format).
/// </summary>
public interface IContentAnalyzer
{
    string Kind { get; }                 // "image","video","audio","document","archive"
    int Version { get; }                 // bump when feature format changes => cache invalidated
    FileCategory Category { get; }
    bool Supports(string extensionLowerWithDot);
    /// <summary>Titles of the steps Match() goes through, in order (shown in the scan progress plan). A matcher with several steps calls ctx.BeginPhase(i).</summary>
    string[] MatchPhases => new[] { "Matching" };
    /// <summary>Working memory of ONE extraction worker in MB, when it is far from the usual 64-96 MB (0 = the pipeline's default). The number of parallel workers is the memory budget divided by this.</summary>
    int WorkerMemoryMb => 0;
    /// <summary>Run the workers on threads of their own instead of the thread pool. For analyzers whose engine keeps native caches per thread: they are released when the pass ends and the threads exit, not held by idle pool threads for the rest of the session.</summary>
    bool DedicatedThreads => false;
    /// <summary>5.2: the analyser reads its file in one go through <see cref="AnalysisInput.FileReadGate"/>, so a hard-disk friendly scan may run its CPU work on several threads.</summary>
    bool ReadsThroughGate => false;
    FeatureResult? Extract(AnalysisInput input, CancellationToken ct);
    IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct);
}
