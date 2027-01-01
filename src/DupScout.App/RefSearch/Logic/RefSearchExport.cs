using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using DupScout.App.Results.Logic;
using DupScout.Core.Models;
using DupScout.Core.Search;

namespace DupScout.App.RefSearch.Logic;

/// <summary>Everything an export file contains.</summary>
public sealed record RefExportModel(
    FileRecord Reference, string ReferenceType, string AnalysisSupport, IReadOnlyList<string> Roots, IReadOnlyList<string> OptionsSummary,
    DateTime SearchedUtc, DateTime ExportedUtc, bool Cancelled, long FilesEnumerated, long ErrorCount, IReadOnlyList<string> Warnings,
    IReadOnlyList<RefMatch> Matches);

/// <summary>CSV (RFC 4180, formula-safe, via the shared CsvWriter) and JSON export of a reference search. Pure, unit-tested.</summary>
public static class RefSearchExport
{
    public static readonly string[] CsvColumns =
    {
        "Match type", "Relation", "Method", "Similarity score (0-100)", "Score meaning", "Status", "File path", "File name", "Folder",
        "Size (bytes)", "Format", "Resolution", "Duration (seconds)", "Modified (UTC)"
    };

    private static string Utc(DateTime d) => d.Ticks <= 0 ? "" : DateTime.SpecifyKind(d, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string ScoreNumber(double? score)
    {
        var p = UiFormat.ScorePercent(score);
        return p == null ? "" : p.TrimEnd('%');
    }

    public static string ToCsv(RefExportModel m)
    {
        var sb = new StringBuilder();
        void Row(params string?[] cells) { sb.Append(CsvWriter.Line(cells)); sb.Append("\r\n"); }
        Row("DupScout - find similar to file");
        Row("Reference file", m.Reference.Path);
        Row("Reference type", m.ReferenceType);
        Row("Reference size (bytes)", m.Reference.Size.ToString(CultureInfo.InvariantCulture));
        Row("Reference SHA-256", m.Reference.Sha256 ?? "");
        Row("What can be found", m.AnalysisSupport);
        Row("Searched locations", string.Join(" | ", m.Roots));
        Row("Options", string.Join("; ", m.OptionsSummary));
        Row("Searched at (UTC)", Utc(m.SearchedUtc));
        Row("Exported at (UTC)", Utc(m.ExportedUtc));
        Row("Result", m.Cancelled ? "PARTIAL - the search was cancelled" : "Complete");
        Row("Files looked at", m.FilesEnumerated.ToString(CultureInfo.InvariantCulture));
        Row("Files that could not be read", m.ErrorCount.ToString(CultureInfo.InvariantCulture));
        Row("Matches", m.Matches.Count.ToString(CultureInfo.InvariantCulture));
        if (m.Warnings.Count > 0) Row("Notes", string.Join(" | ", m.Warnings));
        Row();
        Row(CsvColumns);
        foreach (var x in m.Matches)
        {
            var f = x.File;
            Row(RefSearchText.ClassTitle(x.Class).Split(" (")[0], x.Relation, x.Method, ScoreNumber(x.Score), x.Score == null ? "" : RefSearchText.ScoreTooltip(x), x.Status,
                f.Path, f.Name, f.Folder, f.Size.ToString(CultureInfo.InvariantCulture), UiFormat.FormatName(f), UiFormat.Resolution(f.Meta),
                f.Meta?.DurationMs is long d ? (d / 1000.0).ToString("0.##", CultureInfo.InvariantCulture) : "", Utc(f.ModifiedUtc));
        }
        return sb.ToString();
    }

    public static string ToJson(RefExportModel m)
    {
        var doc = new
        {
            tool = "DupScout",
            kind = "find-similar-to-file",
            exportedUtc = Utc(m.ExportedUtc),
            searchedUtc = Utc(m.SearchedUtc),
            result = m.Cancelled ? "partial-cancelled" : "complete",
            reference = new
            {
                path = m.Reference.Path, name = m.Reference.Name, type = m.ReferenceType, sizeBytes = m.Reference.Size, sha256 = m.Reference.Sha256,
                modifiedUtc = Utc(m.Reference.ModifiedUtc), analysisSupport = m.AnalysisSupport,
            },
            locations = m.Roots,
            options = m.OptionsSummary,
            filesLookedAt = m.FilesEnumerated,
            filesThatCouldNotBeRead = m.ErrorCount,
            notes = m.Warnings,
            matchCount = m.Matches.Count,
            matches = m.Matches.Select(x => new
            {
                matchType = x.Class.ToString(),
                matchTypeText = RefSearchText.ClassTitle(x.Class),
                relation = x.Relation,
                method = x.Method,
                score = x.Score,
                scoreNote = x.Score == null ? null : RefSearchText.ScoreTooltip(x),
                status = x.Status,
                path = x.File.Path, name = x.File.Name, folder = x.File.Folder, sizeBytes = x.File.Size,
                format = UiFormat.FormatName(x.File), width = x.File.Meta?.Width, height = x.File.Meta?.Height,
                durationMs = x.File.Meta?.DurationMs, modifiedUtc = Utc(x.File.ModifiedUtc),
            }).ToList(),
        };
        return JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>Writes to a user-chosen path; the format follows the extension (.json => JSON, otherwise CSV with a BOM for Excel).</summary>
    public static void WriteFile(string path, RefExportModel m)
    {
        if (string.Equals(System.IO.Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
            File.WriteAllText(path, ToJson(m), new UTF8Encoding(false));
        else
            File.WriteAllText(path, ToCsv(m), new UTF8Encoding(true));
    }
}
