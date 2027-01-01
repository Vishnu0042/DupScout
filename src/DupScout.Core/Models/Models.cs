namespace DupScout.Core.Models;

public enum FileCategory { Other = 0, Image = 1, Video = 2, Audio = 3, Document = 4, Archive = 5 }

/// <summary>Cheap descriptive facts extracted by analyzers (all optional).</summary>
public sealed record FileMeta(int? Width = null, int? Height = null, long? DurationMs = null, string? Format = null, string? Info = null);

public sealed class FileRecord
{
    public long Id { get; set; }
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string Extension { get; set; } = "";          // lower-case, with dot, "" if none
    public DateTime CreatedUtc { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public System.IO.FileAttributes Attributes { get; set; }
    public FileCategory Category { get; set; }
    public ulong VolumeSerial { get; set; }              // with FileIndex identifies the physical file (hard links)
    public ulong FileIndex { get; set; }
    public string? QuickHash { get; set; }               // XxHash3 of head+middle+tail samples (hex)
    public string? Sha256 { get; set; }                  // full-content SHA-256 (hex), null until computed
    /// <summary>5.2: NTFS change time (FILETIME ticks) read from the open handle when the fingerprint was taken; 0 = unknown (FAT/exFAT, older index rows). Windows updates it on every
    /// write and metadata change and ordinary tools cannot set it back, so a different value means the cached SHA-256 may be stale even when size and modified time are equal.</summary>
    public long ChangeTime { get; set; }
    public FileMeta? Meta { get; set; }
    public string Name => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
}

/// <summary>One persisted feature blob for one file and one analyzer kind.</summary>
/// <remarks>
/// <see cref="Data"/> is virtual so a very large scan can hand an analyzer items whose blob is read from the index at the moment the analyzer asks for it (and is not kept):
/// a 100,000-picture library would otherwise keep 570 MB of raw image feature blobs alive next to their parsed form. Analyzers must treat the blob as read-once-and-parse.
/// </remarks>
public record FeatureItem(long FileId, FileRecord File, byte[] Data)
{
    public virtual byte[] Data { get; init; } = Data;
}

public sealed record SimilarPair(long A, long B, double? Score, string Relation, string Method);

public enum GroupKind { Exact = 0, SimilarImage = 1, SimilarVideo = 2, SimilarAudio = 3, SimilarDocument = 4, SimilarArchive = 5 }

public sealed class GroupMember
{
    public FileRecord File { get; set; } = new();
    public double? Score { get; set; }                   // only when the algorithm defines a meaningful score
    public string Relation { get; set; } = "";           // "Exact", "Resized", "Cropped", "Rotated", "Mirrored", "Re-encoded", "Similar"...
    public string Method { get; set; } = "";
    public bool IsSuggestedKeeper { get; set; }
    public string? KeeperReason { get; set; }
}

public sealed class DuplicateGroup
{
    public long Id { get; set; }
    public GroupKind Kind { get; set; }
    public FileCategory Category { get; set; }
    public string Summary { get; set; } = "";            // e.g. "Exact duplicate", "Resized / re-compressed"
    public bool NeedsReview { get; set; }                // low confidence => manual review bucket
    public long ReclaimableBytes { get; set; }           // size of all members except the suggested keeper
    public List<GroupMember> Members { get; set; } = new();
}
