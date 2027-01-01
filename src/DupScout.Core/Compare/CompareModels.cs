namespace DupScout.Core.Compare;

/// <summary>Whether a statement comes from a direct measurement of the files or from a heuristic guess.</summary>
public enum EvidenceKind { Measured, Estimated }

/// <summary>How a line of evidence bears on "these two files show the same picture".</summary>
public enum EvidenceEffect { Info, Supports, Against, Weak }

/// <summary>One ordered line of the "why do these match" explanation. Never a bare percentage.</summary>
public sealed record EvidenceLine(EvidenceKind Kind, string Code, string Text, EvidenceEffect Effect = EvidenceEffect.Info)
{
    public override string ToString() => $"[{Kind}] {Text}";
}

/// <summary>Overall strength of the proof for "same picture". Derived from measured data only; AI/semantic similarity never counts.</summary>
public enum MatchStrength { Weak, Moderate, Strong, ByteIdentical }

public enum TransformKind { Identity, Resize, Crop, Rotation, Mirror, Perspective, PartialOverlap, Unaligned }

/// <summary>Axis-aligned rectangle (x right, y down). Units are stated where the rectangle is exposed.</summary>
public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double Area => Width * Height;
    public RectD Scaled(double kx, double ky) => new(X * kx, Y * ky, Width * kx, Height * ky);
}

public readonly record struct PointD(double X, double Y);

/// <summary>
/// The geometric relation between the two images as found by feature matching + RANSAC.
/// All coordinates are pixels of the REFERENCE image at its real (native) size unless stated.
/// </summary>
/// <param name="Kind">Dominant relation (Perspective &gt; Rotation &gt; Mirror &gt; Crop &gt; Resize &gt; Identity).</param>
/// <param name="AngleDegrees">Rotation of the other image relative to the reference, clockwise on screen, (-180,180]. 0 when none.</param>
/// <param name="Scale">Size of the other image's pixel grid relative to the reference's (0.62 = the other is a 62% scale version). 1 when unknown.</param>
/// <param name="CropRect">Bounding box, in reference native pixels, of the area of the reference that the other image shows (null when it shows all of it or alignment failed).</param>
/// <param name="Quad">The other image's four corners (TL,TR,BR,BL) mapped into reference native pixels (empty when unaligned).</param>
/// <param name="Mirrored">The other image is a horizontal mirror of the reference.</param>
/// <param name="Matrix">3x3 row-major homogeneous matrix mapping the OTHER image's native pixel coordinates to the REFERENCE native pixel coordinates (mirror included). Null when unaligned.</param>
/// <param name="Basis">Measured = fitted from matched local features (inlier geometry); Estimated = assumed (e.g. plain stretch) because too little detail was found.</param>
public sealed record DetectedTransform(TransformKind Kind, double AngleDegrees, double Scale, RectD? CropRect, IReadOnlyList<PointD> Quad,
    bool Mirrored, double[]? Matrix, EvidenceKind Basis, string Description, int Inliers, bool Perspective)
{
    public static DetectedTransform None(string why) => new(TransformKind.Unaligned, 0, 1, null, Array.Empty<PointD>(), false, null, EvidenceKind.Estimated, why, 0, false);
}

/// <summary>A connected area of the overlap whose pixels differ after thresholding.</summary>
/// <param name="Rect">Bounding box in reference native pixels.</param>
/// <param name="AreaFraction">Share of the compared overlap covered by the region's pixels.</param>
/// <param name="LikelyWatermark">ESTIMATE: compact region touching an edge or corner (logo/watermark/caption-like). Not proof.</param>
public sealed record ChangedRegion(RectD Rect, double AreaFraction, double MeanDifference, bool LikelyWatermark, string? Location);

/// <summary>One matched local feature pair, in native pixel coordinates of each image (B is un-mirrored even when a mirrored fit was used).</summary>
public sealed record MatchPair(float Ax, float Ay, float Bx, float By, bool Inlier, float Distance);

/// <summary>Result of re-thresholding the stored difference map.</summary>
public sealed record DiffAnalysis(int Threshold, byte[] Mask, IReadOnlyList<ChangedRegion> Regions, double ChangedFraction);

public enum ReferenceChoice { Auto, A, B }

public sealed class CompareOptions
{
    /// <summary>Longest side of the aligned frame (maps are computed at this size or smaller). Real dimensions are always reported.</summary>
    public int MaxWorkSide { get; set; } = 2048;
    /// <summary>SSIM and its map are computed at no more than this longest side (area-resampled from the frame); <see cref="ImageComparison.SsimWidth"/> reports the size used.</summary>
    public int MaxSsimSide { get; set; } = 1280;
    public ReferenceChoice Reference { get; set; } = ReferenceChoice.Auto;
    /// <summary>Default per-pixel difference threshold (0..255, on the largest colour channel after light blur).</summary>
    public int DiffThreshold { get; set; } = 28;
    /// <summary>Fit and remove a global gain/offset before diffing so a pure brightness/contrast edit does not light up the whole map.</summary>
    public bool NormalizePhotometry { get; set; } = true;
    /// <summary>Also run the scan engine's GeometricVerifier and report its verdict.</summary>
    public bool RunScanVerifier { get; set; } = true;
    /// <summary>Compute perceptual-hash distance and (when sizes match) SHA-256.</summary>
    public bool ComputeHashes { get; set; } = true;
    public string? Sha256A { get; set; }
    public string? Sha256B { get; set; }
    public int MaxMatchesShown { get; set; } = 200;
    /// <summary>Regions smaller than this share of the overlap are dropped.</summary>
    public double MinRegionFraction { get; set; } = 0.0004;
}
