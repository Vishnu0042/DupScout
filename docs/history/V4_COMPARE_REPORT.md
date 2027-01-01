# DupScout 4.0 - Core compare + file-quality engine

Namespace `DupScout.Core.Compare` (`src/DupScout.Core/Compare/**`, new files only). No new NuGet packages (OpenCvSharp and WIC were already there; EXIF is read by a 120-line TIFF/IFD walker).
Everything is a pure, thread-safe function returning plain data (BGRA32 `byte[]`, widths/heights, metadata). No WPF types in any signature.

Only edit outside the new folder: `Scanning/KeeperSuggester.cs` got one new method, `ApplyDeep` (existing API and behaviour unchanged).

## Public API (what the compare window calls)

```csharp
// A) pair comparison
ImageComparison ImageComparer.Compare(string pathA, string pathB, CompareOptions? o = null, CancellationToken ct = default);
// never throws on bad files (comparison.Ok == false, .Error); throws OperationCanceledException on cancel

class ImageComparison {
  string? Error; bool Ok;
  int WidthA, HeightA, WidthB, HeightB; long SizeA, SizeB; string FormatA, FormatB;     // REAL dimensions
  char Reference;                       // 'A' or 'B' : whose frame everything is drawn in
  int RefWidth, RefHeight;              // reference NATIVE pixels (all rectangles are in these units)
  int FrameWidth, FrameHeight; double FrameScale;   // aligned bitmaps: <= MaxWorkSide (2048), FrameScale = frame px per native px
  byte[] ReferenceBgra, OtherAlignedBgra, OverlapMask;   // frame-sized; other has alpha 0 where it does not cover the reference
  DetectedTransform Transform;          // Kind, AngleDegrees, Scale, CropRect, Quad, Mirrored, Matrix(3x3), Basis(Measured|Estimated), Description, Inliers
  double Ssim, Mae, Psnr, OverlapFraction, OtherCoverage;  float[] SsimMap; int SsimWidth, SsimHeight;
  double PhotometricGain, PhotometricOffset; bool PhotometricCorrected;
  byte[] DiffMap;                       // frame-sized 0..255
  DiffAnalysis Diff;                    // at CompareOptions.DiffThreshold: Mask(0/255 frame), Regions, ChangedFraction
  IReadOnlyList<MatchPair> Matches;     // <= 200 keypoint pairs, native coords of A and B, Inlier flag, Distance
  int TotalMatches, InlierMatches;
  IReadOnlyList<EvidenceLine> Evidence; // ordered; each {Kind Measured|Estimated, Code, Text, Effect}
  MatchStrength Strength;               // Weak | Moderate | Strong | ByteIdentical   (+ StrengthSummary sentence)
  double ElapsedMs; IReadOnlyDictionary<string,double> StageMs;
  // quick re-threshold, no recomputation (~10-40 ms at 2000x1500):
  DiffAnalysis Analyze(int threshold, double? minRegionFraction = null);
  byte[] RenderHeatmap(int amplify = 4, bool opaque = false);   // BGRA, transparent where no overlap / noise floor
  byte[] RenderMask(DiffAnalysis a, ...); byte[] RenderSsimMap(); byte[] BlendOverlay(double opacity);
  RectD Normalize(RectD r);             // reference-native rect -> 0..1
}
record ChangedRegion(RectD Rect /*ref native px*/, double AreaFraction, double MeanDifference, bool LikelyWatermark /*ESTIMATE*/, string? Location);

// B) quality / keeper
GroupAssessment QualityAssessor.Assess(IReadOnlyList<FileRecord> members, QualityOptions? o = null, CancellationToken ct = default);
class GroupAssessment { IReadOnlyList<FileQuality> Files /*best first*/; KeeperRecommendation Recommendation; double ElapsedMs; }
class FileQuality { FileId, Path, Width, Height, Megapixels, SizeBytes, BytesPerPixel, Format, JpegQuality?, JpegQualityApproximate, Sharpness?, Noise?, Blockiness?,
                    EffectiveScale, EffectiveMegapixels, LikelyUpscaled, Exif(Make, Model, DateTaken, Software, Orientation, HasGps, Completeness, Present),
                    Integrity(Ok|Truncated|Corrupt|Unreadable|NotChecked), IntegrityDetail, CreatedUtc, ModifiedUtc, NameHints, Properties(display rows),
                    Criteria[ {Id, Label, Points, MaxPoints, Detail} ], Score, Rank, Eligible }
class KeeperRecommendation { long? KeepFileId; string? KeepPath; KeeperConfidence Confidence /*Clear|Slight|Tie*/; string Headline;
                    Reasons[]; Caveats[]; Others[ {FileId, Path, Reasons[]} ]  /*per-file "why not"*/; Ranking[ {FileId, Path, Rank, Score} ]; double Margin; }
KeeperRecommendation? KeeperSuggester.ApplyDeep(DuplicateGroup g, CancellationToken ct = default);   // marks IsSuggestedKeeper/KeeperReason like Apply()

// C) non-image
TextDiffResult TextCompare.Diff(IReadOnlyList<string> a, IReadOnlyList<string> b, int maxLines = 20000, int maxEdits = 2500, CancellationToken ct = default);
TextDiffResult TextCompare.Compare(string pathA, string pathB);  string[]? TextCompare.LoadLines(string path);  double TextCompare.SameLineFraction(TextDiffResult r);
IReadOnlyList<MediaInfoRow> MediaInfoCompare.Compare(FileRecord a, FileRecord b);   // {Property, ValueA, ValueB, Better: A|B|Same|Unknown, Note}
```
`KeepFileId` is `FileRecord.Id`; callers that build ad-hoc records with Id 0 should use `KeepPath`.
The App's `LineDiff` is untouched; `TextCompare.Diff` is a port (a test asserts the two give identical rows).

## What is measured and what is estimated

| Statement | Basis |
|---|---|
| SHA-256 identical / sizes differ | Measured (SHA only when file sizes match, or when `Sha256A/B` are passed in) |
| Perceptual-hash distance n/64 | Measured (existing `ImageHashing`, canonical orientation; labelled "not meaningful" for crops/rotations) |
| ORB matches / RANSAC inliers | Measured (own ORB 3000 features at <= 960 px, ratio test 0.78, RANSAC similarity or homography; mirrored B tried when the normal fit fails) |
| Scan verifier line | Measured (existing `GeometricVerifier.Compare`, run concurrently; option `RunScanVerifier`) |
| Rotation angle, scale, mirror, crop rect, quad, perspective | Measured when an RANSAC model was accepted (>=16 similarity / >=24 homography inliers, >=30% inlier ratio, spread over the overlap, sane overlap). The homography is only used if it has >=12% more inliers than the similarity AND differs from it by >=1% of the diagonal |
| Plain-stretch alignment | **Estimated** (used only when no model fits; kept as "Resize/Identity" only if the stretched pixels then agree, otherwise `Kind = Unaligned`) |
| SSIM, MAE, PSNR, difference map, changed regions, overlap | Measured on the aligned overlap |
| Brightness gain/offset | Measured (least squares over the overlap, removed before diffing; SSIM/MAE stay uncorrected) |
| Watermark / logo box | **Estimated** (compact changed region touching an edge/corner while < 22% of the overlap changed; at most 2; evidence text starts with "Estimate:") |
| "Weak evidence ..." line | Estimated interpretation |
| Quality: pixel dims, size, bytes/pixel, format, JPEG quality, Blockiness, Sharpness, EXIF, truncation (missing EOI / PNG IEND), decode success, dates | Measured |
| Quality: LikelyUpscaled / EffectiveScale, "re-save of a lower-quality copy", filename hints | **Estimated** (and worded as such) |

`MatchStrength` comes from measured data only: ByteIdentical (SHA) > Strong (pixel structure verified on the aligned overlap with the scan's block test; stricter when the overlap is < 60%) > Moderate (scan verifier passed or pixels agree partly) > Weak (says so, in the evidence list). No similarity percentage is ever the proof; AI/semantic similarity is not used anywhere.

Orientation: `BitmapImage` does not apply EXIF orientation, so a phone photo and its pixel-rotated copy are reported as a measured 90 degree rotation.

## How the quality score works (all public in `FileQuality.Criteria`)

Image points (higher is better): Resolution of *real detail* 30 (`EffectiveMegapixels` relative to the group best, log-scaled), Sharpness 15 (Sobel gradient RMS at a size every member can reach without upscaling), Compression/artefacts 18 (JPEG quality from the quantisation tables mapped 30..95 -> 0..1, times `1 - 0.75 * penalty` where the penalty is the 8x8 blockiness *relative to the group's cleanest member*), Metadata 12 (date 0.35, camera 0.30, GPS 0.15, exposure 0.10, orientation 0.05, lens 0.05), Name/location hints -8..+4 (WhatsApp, "copy", "(1)", edited/resized/thumb, camera names; folder hints only when the members are in different folders), Earliest date 4, Upscale penalty -8.

* Largest never wins by itself: a q100 re-save of a q25 JPEG is larger, has a high quantisation "quality" but 5-7x the blockiness, so it loses (test).
* Upscaled never wins: a 2x bicubic upscale has no energy beyond half of its pixel grid -> `EffectiveScale 0.5`, `LikelyUpscaled`, resolution counted at its real detail, extra penalty, and the reason reads "Native resolution: the 1800x1200 copy is an upscaled version...".
* Damaged files (EOI missing, PNG IEND missing, decoder failure, unreadable) are `Eligible == false`, rank last, are never the keeper, and get a "Damaged: ..." why-not. If every file is damaged `KeepFileId` is null.
* Confidence: margin >= 10 points Clear, >= 4 Slight, else Tie. If a runner-up beats the winner by >= 35% of a major criterion's weight (resolution, sharpness, compression, metadata) Clear is capped to Slight and a "Criteria disagree:" caveat is added; two conflicts with a margin < 15 give Tie. Byte-identical members (equal `FileRecord.Sha256`) are always Tie.
* The full ranking is always returned so the user can override. Ties are broken deterministically (score, earliest date, shorter name, path).
* Non-images use the stored `FileMeta` (no new decode): video resolution/bitrate/duration, audio bitrate or lossless/duration/tags, documents text length/pages/latest modified. Caveats say that cross-codec bitrates and "latest edition" are approximations.

`KeeperSuggester.Apply` (cheap, used by the scan) is unchanged; call `ApplyDeep` on demand (compare window / review page). It decodes the members, so do not call it for every group of a scan.

## Performance (this machine, i7-13645HX, Release build; synthetic images, WIC decode)

| Operation | Time |
|---|---|
| `Compare` 12 MP vs 6 MP (resize; warm) | about 0.6-0.75 s (decode 100, detect 120, align 25-50, ssim+diff 200 in parallel, regions 100) |
| `Compare` 48 MP vs 24 MP | about 2.1 s, working set +197 MB (never holds a native 48 MP bitmap: header + DCT-scaled decodes) |
| `Compare`, 1200x800 pairs | 0.3-0.5 s |
| `ImageComparison.Analyze(threshold)` | 10-40 ms at 2000x1500 (reduced-size connected components) |
| `QualityAssessor.Assess` 10 x 12 MP JPEG | about 0.9-1.1 s with 4 decoders (about 100 ms decode + 10 ms grey + 10 ms blockiness + 35 ms detail per image); Debug build is about 1.5x slower |
| `Assess` of 2 small images | 100-150 ms |

Memory: `Assess` keeps one grey bitmap (<= 36 MP native, half-size decode above that, which skips the native-grid metrics) plus a 1024 px grey copy per image in flight (`QualityOptions.MaxParallelism`, default 4). Compare keeps detection images (<= 960 px) then the two frames (<= 2048); an `ImageComparison` itself is about 30 MB at the default frame size (drop it when the window closes).

## Known limits

* Alignment finds crops down to roughly 15% of the reference area; smaller crops, heavy overlays, strong perspective (> about 10%) or very flat images fall back to the estimated stretch and are then reported `Unaligned`/Weak instead of guessed.
* The effective-detail (upscale) test is calibrated on synthetic textures: reliable for >= 1.7x upscales (2x and 3x are caught), borderline at 1.5x, blind below 1.25x. A very soft (blurred) photo also reads as "little real detail"; the wording says "upscaled or very soft" and it is an estimate. Thresholds are constants in `ImageProbe` (see `DetailCalibrationTests` for the numbers). Not tuned on any real photo set.
* JPEG quality from quantisation tables is exact for standard (libjpeg-style) tables; camera/Photoshop tables are approximate and flagged. Blockiness is group-relative for scoring; it is meaningless on resized images (grid destroyed) and on images decoded at half size (> 36 MP; reported null).
* Sharpness across different crops/aspect ratios is only indicative (caveat added). EXIF is read from JPEG APP1; for other formats only the WIC metadata (camera, date, application) is used (no GPS).
* SSIM is computed at <= 1280 px on the longest side (`MaxSsimSide`), the map is enlarged on render; MAE/PSNR/diff use the full frame (<= 2048). The diff map uses a 5x5 blur so 1 px mis-registration and JPEG noise do not light it up.
* The compare is for two images; the caller decides which pairs to compare (e.g. the keeper vs each other member).

## Tests (`tests/DupScout.Tests/Compare/*`, synthetic images generated with OpenCvSharp, written to a temp dir, deterministic seeds)

`ImageComparerTests` (24): byte-identical, PNG vs JPEG re-save, resize 62% and 30%, argument swap keeps the larger as reference, crop rects within 3% (two crops), rotation within 1.5 degrees (8, -5, 30), 90 degree turn, mirror, crop+downscale, mild perspective, watermark region highlighted but only "Estimate", different photos flagged Weak, brightness edit, re-thresholding + speed, heatmap/overlay/SSIM render sizes and transparency, match list capped/native coordinates, featureless pair -> Estimated/Unaligned, unreadable file, cancellation, determinism + thread safety, 12 MP timing, 48 MP memory budget.
`QualityAssessorTests` (14): higher resolution wins with numbers, bloated re-save loses, upscaled loses to native, EXIF-rich beats stripped, truncated/corrupt never recommended (and null when all damaged), byte-identical Tie, conflicting criteria never Clear, WhatsApp name loses, earliest credit but newest does not win, score = sum of criteria + order-independence, JPEG quality and EXIF reader on real encoder output, 10 x 12 MP timing, video/audio/document scoring.
`NonImageCompareTests` (5): text diff (equals the App's `LineDiff` row for row) + bounds + file loading, media-info rows, `KeeperSuggester.ApplyDeep`.
`DetailCalibrationTests` (1): prints the ratios behind the upscale estimate.
