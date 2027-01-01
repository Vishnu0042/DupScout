using DupScout.Core.Models;
using DupScout.Core.Search;

namespace DupScout.App.RefSearch.Logic;

public enum Strictness { Strict = 0, Recommended = 1, Loose = 2 }

/// <summary>Option mapping and safety rules for the reference search UI. Pure (no WPF), unit-tested.</summary>
public static class RefSearchRules
{
    /// <summary>Maps the 3-step strictness slider to the engine's SimilaritySettings. Recommended equals the engine defaults.</summary>
    public static SimilaritySettings Similarity(Strictness s) => s switch
    {
        Strictness.Strict => new SimilaritySettings { ImageMaxHamming = 5, VideoMinSimilarity = 0.92, AudioMinSimilarity = 0.90, DocumentMinSimilarity = 0.90 },
        Strictness.Loose => new SimilaritySettings { ImageMaxHamming = 12, VideoMinSimilarity = 0.75, AudioMinSimilarity = 0.70, DocumentMinSimilarity = 0.65 },
        _ => SimilaritySettings.ForReferenceSearch(),
    };

    /// <summary>Nearest strictness step for arbitrary settings (used to describe a search).</summary>
    public static Strictness StrictnessOf(SimilaritySettings s) =>
        s.ImageMaxHamming <= 6 ? Strictness.Strict : s.ImageMaxHamming >= 11 ? Strictness.Loose : Strictness.Recommended;

    /// <summary>"jpg, .PNG; *.gif" -> [".jpg", ".png", ".gif"]. Junk (spaces, wildcards inside, path characters) is dropped.</summary>
    public static List<string> ParseExtensions(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        foreach (var raw in text.Split(new[] { ',', ';', ' ', '\n', '\r', '\t', '|' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var e = raw.Trim().TrimStart('*').TrimStart('.').ToLowerInvariant();
            if (e.Length == 0 || e.Length > 16 || !e.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '+')) continue;
            e = "." + e;
            if (!result.Contains(e)) result.Add(e);
        }
        return result;
    }

    /// <summary>Which quarantine bucket a candidate goes to (the same buckets the library results use).</summary>
    public static GroupKind GroupKindFor(MatchClass cls, FileCategory category)
    {
        if (cls == MatchClass.ExactBinary) return GroupKind.Exact;
        return category switch
        {
            FileCategory.Image => GroupKind.SimilarImage, FileCategory.Video => GroupKind.SimilarVideo,
            FileCategory.Audio => GroupKind.SimilarAudio, FileCategory.Document => GroupKind.SimilarDocument,
            _ => GroupKind.SimilarArchive,
        };
    }

    private static readonly HashSet<string> Risky = new(StringComparer.OrdinalIgnoreCase)
    {
        // programs, installers, scripts, shortcuts and anything the shell runs or loads when it is "opened"
        ".exe", ".com", ".bat", ".cmd", ".msi", ".msp", ".mst", ".scr", ".pif", ".cpl", ".msc", ".scf", ".reg", ".inf", ".lnk", ".url", ".hta", ".jar", ".jnlp", ".dll", ".sys", ".ocx", ".drv",
        ".ps1", ".psm1", ".ps1xml", ".ps2", ".ps2xml", ".psc1", ".psc2", ".msh", ".msh1", ".msh2", ".mshxml", ".msh1xml", ".msh2xml",
        ".vbs", ".vbe", ".vb", ".js", ".jse", ".wsf", ".wsh", ".ws", ".wsc", ".sct", ".py", ".pyw", ".pyz", ".rb", ".pl", ".sh", ".bas", ".ade", ".adp", ".mde",
        ".appx", ".msix", ".appxbundle", ".msixbundle", ".appinstaller", ".application", ".appref-ms", ".gadget", ".settingcontent-ms", ".diagcab", ".diagpkg", ".library-ms", ".searchconnector-ms",
        ".xll", ".xla", ".xlam", ".rdp", ".iqy", ".slk", ".chm", ".shb", ".shs", ".website",
        // Office files with macros
        ".docm", ".dotm", ".xlsm", ".xltm", ".pptm", ".potm", ".ppam", ".ppsm", ".sldm",
    };

    /// <summary>
    /// Opening these with the shell would RUN them, so the page asks first. Accepts an extension (".exe") or a whole name or path. Windows ignores trailing dots and spaces
    /// ("setup.exe." and "setup.exe " are setup.exe) and a file can carry an alternate data stream ("a.txt:run.exe"), so those forms are judged by what they really are.
    /// </summary>
    public static bool IsRiskyToOpen(string? extensionOrPath)
    {
        if (string.IsNullOrWhiteSpace(extensionOrPath)) return false;
        var name = extensionOrPath.TrimEnd('.', ' ', '\t');
        int slash = name.LastIndexOfAny(new[] { '\\', '/' }); if (slash >= 0) name = name[(slash + 1)..];
        foreach (var part in name.Split(':'))
        {
            var p = part.TrimEnd('.', ' ', '\t');
            int dot = p.LastIndexOf('.');
            if (dot >= 0 && Risky.Contains(p[dot..])) return true;
        }
        return false;
    }

    /// <summary>Display category names used in the page.</summary>
    public static string CategoryLabel(FileCategory c) => c switch
    {
        FileCategory.Image => "image", FileCategory.Video => "video", FileCategory.Audio => "audio",
        FileCategory.Document => "document", FileCategory.Archive => "archive", _ => "file"
    };
}
