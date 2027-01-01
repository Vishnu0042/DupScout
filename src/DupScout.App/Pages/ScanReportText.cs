using System.Text;
using DupScout.App.Services;
using DupScout.Core.Models;

namespace DupScout.App.Pages;

/// <summary>Plain-language "what was scanned and what was not" text for a finished scan (nothing is hidden from the user).</summary>
public static class ScanReportText
{
    static string Fam(string kind) => kind switch
    {
        "image" => "pictures", "video" => "videos", "audio" => "audio files", "document" => "documents", "archive" => "archives", _ => kind + " files"
    };

    public static string Build(ScanReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Files looked at: {Fmt.Number(r.Discovered)} (everything that passed your filters).");
        if (r.ExactCandidates > 0)
            sb.AppendLine($"Exact-copy check: {Fmt.Number(r.ExactCandidates)} files shared their size with another file; {Fmt.Number(r.FullyHashed)} were compared byte for byte (SHA-256). Files with a unique size cannot be exact copies, so they were not read.");
        else sb.AppendLine("Exact-copy check: no two files had the same size, so none could be exact copies.");
        foreach (var f in r.Families)
        {
            var parts = new List<string> { $"{Fmt.Number(f.Analyzed)} analysed" };
            if (f.FromCache > 0) parts.Add($"{Fmt.Number(f.FromCache)} reused from an earlier scan");
            if (f.Unreadable > 0) parts.Add($"{Fmt.Number(f.Unreadable)} could not be read as {Fam(f.Kind)} (damaged, empty or unsupported format; still checked for exact copies)");
            if (f.Failed > 0) parts.Add($"{Fmt.Number(f.Failed)} failed with an error");
            sb.AppendLine($"Similar {Fam(f.Kind)}: {Fmt.Number(f.Eligible)} unique files - " + string.Join(", ", parts) + ".");
        }
        if (r.Skipped.Count > 0)
        {
            sb.AppendLine().AppendLine("Not scanned, and why:");
            foreach (var (reason, n) in r.Skipped.OrderByDescending(x => x.Value)) sb.AppendLine($"  - {reason}: {Fmt.Number(n)}");
        }
        else sb.AppendLine().AppendLine("Nothing was skipped by your filters.");
        if (r.InaccessibleFolders > 0) sb.AppendLine($"Folders that could not be opened: {Fmt.Number(r.InaccessibleFolders)} (no permission, removed or offline).");
        if (r.Problems.Count > 0)
        {
            sb.AppendLine().AppendLine($"Problems ({Fmt.Number(r.Errors)} in total, first {Math.Min(10, r.Problems.Count)} shown):");
            foreach (var p in r.Problems.Take(10)) sb.AppendLine("  - " + p);
        }
        return sb.ToString().TrimEnd();
    }
}
