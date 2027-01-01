using System.Text;
using DupScout.Core.Analysis.Archives;

namespace DupScout.Core.Triage.Preview;

public sealed record TextData(string Text, string Encoding, bool Truncated);
public sealed record ArchiveEntryData(string Name, long Size, bool IsFolder);
public sealed record ArchiveData(string Format, IReadOnlyList<ArchiveEntryData> Entries, int TotalEntries);

public static class TextPreview
{
    public const int MaxBytes = 512 * 1024;
    private const int MaxLine = 4000;

    static TextPreview() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>The first part of a text file with its encoding detected. Null when the content is binary.</summary>
    public static TextData? Read(string path, int maxBytes = MaxBytes)
    {
        byte[] data; long length;
        using (var fs = Open(path))
        {
            length = fs.Length;
            data = new byte[Math.Min(length, maxBytes)];
            fs.ReadExactly(data);
        }
        bool cut = length > data.Length;
        var (encoding, skip, name) = Detect(data, cut);
        if (encoding == null) return null;
        var text = encoding.GetString(data, skip, data.Length - skip);
        int controls = 0;
        foreach (var ch in text) if (ch < 32 && ch is not ('\r' or '\n' or '\t' or '\f')) controls++;
        if (controls > text.Length / 50) return null;
        return new TextData(BreakLongLines(text), name, cut);
    }

    private static (Encoding? Encoding, int Skip, string Name) Detect(byte[] d, bool cut)
    {
        if (d.Length >= 4 && d[0] == 0xFF && d[1] == 0xFE && d[2] == 0 && d[3] == 0) return (Encoding.UTF32, 4, "UTF-32 LE");
        if (d.Length >= 3 && d[0] == 0xEF && d[1] == 0xBB && d[2] == 0xBF) return (Encoding.UTF8, 3, "UTF-8 (BOM)");
        if (d.Length >= 2 && d[0] == 0xFF && d[1] == 0xFE) return (Encoding.Unicode, 2, "UTF-16 LE");
        if (d.Length >= 2 && d[0] == 0xFE && d[1] == 0xFF) return (Encoding.BigEndianUnicode, 2, "UTF-16 BE");
        int even = 0, odd = 0, sample = Math.Min(d.Length, 4096);
        for (int i = 0; i < sample; i++) if (d[i] == 0) { if ((i & 1) == 0) even++; else odd++; }
        if (odd > sample / 5 && even == 0) return (Encoding.Unicode, 0, "UTF-16 LE");
        if (even > sample / 5 && odd == 0) return (Encoding.BigEndianUnicode, 0, "UTF-16 BE");
        if (even + odd > 0) return (null, 0, "");
        try
        {
            int end = d.Length;
            if (cut) while (end > 0 && end > d.Length - 4 && (d[end - 1] & 0x80) != 0) end--;       // do not judge a character cut in half
            new UTF8Encoding(false, true).GetCharCount(d, 0, end);
            return (Encoding.UTF8, 0, "UTF-8");
        }
        catch (DecoderFallbackException) { return (Encoding.GetEncoding(1252), 0, "Windows-1252"); }
    }

    /// <summary>A text box lays a single enormous line out all at once and freezes; give it breaks.</summary>
    private static string BreakLongLines(string text)
    {
        var sb = new StringBuilder(text.Length + 64);
        int run = 0;
        foreach (var ch in text)
        {
            sb.Append(ch);
            if (ch == '\n') run = 0;
            else if (++run >= MaxLine) { sb.Append('\n'); run = 0; }
        }
        return sb.ToString();
    }

    /// <summary>Names and sizes inside an archive; nothing is extracted. Null when the format is not supported or the file is damaged.</summary>
    public static ArchiveData? ReadArchive(string path, CancellationToken ct, int maxEntries = 5000)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var fs = Open(path);
            if (ArchiveReaders.Read(fs, System.IO.Path.GetFileName(path), budget.Token) is not { } read) return null;
            return new ArchiveData(read.Format, read.Entries.Take(maxEntries).Select(e => new ArchiveEntryData(e.Name, e.Size, e.IsDir)).ToList(), read.Entries.Count);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
    }
}
