using System.Globalization;
using DupScout.Core.Compare;
using DupScout.Core.Models;

namespace DupScout.App.Results.Logic;

public sealed record QualityCell(string Text, bool IsWinner);

/// <summary>One property of the quality table. <see cref="Winner"/> is -1 when no copy is clearly better (or "better" is not meaningful for that row).</summary>
public sealed record QualityRow(string Label, IReadOnlyList<QualityCell> Cells, int Winner, string? Note)
{
    public bool HasNote => !string.IsNullOrEmpty(Note);
}

public sealed record QualityColumn(string Name, string Path, bool IsRecommended);

public sealed record QualityTableModel(IReadOnlyList<QualityColumn> Columns, IReadOnlyList<QualityRow> Rows);

/// <summary>Builds the "quality comparison" table (resolution, size, JPEG quality, sharpness, artefacts, metadata, integrity, dates) with the winner per row.</summary>
public static class QualityTable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static QualityTableModel Build(IReadOnlyList<FileQuality> files, string? recommendedPath)
    {
        var cols = files.Select(f => new QualityColumn(f.Name, f.Path, string.Equals(f.Path, recommendedPath, StringComparison.OrdinalIgnoreCase))).ToList();
        var rows = new List<QualityRow>();
        bool images = files.Count > 0 && files.All(f => f.Category == FileCategory.Image);

        QualityRow Row(string label, Func<FileQuality, string> text, Func<FileQuality, double?>? score = null, bool higherIsBetter = true,
            double minGap = 0, string? note = null)
        {
            int winner = -1;
            if (score != null)
            {
                var vals = files.Select(score).ToList();
                var known = vals.Where(v => v != null).Select(v => v!.Value).ToList();
                if (known.Count >= 2)
                {
                    double best = higherIsBetter ? known.Max() : known.Min();
                    double second = higherIsBetter ? known.Where(v => v != best).DefaultIfEmpty(best).Max() : known.Where(v => v != best).DefaultIfEmpty(best).Min();
                    int idx = vals.FindIndex(v => v != null && v.Value == best);
                    if (Math.Abs(best - second) > minGap && known.Count(v => v == best) == 1) winner = idx;
                }
            }
            return new QualityRow(label, files.Select((f, i) => new QualityCell(text(f), i == winner)).ToList(), winner, note);
        }

        if (images)
        {
            rows.Add(Row("Resolution", f => f.Width > 0 ? $"{f.Width}×{f.Height} ({f.Megapixels.ToString("0.0", Inv)} MP)" : "unknown",
                f => f.Width > 0 ? f.Megapixels : null, true, 0.05, "More pixels is only better if there is real detail in them (see the next row)."));
            rows.Add(Row("Real detail", f => f.Width <= 0 ? "unknown" : f.LikelyUpscaled ? "looks upscaled (estimate)" : f.EffectiveScale < 0.85 ? "soft (estimate)" : "full",
                f => f.Width > 0 ? f.EffectiveMegapixels : null, true, 0.05, "Estimate from picture detail; very soft photos can read as upscaled."));
        }
        rows.Add(Row("File size", f => UiFormat.Bytes(f.SizeBytes), null, true, 0, "A bigger file is not automatically better quality: it can be a bloated re-save."));
        rows.Add(Row("Format", f => string.IsNullOrWhiteSpace(f.Format) ? "unknown" : f.Format));
        if (images)
        {
            rows.Add(Row("JPEG quality", f => f.JpegQuality is int q ? (f.JpegQualityApproximate ? "about " : "") + q : "not a JPEG",
                f => f.JpegQuality, true, 3, "Measured from the file's compression tables."));
            rows.Add(Row("Sharpness", f => f.Sharpness is double s ? s.ToString("0.0", Inv) : "not measured",
                f => f.Sharpness, true, 0.8, "Comparable between copies of the same picture; indicative only for crops."));
            rows.Add(Row("Compression artefacts", f => f.Blockiness is double b ? (b < 0.08 ? "none visible" : b < 0.2 ? "slight" : "visible") + $" ({b.ToString("0.00", Inv)})" : "not measured",
                f => f.Blockiness, false, 0.05, "Block patterns left by JPEG compression; lower is better."));
            rows.Add(Row("Metadata", f => f.Exif.IsEmpty ? "none" : $"{f.Exif.Present} ({(int)Math.Round(f.MetadataCompleteness * 100)}%)",
                f => f.MetadataCompleteness, true, 0.1));
        }
        else
        {
            foreach (var name in files.SelectMany(f => f.Properties.Select(p => p.Name)).Distinct().Where(n => n != "File size" && n != "Format" && n != "Size").Take(8))
                rows.Add(Row(name, f => f.Properties.FirstOrDefault(p => p.Name == name)?.Value ?? "-"));
        }
        rows.Add(Row("Integrity", f => f.Integrity switch
        {
            IntegrityStatus.Ok => "OK", IntegrityStatus.NotChecked => "not checked", IntegrityStatus.Truncated => "cut short",
            IntegrityStatus.Corrupt => "damaged", _ => "unreadable",
        }, f => f.Eligible ? 1 : 0, true, 0.5, null));
        rows.Add(Row("Modified", f => UiFormat.Date(f.ModifiedUtc), f => f.ModifiedUtc.Ticks, false, TimeSpan.FromMinutes(1).Ticks,
            "The earliest date is shown as the winner because originals are usually older; copies often get a newer date."));
        rows.Add(Row("Quality points", f => f.Score.ToString("0.0", Inv), f => f.Score, true, 1.0,
            "DupScout's own sum of the rows above (see 'Why this copy' for the breakdown). A guide, not a verdict."));
        return new QualityTableModel(cols, rows);
    }
}
