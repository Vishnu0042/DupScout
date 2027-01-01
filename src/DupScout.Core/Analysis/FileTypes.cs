using DupScout.Core.Models;

namespace DupScout.Core.Analysis;

/// <summary>Extension -> category map. Unknown extensions are Other (exact-hash duplicate detection only).</summary>
public static class FileTypes
{
    public static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase)
    { ".jpg", ".jpeg", ".jfif", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif", ".avif", ".ico", ".jxr", ".wdp",
      ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".rw2", ".raf", ".pef", ".srw" };
    public static readonly HashSet<string> Videos = new(StringComparer.OrdinalIgnoreCase)
    { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v", ".flv", ".mpg", ".mpeg", ".ts", ".m2ts", ".3gp" };
    public static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase)
    { ".mp3", ".wav", ".flac", ".aac", ".m4a", ".ogg", ".oga", ".wma", ".opus", ".aiff", ".aif" };
    public static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
    { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".rtf", ".odt", ".ods", ".odp", ".csv", ".epub", ".md" };
    public static readonly HashSet<string> Archives = new(StringComparer.OrdinalIgnoreCase)
    { ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".tbz2", ".txz" };

    public static FileCategory Classify(string extLowerWithDot)
    {
        if (Images.Contains(extLowerWithDot)) return FileCategory.Image;
        if (Videos.Contains(extLowerWithDot)) return FileCategory.Video;
        if (Audio.Contains(extLowerWithDot)) return FileCategory.Audio;
        if (Documents.Contains(extLowerWithDot)) return FileCategory.Document;
        if (Archives.Contains(extLowerWithDot)) return FileCategory.Archive;
        return FileCategory.Other;
    }
}
