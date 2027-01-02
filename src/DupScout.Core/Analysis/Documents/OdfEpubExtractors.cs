using System.Net;
using System.Text;
using System.Xml;

namespace DupScout.Core.Analysis.Documents;

/// <summary>ODT / ODS / ODP: all character data of content.xml (styles/settings hold no text).</summary>
internal sealed class OdfExtractor : ITextExtractor
{
    public OdfExtractor(string format) { FormatName = format; }
    public string FormatName { get; }
    private static readonly HashSet<string> BreakEnd = new() { "p", "h", "table-cell", "list-item", "table-row", "title" };
    private static readonly HashSet<string> BreakStart = new() { "s", "tab", "line-break" };
    private static readonly HashSet<string> Skip = new() { "automatic-styles", "font-face-decls", "scripts", "styles" };
    public bool Extract(Stream file, TextSink sink)
    {
        using var z = SafeZip.Open(file); if (z == null) return false;
        using var s = z.Open("content.xml"); if (s == null) return false;
        Xml.Walk(s, sink, null, BreakEnd, BreakStart, Skip);
        return true;
    }
}

internal sealed class EpubExtractor : ITextExtractor
{
    public string FormatName => "EPUB";
    public bool Extract(Stream file, TextSink sink)
    {
        using var z = SafeZip.Open(file); if (z == null) return false;
        var chapters = Spine(z, sink) ?? z.Names.Where(n => n.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                                                    || n.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        if (chapters.Count == 0) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in chapters)
        {
            if (sink.Full) break;
            if (!seen.Add(c)) continue;
            sink.Check();
            using var s = z.Open(c); if (s == null) continue;
            using var tr = new StreamReader(s, Encoding.UTF8, true, 16384);
            HtmlStripper.Strip(tr, sink);
            sink.Break(); sink.Pages++;
        }
        return sink.Length > 0;
    }

    /// <summary>Spine order via container.xml -> OPF. Hrefs are only used as zip-entry dictionary keys.</summary>
    private const int MaxSpine = 20_000, MaxPath = 4_096;     // distinct chapters; characters of one path inside the book

    private static List<string>? Spine(SafeZip z, TextSink sink)
    {
        try
        {
            string? opf = null;
            using (var s = z.Open("META-INF/container.xml"))
            {
                if (s == null) return null;
                using var r = Xml.Create(s);
                while (r.Read()) if (r.NodeType == XmlNodeType.Element && r.LocalName == "rootfile") { opf = r.GetAttribute("full-path"); break; }
            }
            if (string.IsNullOrEmpty(opf)) return null;
            if (opf.Length > MaxPath) { sink.InputCut = true; return null; }
            string dir = opf.Contains('/') ? opf[..(opf.LastIndexOf('/') + 1)] : "";
            var manifest = new Dictionary<string, string>(); var spine = new List<string>(); var listed = new HashSet<string>(); int n = 0;
            using (var s = z.Open(opf))
            {
                if (s == null) return null;
                using var r = Xml.Create(s);
                while (r.Read())
                {
                    if ((++n & 0xFFF) == 0) sink.Check();
                    if (r.NodeType != XmlNodeType.Element) continue;
                    if (r.LocalName == "item") { var id = r.GetAttribute("id"); var h = r.GetAttribute("href"); if (id != null && h != null) manifest[id] = h; }
                    else if (r.LocalName == "itemref")
                    {
                        // a chapter is read once however often it is listed, so each id is resolved once
                        var id = r.GetAttribute("idref");
                        if (id == null || !listed.Add(id)) continue;
                        if (spine.Count < MaxSpine) spine.Add(id); else sink.InputCut = true;
                    }
                }
            }
            var res = new List<string>(); var added = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in spine)
            {
                sink.Check();
                if (!manifest.TryGetValue(id, out var href)) continue;
                if (href.Length > MaxPath) { sink.InputCut = true; continue; }
                int hash = href.IndexOf('#'); if (hash >= 0) href = href[..hash];
                var p = NormalizeEntry(dir + Uri.UnescapeDataString(href));
                if (p != null && z.Has(p) && added.Add(p)) res.Add(p);
            }
            return res.Count > 0 ? res : null;
        }
        catch (Exception e) when (e is XmlException or InvalidDataException or UriFormatException) { return null; }
    }

    private static string? NormalizeEntry(string path)
    {
        var parts = new List<string>();
        foreach (var seg in path.Replace('\\', '/').Split('/'))
        {
            if (seg is "" or ".") continue;
            if (seg == "..") { if (parts.Count == 0) return null; parts.RemoveAt(parts.Count - 1); }
            else parts.Add(seg);
        }
        return string.Join('/', parts);
    }
}

/// <summary>Streaming tag stripper for (X)HTML: no DTD handling, script/style dropped, entities decoded.</summary>
internal static class HtmlStripper
{
    private static readonly HashSet<string> Block = new(StringComparer.Ordinal)
    { "p","div","br","li","ul","ol","h1","h2","h3","h4","h5","h6","tr","td","th","table","section","article","header","footer",
      "blockquote","pre","hr","dd","dt","dl","title","body","head","nav","aside","figure","figcaption" };

    public static void Strip(TextReader reader, TextSink sink)
    {
        var buf = new char[8192]; var seg = new StringBuilder(); var tag = new StringBuilder();
        int state = 0; char quote = '\0'; string? skipTag = null; int dashes = 0, n;
        void Flush() { if (seg.Length > 0) { sink.Append(WebUtility.HtmlDecode(seg.ToString())); seg.Clear(); } }
        while (!sink.Full && (n = reader.Read(buf, 0, buf.Length)) > 0)
        {
            sink.Check();
            for (int i = 0; i < n; i++)
            {
                char c = buf[i];
                if (state == 0)
                {
                    if (c == '<') { Flush(); state = 1; tag.Clear(); quote = '\0'; }
                    else if (skipTag == null) { seg.Append(c); if (seg.Length > 65536) Flush(); }
                }
                else if (state == 1)
                {
                    tag.Append(c);
                    if (tag.Length == 3 && tag.ToString() == "!--") { state = 2; dashes = 0; continue; }
                    if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
                    if (c is '"' or '\'') { quote = c; continue; }
                    if (c == '>' || tag.Length > 8192)
                    {
                        if (c == '>') HandleTag(tag.ToString(0, tag.Length - 1), ref skipTag, sink);
                        state = 0;
                    }
                }
                else   // comment: wait for -->
                {
                    if (c == '-') dashes++; else { if (c == '>' && dashes >= 2) state = 0; dashes = 0; }
                }
            }
        }
        Flush();
    }

    private static void HandleTag(string t, ref string? skipTag, TextSink sink)
    {
        bool closing = t.StartsWith('/'); int i = closing ? 1 : 0, j = i;
        while (j < t.Length && (char.IsLetterOrDigit(t[j]) || t[j] == ':')) j++;
        var name = t[i..j].ToLowerInvariant();
        if (skipTag != null) { if (closing && name == skipTag) skipTag = null; return; }
        if (!closing && (name is "script" or "style" or "title") && !t.EndsWith('/')) { skipTag = name; return; }
        if (Block.Contains(name)) sink.Break();
    }
}
