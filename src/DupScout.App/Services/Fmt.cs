using System.Globalization;
using DupScout.Core.Models;

namespace DupScout.App.Services;

/// <summary>Human readable formatting helpers shared by all pages.</summary>
public static class Fmt
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    public static string Bytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        double v = bytes; int u = 0;
        while (v >= 1024 && u < Units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes} B" : v >= 100 ? $"{v:0} {Units[u]}" : v >= 10 ? $"{v:0.#} {Units[u]}" : $"{v:0.##} {Units[u]}";
    }

    public static string Number(long n) => n.ToString("N0", CultureInfo.CurrentCulture);

    public static string Duration(TimeSpan t)
    {
        if (t.TotalSeconds < 1) return "< 1 s";
        if (t.TotalMinutes < 1) return $"{(int)t.TotalSeconds} s";
        if (t.TotalHours < 1) return $"{(int)t.TotalMinutes} min {t.Seconds} s";
        if (t.TotalDays < 1) return $"{(int)t.TotalHours} h {t.Minutes} min";
        return $"{(int)t.TotalDays} d {t.Hours} h";
    }

    public static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    /// <summary>Relative or absolute local time for a UTC timestamp.</summary>
    public static string When(DateTime utc)
    {
        var local = utc.ToLocalTime();
        var age = DateTime.Now - local;
        if (age.TotalMinutes < 1) return "just now";
        if (age.TotalHours < 1) return $"{(int)age.TotalMinutes} min ago";
        if (local.Date == DateTime.Today) return "today " + local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Date == DateTime.Today.AddDays(-1)) return "yesterday " + local.ToString("t", CultureInfo.CurrentCulture);
        return local.ToString("g", CultureInfo.CurrentCulture);
    }

    public static string Absolute(DateTime utc) => utc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    /// <summary>Shortens a path by replacing the middle with an ellipsis.</summary>
    public static string TrimMiddle(string? path, int max = 90)
    {
        if (string.IsNullOrEmpty(path) || path.Length <= max) return path ?? "";
        int keep = (max - 3) / 2;
        return path[..keep] + "..." + path[^(max - 3 - keep)..];
    }

    public static string CategoryName(FileCategory c) => c switch
    {
        FileCategory.Image => "Images",
        FileCategory.Video => "Videos",
        FileCategory.Audio => "Audio",
        FileCategory.Document => "Documents",
        FileCategory.Archive => "Archives",
        _ => "Other files",
    };

    public static string StageName(ScanStage s) => s switch
    {
        ScanStage.Enumerating => "Finding files",
        ScanStage.Fingerprinting => "Quick fingerprints",
        ScanStage.Hashing => "Comparing contents",
        ScanStage.Analyzing => "Looking for similar files",
        ScanStage.Matching => "Matching similar files",
        ScanStage.Saving => "Saving results",
        ScanStage.Done => "Finished",
        ScanStage.Cancelled => "Stopped",
        ScanStage.Failed => "Problem",
        _ => "Getting ready",
    };

    public static string ScanRoots(string roots, int max = 2)
    {
        var parts = roots.Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= max) return string.Join(", ", parts);
        return string.Join(", ", parts.Take(max)) + $" +{parts.Length - max} more";
    }

    public static string FriendlyStatus(string status) => status switch
    {
        "Completed" => "Completed",
        "Cancelled" => "Stopped early",
        "Failed" => "Did not finish",
        "Running" => "Interrupted",
        _ => status,
    };
}
