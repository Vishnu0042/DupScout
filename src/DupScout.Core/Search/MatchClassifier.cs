using DupScout.Core.Models;

namespace DupScout.Core.Search;

/// <summary>
/// Maps an analyzer's pair (relation + score) to a user-facing MatchClass. Conservative by design: anything the
/// analyzers label generically ("Similar") or with a weak score goes to NeedsVerification, never above.
/// All thresholds live here so calibration against the accuracy dataset changes one file.
/// Scores are algorithm-specific closeness measures, NOT probabilities; ScoreNote says what each one means.
/// </summary>
public static class MatchClassifier
{
    public const int ImageEquivalentMaxHamming = 4;   // of 64 pHash bits
    public const int ImageSimilarMaxHamming = 8;
    public const double AvEquivalentMinScore = 0.90;  // audio bit-agreement / video frame agreement for "same content, re-encoded"

    public const double DocSimilarMinScore = 0.70;     // 5-word-shingle Jaccard; ~3% of words edited gives ~0.75
    public const double TrimHighlySimilarMinKept = 0.80; // shorter file is at least this fraction of the longer one's duration

    /// <param name="keptFraction">For audio/video: shorter duration / longer duration when both are known (how much of the longer file the shorter one still covers).</param>
    public static (MatchClass Class, string ScoreNote) Classify(string kind, SimilarPair p, double? keptFraction = null)
    {
        MatchClass Trim() => keptFraction is >= TrimHighlySimilarMinKept ? MatchClass.HighlySimilar : MatchClass.PartialContent;
        double? s = p.Score;
        switch (kind)
        {
            case "image":
            {
                int d = s is double v ? (int)Math.Round((1 - v) * 64) : 64;
                var note = $"Image hash closeness {(s ?? 0) * 100:0}% (about {d} of 64 hash bits differ). A closeness measure for this algorithm, not the probability of being a duplicate.";
                var cls = p.Relation switch
                {
                    "Resized" or "Re-compressed / edited" => d <= ImageEquivalentMaxHamming ? MatchClass.ContentEquivalent : d <= ImageSimilarMaxHamming ? MatchClass.HighlySimilar : MatchClass.NeedsVerification,
                    "Rotated" or "Mirrored" => d <= ImageEquivalentMaxHamming ? MatchClass.HighlySimilar : MatchClass.NeedsVerification,
                    "Cropped" => d <= ImageSimilarMaxHamming + 2 ? MatchClass.PartialContent : MatchClass.NeedsVerification,
                    _ => MatchClass.NeedsVerification
                };
                return (cls, note);
            }
            case "document":
                return (p.Relation switch
                {
                    "Same text content" => MatchClass.ContentEquivalent,
                    "Minor modifications" => MatchClass.HighlySimilar,
                    "Similar text" => (s ?? 0) >= DocSimilarMinScore ? MatchClass.HighlySimilar : MatchClass.NeedsVerification,
                    _ => MatchClass.NeedsVerification
                }, $"Shared word-sequence estimate {(s ?? 0) * 100:0}% (MinHash over 5-word shingles). Not a probability.");
            case "archive":
                return (p.Relation switch
                {
                    "Same contents, different archive" => MatchClass.ContentEquivalent,
                    "Overlapping contents" => MatchClass.PartialContent,
                    _ => MatchClass.NeedsVerification
                }, $"Share of identical member files {(s ?? 0) * 100:0}% (size + CRC). Not a probability.");
            case "audio":
                return (p.Relation switch
                {
                    "Re-encoded" or "Different quality" or "Same audio, different metadata" => (s ?? 0) >= AvEquivalentMinScore ? MatchClass.ContentEquivalent : MatchClass.HighlySimilar,
                    "Trimmed" => Trim(),
                    _ => MatchClass.NeedsVerification
                }, $"Audio fingerprint agreement {(s ?? 0) * 100:0}% of bits (first 60 s). Not a probability.");
            case "video":
                return (p.Relation switch
                {
                    "Re-encoded" or "Resized" => (s ?? 0) >= AvEquivalentMinScore ? MatchClass.ContentEquivalent : MatchClass.HighlySimilar,
                    "Trimmed" or "Trimmed/edited" => Trim(),
                    _ => MatchClass.NeedsVerification
                }, $"{(s ?? 0) * 100:0}% of sampled frames agree. Not a probability.");
            default:    // image-embed (AI model) and anything new: never trusted beyond "check it yourself"
                return (MatchClass.NeedsVerification, $"Model-dependent closeness {(s ?? 0):0.000}. Not a probability.");
        }
    }

    public static string MethodFor(string kind) => kind switch
    {
        "image" => "perceptual hashes (pHash+dHash+aHash+wavelet)", "document" => "text fingerprint (MinHash)", "archive" => "member list (size+CRC)",
        "audio" => "audio fingerprint", "video" => "sampled frame hashes", "image-embed" => "ONNX embedding (cosine)", _ => kind
    };
}
