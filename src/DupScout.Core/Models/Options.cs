namespace DupScout.Core.Models;

public enum PerformanceMode { PowerSaver, Balanced, HighPerformance, Custom }
public enum GpuMode { Off, Auto, Manual }

public sealed class PerformanceSettings
{
    public PerformanceMode Mode { get; set; } = PerformanceMode.Balanced;
    public int Threads { get; set; }                     // 0 => derived from Mode (Custom only)
    public int MemoryLimitMb { get; set; }               // 0 => derived from Mode (soft budget for in-flight work)
    public int MaxConcurrentFiles { get; set; }          // 0 => derived
    public int MaxExternalProcesses { get; set; }        // concurrent ffmpeg/ffprobe, 0 => derived
    public GpuMode Gpu { get; set; } = GpuMode.Off;
    public int GpuAdapterIndex { get; set; }
    /// <summary>
    /// 5.1.3: for spinning hard disks. Every stage that reads the scanned files reads ONE file at a time (folder listing, fingerprints, SHA-256, picture/document/archive reading,
    /// the picture re-reads of the verification step, one ffmpeg at a time), so the drive's head is not sent back and forth between several files. CPU-only work (matching) keeps
    /// its threads. No match threshold or decision rule changes; only the order and speed of reading do. Off by default (an older settings file simply lacks it).
    /// </summary>
    public bool HddFriendly { get; set; }

    /// <summary>Resolved limits (never returns 0s).</summary>
    public ResolvedLimits Resolve()
    {
        int cores = Math.Max(1, Environment.ProcessorCount);
        int threads = Threads, mem = MemoryLimitMb, files = MaxConcurrentFiles, ext = MaxExternalProcesses;
        switch (Mode)
        {
            case PerformanceMode.PowerSaver:
                threads = Math.Max(1, cores / 4); mem = mem > 0 ? mem : 512; files = threads; ext = 1; break;
            case PerformanceMode.Balanced:
                threads = Math.Max(2, cores / 2); mem = mem > 0 ? mem : 2048; files = threads; ext = Math.Max(1, threads / 3); break;
            case PerformanceMode.HighPerformance:
                threads = cores; mem = mem > 0 ? mem : 6144; files = cores; ext = Math.Max(2, cores / 2); break;
            default:
                threads = threads > 0 ? threads : Math.Max(2, cores / 2);
                mem = mem > 0 ? mem : 2048;
                files = files > 0 ? files : threads;
                ext = ext > 0 ? ext : Math.Max(1, threads / 3);
                break;
        }
        if (HddFriendly) { files = 1; ext = 1; }
        return new ResolvedLimits(Math.Clamp(threads, 1, 256), Math.Max(128, mem), Math.Clamp(files, 1, 256), Math.Clamp(ext, 1, 64)) { OneReadAtATime = HddFriendly };
    }
}

public sealed record ResolvedLimits(int Threads, int MemoryLimitMb, int MaxConcurrentFiles, int MaxExternalProcesses)
{
    /// <summary>5.2: hard-disk friendly. Analysers that read a file in one go (<see cref="Analysis.IContentAnalyzer.ReadsThroughGate"/>) then read one file at a time through a gate and
    /// decode in parallel; all other reading stays at <see cref="MaxConcurrentFiles"/> (1).</summary>
    public bool OneReadAtATime { get; init; }
}

public sealed class SimilaritySettings
{
    public int ImageMaxHamming { get; set; } = 8;          // of 64 bits, pHash; lower = stricter
    public bool GeometricVerification { get; set; } = true; // local features + RANSAC: rotations, heavy crops, perspective, overlays
    public bool VerifyImages { get; set; } = true;         // pixel-level confirmation of hash candidates (off only for measurements)
    public bool DetectCrops { get; set; } = true;
    public bool DetectRotationsAndMirrors { get; set; } = true;
    public double VideoMinSimilarity { get; set; } = 0.85; // fraction of sampled frame hashes that match
    public double AudioMinSimilarity { get; set; } = 0.80; // 1 - bit error rate
    public double DocumentMinSimilarity { get; set; } = 0.80; // Jaccard-style over shingles

    /// <summary>Recommended values for "find similar to a file": one reference means far fewer candidate pairs than a library scan,
    /// so documents use a lower cut (lightly edited text lands near 0.75). Calibrated on the accuracy dataset, see docs/ACCURACY.md.</summary>
    public static SimilaritySettings ForReferenceSearch() => new() { DocumentMinSimilarity = 0.70 };
}

public sealed class ScanOptions
{
    public List<string> Roots { get; set; } = new();
    public List<string> ExcludeFolders { get; set; } = new();
    public List<string> ExcludePatterns { get; set; } = new();   // file name globs: "*.tmp"
    public List<string> IncludeExtensions { get; set; } = new(); // empty => all; ".jpg"
    public long MinSizeBytes { get; set; } = 1;                  // 0-byte files are never duplicates of interest
    public long MaxSizeBytes { get; set; } = 0;                  // 0 => unlimited
    public bool IncludeHidden { get; set; }
    public bool Recursive { get; set; } = true;                  // false => only the top level of each root
    public bool ExcludeSystemFolders { get; set; } = true;
    public bool FollowReparsePoints { get; set; }                // junctions / symlinks: never followed by default
    public bool AnalyzeImages { get; set; } = true;
    public bool AnalyzeVideos { get; set; } = true;
    public bool AnalyzeAudio { get; set; } = true;
    public bool AnalyzeDocuments { get; set; } = true;
    public bool AnalyzeArchives { get; set; } = true;
    public SimilaritySettings Similarity { get; set; } = new();
    public PerformanceSettings Performance { get; set; } = new();
}

public enum ScanStage { Idle, Enumerating, Fingerprinting, Hashing, Analyzing, Matching, Saving, Done, Cancelled, Failed }

public enum PhaseState { Pending, Active, Done, Skipped }

/// <summary>One step of the scan plan. <see cref="Fraction"/> is exact work done/total of THIS step, never 1.0 until the step is Done.</summary>
public sealed record PhaseInfo(string Title, PhaseState State, bool Determinate, double Fraction, long Done, long Total);

public sealed record ScanProgress(
    ScanStage Stage, long FilesFound, long BytesFound, long FilesDone, long FilesTotal,
    long BytesHashed, double FilesPerSec, double MbPerSec, long Errors, string? CurrentPath, TimeSpan Elapsed, string Message)
{
    /// <summary>Progress of the current step (FilesDone/FilesTotal); 0 when the step has no measurable total.</summary>
    public double Fraction => FilesTotal > 0 ? Math.Clamp((double)FilesDone / FilesTotal, 0, 1) : 0;

    /// <summary>The whole plan, in order. Empty only before the scan has started.</summary>
    public IReadOnlyList<PhaseInfo> Phases { get; init; } = Array.Empty<PhaseInfo>();
    public int PhaseIndex { get; init; }                   // index of the active step in Phases, -1 when none
    public string PhaseTitle { get; init; } = "";
    /// <summary>False while the amount of work in the current step is unknown (show an indeterminate bar).</summary>
    public bool PhaseDeterminate { get; init; }
    public double PhaseFraction { get; init; }             // capped below 1.0 until the step is finished
    /// <summary>Estimated share of ALL planned work done (weights are estimates). Capped at 0.99 until the scan is completely finished (Stage Done).</summary>
    public double Overall { get; init; }
    /// <summary>False until the plan is known (file discovery is still running): show an indeterminate overall bar.</summary>
    public bool OverallKnown { get; init; }
    /// <summary>Time left in the current step, only when its rate is measurable and stable enough (at least 3 s and 2% in).</summary>
    public TimeSpan? PhaseEta { get; init; }
    public long Skipped { get; init; }                     // files filtered out or not readable so far (see ScanReport for reasons)
}

public sealed record ScanSummary(long ScanId, long FilesIndexed, long BytesIndexed, int ExactGroups, int SimilarGroups,
    long ReclaimableBytes, long Errors, TimeSpan Elapsed, bool Cancelled)
{
    public ScanReport? Report { get; init; }
}

/// <summary>One content family's analysis outcome: how many unique files were eligible and what happened to them.</summary>
public sealed record FamilyReport(string Kind, int Eligible, int Analyzed, int FromCache, int Unreadable, int Failed);

/// <summary>
/// "What was scanned and what was not" - every file the walk saw or filtered is accounted for.
/// <see cref="Skipped"/> maps a human-readable reason to a count; <see cref="Problems"/> lists (up to 200) concrete paths with reasons.
/// </summary>
public sealed class ScanReport
{
    public long Discovered { get; set; }                       // files that passed the filters and entered the index
    public long ExactCandidates { get; set; }                  // same-size files that needed fingerprinting
    public long FullyHashed { get; set; }                      // SHA-256 computed or reused
    public Dictionary<string, long> Skipped { get; set; } = new();   // reason -> files (or folders for "folder: ...")
    public long InaccessibleFolders { get; set; }
    public long Errors { get; set; }
    public List<FamilyReport> Families { get; set; } = new();
    public List<string> Problems { get; set; } = new();
}
