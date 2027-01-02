namespace DupScout.Core.Analysis.Documents;

/// <summary>Raw (un-normalised) text of a document for side-by-side display. Same extractors and resource caps as <see cref="DocumentAnalyzer"/>.</summary>
public static class DocumentText
{
    /// <summary>
    /// Extracted text with paragraph/line breaks kept as '\n'. Output is cut at <paramref name="maxChars"/> (a prefix is returned).
    /// Null when the format is unsupported (incl. legacy .doc/.xls/.ppt), the file is corrupt/encrypted, or it exceeds an input cap.
    /// </summary>
    public static string? TryExtract(string path, int maxChars = 500_000) => TryExtract(path, maxChars, out _);

    /// <summary>As above; <paramref name="truncated"/> says the returned text is not the whole document.</summary>
    public static string? TryExtract(string path, int maxChars, out bool truncated)
    {
        truncated = false;
        try
        {
            var ex = DocumentAnalyzer.PickExtractor(System.IO.Path.GetExtension(path));
            if (ex == null || maxChars <= 0) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            if (fs.Length == 0) return null;
            var sink = new TextSink(CancellationToken.None, maxChars, keepBreaks: true);
            if (!ex.Extract(fs, sink)) return null;
            truncated = sink.Truncated;
            var s = sink.ToString().Trim();
            return s.Length == 0 ? null : s;
        }
        catch (Exception) { return null; }
    }
}
