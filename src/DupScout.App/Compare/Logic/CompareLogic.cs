using System.Globalization;
using DupScout.App.Results.Logic;
using DupScout.Core.Compare;

namespace DupScout.App.Compare;

/// <summary>The views of the image compare window.</summary>
public enum ImageMode { SideBySide, Overlay, Heatmap, Regions, PixelDiff, Ssim, Matches, Alignment }

/// <summary>Pure rules for the image compare window (no WPF types besides BadgeKind).</summary>
public static class CompareModes
{
    /// <summary>Same limit as the viewer's zoom state (ZoomPanState.MaxZoom).</summary>
    public const double MaxZoom = 64;

    public static string Label(ImageMode m) => m switch
    {
        ImageMode.SideBySide => "Side by side", ImageMode.Overlay => "Overlay", ImageMode.Heatmap => "Difference",
        ImageMode.Regions => "Regions", ImageMode.PixelDiff => "Pixels", ImageMode.Ssim => "Structure",
        ImageMode.Matches => "Matches", _ => "Alignment",
    };

    public static string Hint(ImageMode m) => m switch
    {
        ImageMode.SideBySide => "Both real files, zoom and pan together. Scroll to zoom, drag to pan, double-click to fit.",
        ImageMode.Overlay => "B laid over A after alignment. Move the slider or blink between them.",
        ImageMode.Heatmap => "Where the two pictures differ after alignment: dark = same, bright = very different.",
        ImageMode.Regions => "The areas that changed, outlined. Click one in the list to zoom to it.",
        ImageMode.PixelDiff => "Every pixel that differs by more than the threshold. Raise it to ignore small compression noise.",
        ImageMode.Ssim => "Structural similarity map: green = same structure, red = different.",
        ImageMode.Matches => "Local details found in both pictures. Green lines agree on one alignment, red ones do not.",
        _ => "How the second picture sits inside the first: crop outline, rotated corners, mirroring.",
    };

    /// <summary>Whether the mode has anything to show for this result. Side by side always works; the others need a finished comparison.</summary>
    public static bool IsAvailable(ImageMode m, ImageComparison? c)
    {
        if (m == ImageMode.SideBySide) return true;
        if (c == null || !c.Ok) return false;
        return m switch
        {
            ImageMode.Matches => c.Matches.Count > 0,
            ImageMode.Alignment => c.Transform.Kind != TransformKind.Unaligned,
            ImageMode.Heatmap or ImageMode.Overlay or ImageMode.Regions or ImageMode.PixelDiff or ImageMode.Ssim => c.OverlapFraction > 0,
            _ => true,
        };
    }

    public static string? UnavailableReason(ImageMode m, ImageComparison? c)
    {
        if (c == null) return "The pictures are still being analysed.";
        if (!c.Ok) return c.Error ?? "These pictures could not be compared.";
        return m switch
        {
            ImageMode.Matches when c.Matches.Count == 0 => "No matching local details were found, so there is nothing to draw. That is itself a sign the pictures are not closely related.",
            ImageMode.Alignment when c.Transform.Kind == TransformKind.Unaligned => "The pictures could not be aligned with confidence, so no outline is drawn rather than guessing.",
            _ when c.OverlapFraction <= 0 => "The pictures do not overlap after alignment.",
            _ => null,
        };
    }

    /// <summary>Zoom for the slider (log scale) and back.</summary>
    public static double SliderToZoom(double v) => Math.Pow(2, v);
    public static double ZoomToSlider(double z) => Math.Log2(Math.Max(1e-3, z));

    /// <summary>Normalised (0..1) centre and the zoom needed so the rectangle fills <paramref name="fill"/> of a pane (relative to fit).</summary>
    public static (double Zoom, double Cx, double Cy) FocusOn(double nx, double ny, double nw, double nh, double imageAspect, double paneAspect, double fill = 0.7)
    {
        nw = Math.Max(nw, 0.005); nh = Math.Max(nh, 0.005);
        // at zoom 1 the image fits the pane: fraction of the pane width/height covered by the image
        double fitW = imageAspect >= paneAspect ? 1.0 : imageAspect / paneAspect;
        double fitH = imageAspect >= paneAspect ? paneAspect / imageAspect : 1.0;
        double zx = fill / (nw * fitW), zy = fill / (nh * fitH);
        return (Math.Clamp(Math.Min(zx, zy), 1, MaxZoom), nx + nw / 2, ny + nh / 2);
    }
}

public sealed record EvidenceItem(string Tag, bool IsMeasured, string Text, BadgeKind Kind, string Glyph);

public sealed record FindingsModel(string StrengthWord, BadgeKind StrengthKind, string StrengthSummary, string TransformText, string TransformTag, bool TransformMeasured,
    string SsimText, string OverlapText, string DifferenceText, IReadOnlyList<EvidenceItem> Evidence, bool IsWeak, string? WeakExplanation);

/// <summary>Turns an <see cref="ImageComparison"/> into the plain-English "What we found" panel. Every line is tagged Measured or Estimate; a score is never offered as proof.</summary>
public static class Findings
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string StrengthWord(MatchStrength s) => s switch
    {
        MatchStrength.ByteIdentical => "Byte-identical", MatchStrength.Strong => "Strong evidence",
        MatchStrength.Moderate => "Moderate evidence", _ => "Weak evidence",
    };

    public static BadgeKind StrengthKind(MatchStrength s) => s switch
    {
        MatchStrength.ByteIdentical or MatchStrength.Strong => BadgeKind.Success,
        MatchStrength.Moderate => BadgeKind.Info, _ => BadgeKind.Caution,
    };

    public static FindingsModel Describe(ImageComparison c)
    {
        var t = c.Transform;
        string tag = t.Basis == EvidenceKind.Measured ? "Measured" : "Estimate";
        string transform = string.IsNullOrWhiteSpace(t.Description) ? "No relation between the pictures could be established." : t.Description;
        var ev = c.Evidence.Select(e => new EvidenceItem(e.Kind == EvidenceKind.Measured ? "Measured" : "Estimate", e.Kind == EvidenceKind.Measured,
            e.Text, e.Effect switch { EvidenceEffect.Supports => BadgeKind.Success, EvidenceEffect.Against => BadgeKind.Danger, EvidenceEffect.Weak => BadgeKind.Caution, _ => BadgeKind.Neutral },
            e.Effect switch { EvidenceEffect.Supports => "", EvidenceEffect.Against => "", EvidenceEffect.Weak => "", _ => "" })).ToList();
        bool weak = c.Strength == MatchStrength.Weak;
        string ssim = double.IsNaN(c.Ssim) ? "not measured" : $"{c.Ssim.ToString("0.000", Inv)} (1.0 = same structure)";
        string overlap = $"{(c.OverlapFraction * 100).ToString("0", Inv)}% of the reference picture is covered by the other";
        string diff = c.Diff == null ? "" : $"{(c.Diff.ChangedFraction * 100).ToString("0.0", Inv)}% of the overlap differs at threshold {c.Diff.Threshold}; {c.Diff.Regions.Count} changed region{(c.Diff.Regions.Count == 1 ? "" : "s")}";
        string? why = weak
            ? "These two pictures are only weakly related. No reliable alignment was found, so DupScout cannot show they are the same photo. " +
              "They may be different photos of a similar scene, or edited so heavily that nothing can be matched. Look at both before deciding."
            : null;
        return new FindingsModel(StrengthWord(c.Strength), StrengthKind(c.Strength), c.StrengthSummary, transform, tag, t.Basis == EvidenceKind.Measured,
            ssim, overlap, diff, ev, weak, why);
    }

    /// <summary>Which of the two files is the reference frame (the larger one unless chosen otherwise).</summary>
    public static string ReferenceText(ImageComparison c) =>
        $"Everything is drawn in picture {c.Reference} ({(c.Reference == 'A' ? c.WidthA : c.WidthB)}×{(c.Reference == 'A' ? c.HeightA : c.HeightB)}), the larger of the two.";
}
