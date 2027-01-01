using System.Globalization;
using DupScout.Core.Models;

namespace DupScout.App.Results.Logic;

/// <summary>Pure formatting helpers shared by the results, compare and quarantine UI (no WPF types).</summary>
public static class UiFormat
{
    public static string Bytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes; int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes} B" : string.Create(CultureInfo.CurrentCulture, $"{v:0.#} {units[u]}");
    }

    public static string Duration(long? ms)
    {
        if (ms == null || ms < 0) return "";
        var t = TimeSpan.FromMilliseconds(ms.Value);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    public static string Resolution(FileMeta? m) =>
        m?.Width is > 0 && m.Height is > 0 ? $"{m.Width}×{m.Height}" : "";

    public static string Date(DateTime utc)
    {
        if (utc.Ticks <= 0) return "";
        return DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
    }

    /// <summary>Upper-case format label such as "JPG" from an extension (".jpg"), or the analyzer-provided format.</summary>
    public static string FormatName(FileRecord f)
    {
        if (!string.IsNullOrWhiteSpace(f.Meta?.Format)) return f.Meta!.Format!;
        return f.Extension.Length > 1 ? f.Extension.TrimStart('.').ToUpperInvariant() : "";
    }

    /// <summary>Format name without the size the analyzer appends ("JPEG 1400x1114" becomes "JPEG").</summary>
    public static string CleanFormat(FileRecord f)
    {
        var s = FormatName(f);
        var i = s.IndexOf(' ');
        if (i > 0 && System.Text.RegularExpressions.Regex.IsMatch(s[(i + 1)..], @"^\d+\s*[x×]\s*\d+$")) return s[..i];
        return s;
    }

    public static string CategoryName(FileCategory c) => c switch
    {
        FileCategory.Image => "Images", FileCategory.Video => "Videos", FileCategory.Audio => "Audio",
        FileCategory.Document => "Documents", FileCategory.Archive => "Archives", _ => "Other files"
    };

    public static string KindName(GroupKind k) => k switch
    {
        GroupKind.Exact => "Exact duplicates", GroupKind.SimilarImage => "Similar images", GroupKind.SimilarVideo => "Similar videos",
        GroupKind.SimilarAudio => "Similar audio", GroupKind.SimilarDocument => "Similar documents", _ => "Similar archives"
    };

    /// <summary>Algorithm-specific similarity as text, only when the algorithm defined a score. Scores up to 1 are fractions; above 1 are percents.</summary>
    public static string? ScorePercent(double? score)
    {
        if (score == null || double.IsNaN(score.Value)) return null;
        double p = score.Value <= 1.0 ? score.Value * 100 : score.Value;
        return Math.Clamp(Math.Round(p), 0, 100).ToString("0", CultureInfo.InvariantCulture) + "%";
    }

    public static string ScoreKindWord(GroupKind k) => k switch
    {
        GroupKind.SimilarImage => "hash similarity", GroupKind.SimilarVideo => "frame-hash similarity",
        GroupKind.SimilarAudio => "fingerprint similarity", GroupKind.SimilarDocument => "text similarity", _ => "similarity"
    };

    public const string ScoreTooltip =
        "An algorithm-specific similarity score. It is NOT a probability that the files are the same, " +
        "and the same number from different methods is not comparable. Always look at the files before deciding.";

    /// <summary>
    /// Where a file would be restored to: the original path, or the same name with the "(restored N)" suffix
    /// the quarantine service uses when something already exists there (never overwritten).
    /// </summary>
    public static string RestoreTarget(string original, Func<string, bool> exists)
    {
        if (!exists(original)) return original;
        var dir = System.IO.Path.GetDirectoryName(original) ?? "";
        var name = System.IO.Path.GetFileNameWithoutExtension(original);
        var ext = System.IO.Path.GetExtension(original);
        for (int i = 1; ; i++)
        {
            var p = System.IO.Path.Combine(dir, $"{name} (restored {i}){ext}");
            if (!exists(p)) return p;
        }
    }
}
