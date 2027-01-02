using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace DupScout.Core.Analysis.Documents;

internal static class ZipParts
{
    /// <summary>Entries matching a numbered pattern like "ppt/slides/slide12.xml", in numeric order.</summary>
    public static List<string> Numbered(SafeZip z, string prefix, string suffix)
    {
        var rx = new Regex("^" + Regex.Escape(prefix) + @"(\d{1,9})" + Regex.Escape(suffix) + "$", RegexOptions.CultureInvariant);
        var l = new List<(int n, string name)>();
        foreach (var name in z.Names) { var m = rx.Match(name); if (m.Success) l.Add((int.Parse(m.Groups[1].Value), name)); }
        return l.OrderBy(x => x.n).Select(x => x.name).ToList();
    }
}

internal sealed class DocxExtractor : ITextExtractor
{
    public string FormatName => "DOCX";
    public bool Extract(Stream file, TextSink sink)
    {
        using var z = SafeZip.Open(file); if (z == null) return false;
        using var s = z.Open("word/document.xml"); if (s == null) return false;
        Xml.Walk(s, sink, new HashSet<string> { "t" }, new HashSet<string> { "p", "tr" }, new HashSet<string> { "tab", "br", "cr" });
        return true;
    }
}

internal sealed class PptxExtractor : ITextExtractor
{
    public string FormatName => "PPTX";
    public bool Extract(Stream file, TextSink sink)
    {
        using var z = SafeZip.Open(file); if (z == null) return false;
        var slides = ZipParts.Numbered(z, "ppt/slides/slide", ".xml");
        if (slides.Count == 0) return false;
        foreach (var name in slides)
        {
            if (sink.Full) break;
            sink.Check();
            using var s = z.Open(name)!;
            Xml.Walk(s, sink, new HashSet<string> { "t" }, new HashSet<string> { "p" }, new HashSet<string> { "br" });
            sink.Break(); sink.Pages++;
        }
        return true;
    }
}

internal sealed class XlsxExtractor : ITextExtractor
{
    public string FormatName => "XLSX";
    public bool Extract(Stream file, TextSink sink)
    {
        using var z = SafeZip.Open(file); if (z == null) return false;
        var sheets = ZipParts.Numbered(z, "xl/worksheets/sheet", ".xml");
        if (sheets.Count == 0) return false;
        var sst = ReadSharedStrings(z, sink);
        foreach (var name in sheets)
        {
            if (sink.Full) break;
            sink.Check();
            using var s = z.Open(name)!;
            ReadSheet(s, sst, sink);
            sink.Pages++;
        }
        return true;
    }

    private static List<string> ReadSharedStrings(SafeZip z, TextSink sink)
    {
        var list = new List<string>();
        using var s = z.Open("xl/sharedStrings.xml");
        if (s == null) return list;
        using var r = Xml.Create(s);
        var cur = new StringBuilder(); long chars = 0; int inT = 0, skip = 0, n = 0;
        while (r.Read())
        {
            if ((++n & 0xFFF) == 0) sink.Check();
            if (r.NodeType == XmlNodeType.Element)
            {
                if (r.LocalName == "rPh" && !r.IsEmptyElement) skip++;          // phonetic runs
                else if (r.LocalName == "t" && skip == 0 && !r.IsEmptyElement) inT++;
                else if (r.LocalName == "si") cur.Clear();
            }
            else if (r.NodeType == XmlNodeType.EndElement)
            {
                if (r.LocalName == "rPh" && skip > 0) skip--;
                else if (r.LocalName == "t" && inT > 0) inT--;
                else if (r.LocalName == "si")
                {
                    chars += cur.Length;
                    // later indexes resolve to nothing: the text is incomplete and must never count as "same text"
                    if (chars > DocLimits.MaxChars) { sink.InputCut = true; break; }
                    list.Add(cur.ToString());
                }
            }
            else if (inT > 0 && r.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace)
                cur.Append(r.Value);
        }
        return list;
    }

    private const int MaxValueChars = 65_536;        // Excel holds at most 32,767 characters in a cell

    private static void ReadSheet(Stream s, List<string> sst, TextSink sink)
    {
        using var r = Xml.Create(s);
        var v = new StringBuilder(); string? type = null; bool inV = false, inT = false; int n = 0;
        while (!sink.Full && r.Read())
        {
            if ((++n & 0xFFF) == 0) sink.Check();
            switch (r.NodeType)
            {
                case XmlNodeType.Element:
                    if (r.LocalName == "c") { type = r.GetAttribute("t"); v.Clear(); }
                    else if (r.LocalName == "v" && !r.IsEmptyElement) inV = true;
                    else if (r.LocalName == "t" && !r.IsEmptyElement) inT = true;   // inline string <is><t>
                    break;
                case XmlNodeType.EndElement:
                    if (r.LocalName == "v") inV = false;
                    else if (r.LocalName == "t") inT = false;
                    else if (r.LocalName == "c")
                    {
                        if (type == "s") { if (int.TryParse(v.ToString(), out int i) && i >= 0 && i < sst.Count) sink.Append(sst[i]); }
                        else if (type is null or "n" or "str" or "d") sink.Append(v.ToString());
                        sink.Space();
                        type = null; v.Clear();        // used once: closing tags of nested cells must not copy and parse it again
                    }
                    else if (r.LocalName == "row") sink.Break();
                    break;
                case XmlNodeType.Text: case XmlNodeType.CDATA: case XmlNodeType.SignificantWhitespace: case XmlNodeType.Whitespace:
                    if (inV) { if (v.Length + r.Value.Length <= MaxValueChars) v.Append(r.Value); else sink.InputCut = true; }
                    else if (inT) sink.Append(r.Value);
                    break;
            }
        }
    }
}
