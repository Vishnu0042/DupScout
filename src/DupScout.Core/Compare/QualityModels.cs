using DupScout.Core.Models;

namespace DupScout.Core.Compare;

public enum KeeperConfidence { Clear, Slight, Tie }

/// <summary>One line of a file's transparent score: what was measured, how many points it earned of the maximum, and the value shown to the user.</summary>
/// <param name="Id">resolution, sharpness, compression, metadata, provenance, earliest, upscale (penalty), bitrate, duration, text, pages, tags, modified.</param>
/// <param name="Points">Earned points (negative for penalties).</param>
/// <param name="MaxPoints">The weight of the criterion (0 for pure penalties).</param>
/// <param name="Detail">Human-readable value, e.g. "4032x3024", "JPEG quality ~92", "camera, date, GPS".</param>
public sealed record CriterionScore(string Id, string Label, double Points, double MaxPoints, string Detail);

public sealed record MediaProperty(string Name, string Value);

public sealed record WhyNot(long FileId, string Path, IReadOnlyList<string> Reasons);

public sealed record RankedFile(long FileId, string Path, int Rank, double Score);

/// <summary>Everything measured about one file plus its score breakdown. Fields that do not apply (e.g. JPEG quality of a PNG) are null.</summary>
public sealed class FileQuality
{
    public long FileId { get; init; }
    internal string? Sha256 { get; init; }
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public FileCategory Category { get; init; }
    public long SizeBytes { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double Megapixels => Width * (double)Height / 1e6;
    public double BytesPerPixel => Width > 0 && Height > 0 ? SizeBytes / ((double)Width * Height) : 0;
    public string Format { get; init; } = "";

    /// <summary>JPEG quality 1..100 estimated from the quantisation tables; <see cref="JpegQualityApproximate"/> when the tables are not a standard scaled set.</summary>
    public int? JpegQuality { get; init; }
    public bool JpegQualityApproximate { get; init; }
    /// <summary>Gradient RMS (grey levels per pixel) at a size common to the whole group, so different resolutions are comparable. Null when pixels were not read.</summary>
    public double? Sharpness { get; init; }
    public double? Noise { get; init; }
    /// <summary>8x8 block-boundary artefact score (0 none, 0.2+ visible, 0.5+ severe) on the native pixel grid. Null when unavailable.</summary>
    public double? Blockiness { get; init; }
    /// <summary>1 = detail up to the pixel grid; 0.5 = nothing finer than half of it (upscaled copy or very soft).</summary>
    public double EffectiveScale { get; init; } = 1;
    public double EffectiveMegapixels => Megapixels * EffectiveScale * EffectiveScale;
    /// <summary>ESTIMATE from frequency content: little real detail beyond 70% of the pixel grid or finer.</summary>
    public bool LikelyUpscaled { get; init; }
    public ExifData Exif { get; init; } = ExifData.Empty;
    public double MetadataCompleteness => Exif.Completeness;
    public IntegrityStatus Integrity { get; init; } = IntegrityStatus.NotChecked;
    public string? IntegrityDetail { get; init; }
    public DateTime CreatedUtc { get; init; }
    public DateTime ModifiedUtc { get; init; }
    /// <summary>Filename/folder hints, e.g. "name looks like a copy", "WhatsApp-style name".</summary>
    public IReadOnlyList<string> NameHints { get; init; } = Array.Empty<string>();
    /// <summary>Display rows (any category): size, format, bitrate, duration, pages ...</summary>
    public IReadOnlyList<MediaProperty> Properties { get; init; } = Array.Empty<MediaProperty>();

    public IReadOnlyList<CriterionScore> Criteria { get; internal set; } = Array.Empty<CriterionScore>();
    public double Score { get; internal set; }
    /// <summary>1 = best. Damaged files rank last.</summary>
    public int Rank { get; internal set; }
    /// <summary>False for truncated/corrupt/unreadable images: never recommended.</summary>
    public bool Eligible => Integrity is IntegrityStatus.Ok or IntegrityStatus.NotChecked;
}

/// <summary>
/// The suggested file to keep. A suggestion only: the full ranking is always returned so the user can override.
/// Confidence is Tie/Slight when the margin is small or when criteria disagree (e.g. higher resolution but heavier compression).
/// </summary>
public sealed class KeeperRecommendation
{
    public long? KeepFileId { get; init; }
    public string? KeepPath { get; init; }
    public KeeperConfidence Confidence { get; init; } = KeeperConfidence.Tie;
    public string Headline { get; init; } = "";
    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Caveats { get; init; } = Array.Empty<string>();
    /// <summary>Per other file: why it was not chosen.</summary>
    public IReadOnlyList<WhyNot> Others { get; init; } = Array.Empty<WhyNot>();
    public IReadOnlyList<RankedFile> Ranking { get; init; } = Array.Empty<RankedFile>();
    /// <summary>Score gap between the first and second eligible file (points; the scale is 0..~85).</summary>
    public double Margin { get; init; }
}

public sealed class GroupAssessment
{
    /// <summary>Best first (eligible files by score, then damaged ones).</summary>
    public IReadOnlyList<FileQuality> Files { get; init; } = Array.Empty<FileQuality>();
    public KeeperRecommendation Recommendation { get; init; } = new();
    public double ElapsedMs { get; init; }
}

public sealed class QualityOptions
{
    /// <summary>Images decoded at the same time (each holds ~one grey bitmap plus the decoder buffer).</summary>
    public int MaxParallelism { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
    /// <summary>False = header/EXIF/file facts only (no decode): sharpness, artefacts, integrity-by-decode and upscale detection are skipped.</summary>
    public bool ReadPixels { get; set; } = true;
}
