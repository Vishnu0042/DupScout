using System.IO.Compression;
using System.Text;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Tests.Documents;

/// <summary>Temp dir + analyzer harness + generators for every supported format (all built programmatically).</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dupscout-test-" + Guid.NewGuid().ToString("N"));
    public TempDir() { Directory.CreateDirectory(Path); }
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public static class Harness
{
    public static readonly ToolLocator Tools = new();
    public static readonly ResolvedLimits Limits = new PerformanceSettings().Resolve();

    public static FileRecord Rec(string path, long id = 0, string? sha = null) => new()
    {
        Id = id, Path = path, Size = File.Exists(path) ? new FileInfo(path).Length : 0,
        Extension = System.IO.Path.GetExtension(path).ToLowerInvariant(), Sha256 = sha,
    };

    public static FeatureResult? Extract(IContentAnalyzer a, string path, CancellationToken ct = default) =>
        a.Extract(new AnalysisInput { File = Rec(path), Tools = Tools, Log = NullLog.Instance, Limits = Limits }, ct);

    public static MatchContext Ctx(double docMin = 0.80) => new() { Settings = new SimilaritySettings { DocumentMinSimilarity = docMin }, Log = NullLog.Instance };

    /// <summary>Extract every path (ids 1..n) and run Match. Throws if any extraction is null.</summary>
    public static IReadOnlyList<SimilarPair> MatchFiles(IContentAnalyzer a, params string[] paths)
    {
        var items = new List<FeatureItem>();
        for (int i = 0; i < paths.Length; i++)
        {
            var r = Extract(a, paths[i]) ?? throw new InvalidOperationException("no features for " + paths[i]);
            items.Add(new FeatureItem(i + 1, Rec(paths[i], i + 1), r.Data));
        }
        return a.Match(items, Ctx(), CancellationToken.None);
    }

    public static IReadOnlyList<SimilarPair> MatchBlobs(IContentAnalyzer a, IReadOnlyList<FeatureItem> items, double docMin = 0.80) =>
        a.Match(items, Ctx(docMin), CancellationToken.None);

    /// <summary>True when every id in 1..n is in one connected component of the pair graph.</summary>
    public static bool AllConnected(IEnumerable<SimilarPair> pairs, int n)
    {
        var p = Enumerable.Range(0, n + 1).ToArray();
        int F(int x) { while (p[x] != x) x = p[x] = p[p[x]]; return x; }
        foreach (var pr in pairs) p[F((int)pr.A)] = F((int)pr.B);
        return Enumerable.Range(2, Math.Max(0, n - 1)).All(i => F(i) == F(1));
    }
}

/// <summary>Deterministic pseudo-English: a shared 3000-word syllable vocabulary, passages drawn by seed.</summary>
public static class TextGen
{
    private static readonly string[] Vocab = BuildVocab();
    private static string[] BuildVocab()
    {
        var r = new Random(20240607);
        string[] on = { "b", "c", "d", "f", "g", "h", "k", "l", "m", "n", "p", "r", "s", "t", "v", "w", "br", "cl", "st", "tr", "sh", "ch" };
        string[] vo = { "a", "e", "i", "o", "u", "ea", "ou", "ai" };
        string[] co = { "", "n", "r", "s", "t", "l", "m", "nd", "st", "ng" };
        var set = new HashSet<string>();
        while (set.Count < 3000)
        {
            int syl = r.Next(1, 4); var sb = new StringBuilder();
            for (int i = 0; i < syl; i++) sb.Append(on[r.Next(on.Length)]).Append(vo[r.Next(vo.Length)]).Append(co[r.Next(co.Length)]);
            set.Add(sb.ToString());
        }
        return set.ToArray();
    }

    public static string[] Words(int seed, int count)
    {
        var r = new Random(seed); var w = new string[count];
        for (int i = 0; i < count; i++) w[i] = Vocab[r.Next(Vocab.Length)];
        return w;
    }

    /// <summary>Paragraphs of ~60 words ("Capitalised start, comma, full stop.") totalling about <paramref name="words"/> words.</summary>
    public static List<string> Paragraphs(int seed, int words)
    {
        var w = Words(seed, words); var res = new List<string>();
        for (int i = 0; i < w.Length; i += 60)
        {
            var seg = w.Skip(i).Take(60).ToArray();
            var s = string.Join(' ', seg);
            if (seg.Length > 8) s = s.Insert(s.IndexOf(' ', s.Length / 2), ",");
            res.Add(char.ToUpperInvariant(s[0]) + s[1..] + ".");
        }
        return res;
    }
}

public static class DocGen
{
    private static string Esc(string s) => System.Security.SecurityElement.Escape(s);
    private static void Put(ZipArchive z, string name, string content, CompressionLevel lvl = CompressionLevel.Optimal)
    {
        var e = z.CreateEntry(name, lvl);
        using var w = new StreamWriter(e.Open(), new UTF8Encoding(false)); w.Write(content);
    }

    public static void Txt(string path, IEnumerable<string> paras) => File.WriteAllText(path, string.Join("\r\n\r\n", paras), new UTF8Encoding(false));

    public static void Docx(string path, IEnumerable<string> paras, string? extraDoctype = null)
    {
        using var fs = File.Create(path); using var z = new ZipArchive(fs, ZipArchiveMode.Create);
        Put(z, "[Content_Types].xml", "<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + extraDoctype + "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>");
        foreach (var p in paras) sb.Append("<w:p><w:r><w:t xml:space=\"preserve\">").Append(extraDoctype == null ? Esc(p) : p).Append("</w:t></w:r></w:p>");
        sb.Append("</w:body></w:document>");
        Put(z, "word/document.xml", sb.ToString());
    }

    public static void Pptx(string path, IEnumerable<string> paras)
    {
        using var fs = File.Create(path); using var z = new ZipArchive(fs, ZipArchiveMode.Create);
        int n = 1;
        foreach (var chunk in paras.Chunk(5))
        {
            var sb = new StringBuilder("<?xml version=\"1.0\"?><p:sld xmlns:p=\"p\" xmlns:a=\"a\"><p:cSld><p:spTree>");
            foreach (var p in chunk) sb.Append("<p:sp><p:txBody><a:p><a:r><a:t>").Append(Esc(p)).Append("</a:t></a:r></a:p></p:txBody></p:sp>");
            sb.Append("</p:spTree></p:cSld></p:sld>");
            Put(z, $"ppt/slides/slide{n++}.xml", sb.ToString());
        }
    }

    /// <summary>Strings go to sharedStrings (type s) except cells starting with '#', which are numbers.</summary>
    public static void Xlsx(string path, string[][] rows)
    {
        using var fs = File.Create(path); using var z = new ZipArchive(fs, ZipArchiveMode.Create);
        var sst = new List<string>(); var sb = new StringBuilder("<?xml version=\"1.0\"?><worksheet xmlns=\"x\"><sheetData>");
        for (int r = 0; r < rows.Length; r++)
        {
            sb.Append($"<row r=\"{r + 1}\">");
            for (int c = 0; c < rows[r].Length; c++)
            {
                var v = rows[r][c];
                if (v.StartsWith('#')) sb.Append($"<c r=\"A{r + 1}\"><v>{v[1..]}</v></c>");
                else { sb.Append($"<c r=\"A{r + 1}\" t=\"s\"><v>{sst.Count}</v></c>"); sst.Add(v); }
            }
            sb.Append("</row>");
        }
        sb.Append("</sheetData></worksheet>");
        Put(z, "xl/worksheets/sheet1.xml", sb.ToString());
        Put(z, "xl/sharedStrings.xml", "<?xml version=\"1.0\"?><sst xmlns=\"x\">" + string.Concat(sst.Select(s => "<si><r><t>" + Esc(s) + "</t></r><rPh><t>PHONETICNOISE</t></rPh></si>")) + "</sst>");
    }

    public static void Odf(string path, string mime, IEnumerable<string> paras)
    {
        using var fs = File.Create(path); using var z = new ZipArchive(fs, ZipArchiveMode.Create);
        Put(z, "mimetype", mime, CompressionLevel.NoCompression);
        var sb = new StringBuilder("<?xml version=\"1.0\"?><office:document-content xmlns:office=\"o\" xmlns:text=\"t\" xmlns:style=\"s\"><office:automatic-styles><style:style>STYLENOISE</style:style></office:automatic-styles><office:body><office:text>");
        foreach (var p in paras) sb.Append("<text:p>").Append(Esc(p)).Append("</text:p>");
        sb.Append("</office:text></office:body></office:document-content>");
        Put(z, "content.xml", sb.ToString());
    }

    public static void Epub(string path, IEnumerable<string> paras, bool reverseSpine = false)
    {
        using var fs = File.Create(path); using var z = new ZipArchive(fs, ZipArchiveMode.Create);
        Put(z, "mimetype", "application/epub+zip", CompressionLevel.NoCompression);
        Put(z, "META-INF/container.xml", "<?xml version=\"1.0\"?><container xmlns=\"c\"><rootfiles><rootfile full-path=\"OEBPS/content.opf\"/></rootfiles></container>");
        var chunks = paras.Chunk(8).ToList();
        var items = string.Concat(chunks.Select((_, i) => $"<item id=\"c{i}\" href=\"text/ch{i}.xhtml\"/>"));
        var refs = string.Concat(chunks.Select((_, i) => $"<itemref idref=\"c{(reverseSpine ? chunks.Count - 1 - i : i)}\"/>"));   // reversed spine on purpose
        Put(z, "OEBPS/content.opf", $"<?xml version=\"1.0\"?><package xmlns=\"p\"><manifest>{items}</manifest><spine>{refs}</spine></package>");
        for (int i = 0; i < chunks.Count; i++)
            Put(z, $"OEBPS/text/ch{i}.xhtml", "<?xml version=\"1.0\"?>\n<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.1//EN\" \"http://www.w3.org/TR/xhtml11/DTD/xhtml11.dtd\">" +
                "<html><head><title>Chapter</title><style>.x{color:red}</style><script>var SCRIPTNOISE=1;</script></head><body>" +
                string.Concat(chunks[i].Select(p => "<p>" + Esc(p) + "</p><!-- c -->")) + "</body></html>");
    }

    public static void Rtf(string path, IEnumerable<string> paras)
    {
        var sb = new StringBuilder(@"{\rtf1\ansi\ansicpg1252\deff0{\fonttbl{\f0 Times;}}{\colortbl;\red0\green0\blue0;}{\*\generator TestGen;}\uc1 ");
        foreach (var p in paras)
        {
            foreach (var ch in p)
            {
                if (ch == '\\' || ch == '{' || ch == '}') sb.Append('\\').Append(ch);
                else if (ch < 128) sb.Append(ch);
                else sb.Append(@"\u").Append((short)ch).Append('?');
            }
            sb.Append(@"\par ");
        }
        sb.Append('}');
        File.WriteAllText(path, sb.ToString(), Encoding.ASCII);
    }

    /// <summary>Minimal valid PDF (Helvetica, one Tj per line). Lines are wrapped at ~<paramref name="wrap"/> words.</summary>
    public static void Pdf(string path, IEnumerable<string> paras, int wrap = 12, int linesPerPage = 48)
    {
        var lines = new List<string>();
        foreach (var p in paras)
        {
            var w = p.Split(' ');
            for (int i = 0; i < w.Length; i += wrap) lines.Add(string.Join(' ', w.Skip(i).Take(wrap)));
            lines.Add("");
        }
        var pages = lines.Chunk(linesPerPage).ToList();
        int np = pages.Count;
        var objs = new List<string>();                           // object i+1
        objs.Add("<< /Type /Catalog /Pages 2 0 R >>");
        objs.Add($"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(0, np).Select(i => $"{3 + 2 * i} 0 R"))}] /Count {np} >>");
        int fontObj = 3 + 2 * np;
        for (int i = 0; i < np; i++)
        {
            objs.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents {4 + 2 * i} 0 R /Resources << /Font << /F1 {fontObj} 0 R >> >> >>");
            var cs = new StringBuilder("BT /F1 11 Tf 14 TL 50 750 Td\n");
            foreach (var l in pages[i]) cs.Append('(').Append(l.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)")).Append(") Tj T*\n");
            cs.Append("ET");
            objs.Add($"<< /Length {cs.Length} >>\nstream\n{cs}\nendstream");
        }
        objs.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var o = new MemoryStream(); var offs = new List<int>();
        void W(string s) { var b = Encoding.Latin1.GetBytes(s); o.Write(b, 0, b.Length); }
        W("%PDF-1.4\n");
        for (int i = 0; i < objs.Count; i++) { offs.Add((int)o.Length); W($"{i + 1} 0 obj\n{objs[i]}\nendobj\n"); }
        int xref = (int)o.Length;
        W($"xref\n0 {objs.Count + 1}\n0000000000 65535 f \n");
        foreach (var off in offs) W($"{off:D10} 00000 n \n");
        W($"trailer\n<< /Size {objs.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, o.ToArray());
    }
}
