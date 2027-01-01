using System.IO.Compression;
using System.Security;
using System.Text;

namespace DupScout.Accuracy;

/// <summary>Layout knobs shared by the writers; changing them alters bytes and look but never the words.</summary>
public sealed record DocStyle(string Font = "Times New Roman", double FontPt = 12, double LineSpacing = 1.15, double PageWidthPt = 612, double PageHeightPt = 792, double MarginPt = 72, bool Crlf = false, int WrapColumns = 0);

/// <summary>Real-format document writers (no external libraries). Rows are paragraphs (prose) or lists of cells (tables).</summary>
public static class DocWriters
{
    static readonly DateTimeOffset FixedTime = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    static string X(string s) => SecurityElement.Escape(s) ?? "";

    // ---------- helpers ----------
    /// <summary>Folds typographic characters to ASCII and drops everything else outside Latin-1 so every format carries identical words.</summary>
    public static string Sanitize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '\u2018': case '\u2019': case '\u201A': sb.Append('\''); break;
                case '\u201C': case '\u201D': case '\u201E': sb.Append('"'); break;
                case '\u2013': case '\u2014': case '\u2212': sb.Append('-'); break;
                case '\u2026': sb.Append("..."); break;
                case '\u00A0': case '\u2009': case '\u200A': case '\u202F': sb.Append(' '); break;
                case '\t': sb.Append(' '); break;
                default:
                    if (ch >= 32 && ch < 127) sb.Append(ch);
                    else if (ch >= 0xA1 && ch <= 0xFF) sb.Append(ch);
                    break;
            }
        }
        return sb.ToString();
    }

    public static List<string> Wrap(string text, int cols)
    {
        var lines = new List<string>(); var cur = new StringBuilder();
        foreach (var w in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (cur.Length > 0 && cur.Length + 1 + w.Length > cols) { lines.Add(cur.ToString()); cur.Clear(); }
            if (cur.Length > 0) cur.Append(' ');
            cur.Append(w);
        }
        if (cur.Length > 0) lines.Add(cur.ToString());
        return lines;
    }

    static void AddEntry(ZipArchive z, string name, string content, bool store = false)
    {
        var e = z.CreateEntry(name, store ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
        e.LastWriteTime = FixedTime;
        using var s = e.Open(); var b = new UTF8Encoding(false).GetBytes(content); s.Write(b, 0, b.Length);
    }

    static byte[] Zip(Action<ZipArchive> fill)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true)) fill(z);
        return ms.ToArray();
    }

    const string Xml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n";

    // ---------- plain text / csv / html / rtf ----------
    public static byte[] Txt(IReadOnlyList<string> paras, DocStyle? st = null)
    {
        st ??= new DocStyle(); string nl = st.Crlf ? "\r\n" : "\n"; var sb = new StringBuilder();
        foreach (var p in paras)
        {
            if (st.WrapColumns > 0) sb.Append(string.Join(nl, Wrap(p, st.WrapColumns))); else sb.Append(p);
            sb.Append(nl).Append(nl);
        }
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    public static byte[] Csv(IReadOnlyList<IReadOnlyList<string>> rows, bool crlf = false, bool quoteAll = false)
    {
        var sb = new StringBuilder(); string nl = crlf ? "\r\n" : "\n";
        foreach (var r in rows) sb.Append(string.Join(",", r.Select(c => quoteAll || c.Contains(',') || c.Contains('"') ?"\"" + c.Replace("\"", "\"\"") + "\"" : c))).Append(nl);
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    public static byte[] Html(string title, IReadOnlyList<string> paras, DocStyle? st = null)
    {
        st ??= new DocStyle(); var sb = new StringBuilder();
        sb.Append($"<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\"><title>{X(title)}</title><style>body{{font-family:'{st.Font}',serif;font-size:{st.FontPt}pt;line-height:{st.LineSpacing:0.00};max-width:40em;margin:2em auto}}</style></head><body>\n");
        foreach (var p in paras) sb.Append("<p>").Append(X(p)).Append("</p>\n");
        sb.Append("</body></html>\n");
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    public static byte[] HtmlTable(string title, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var sb = new StringBuilder($"<!DOCTYPE html>\n<html><head><meta charset=\"utf-8\"><title>{X(title)}</title></head><body><table>\n");
        foreach (var r in rows) { sb.Append("<tr>"); foreach (var c in r) sb.Append("<td>").Append(X(c)).Append("</td>"); sb.Append("</tr>\n"); }
        sb.Append("</table></body></html>\n");
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    static string RtfEscape(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (ch == '\\' || ch == '{' || ch == '}') sb.Append('\\').Append(ch);
            else if (ch > 127) sb.Append("\\'").Append(((int)ch & 0xFF).ToString("x2"));
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    public static byte[] Rtf(IReadOnlyList<string> paras, DocStyle? st = null)
    {
        st ??= new DocStyle();
        var sb = new StringBuilder();
        sb.Append("{\\rtf1\\ansi\\ansicpg1252\\deff0{\\fonttbl{\\f0\\fnil ").Append(RtfEscape(st.Font)).Append(";}}");
        sb.Append($"\\paperw{(int)(st.PageWidthPt * 20)}\\paperh{(int)(st.PageHeightPt * 20)}\\margl{(int)(st.MarginPt * 20)}\\margr{(int)(st.MarginPt * 20)}\\f0\\fs{(int)(st.FontPt * 2)}\r\n");
        foreach (var p in paras) sb.Append("\\sl").Append((int)(240 * st.LineSpacing)).Append("\\slmult1 ").Append(RtfEscape(p)).Append("\\par\r\n");
        sb.Append('}');
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    // ---------- OOXML ----------
    public static byte[] Docx(IReadOnlyList<string> paras, DocStyle? st = null, IReadOnlyList<IReadOnlyList<string>>? tableRows = null)
    {
        st ??= new DocStyle();
        var body = new StringBuilder();
        if (tableRows != null)
        {
            body.Append("<w:tbl><w:tblPr><w:tblBorders><w:top w:val=\"single\" w:sz=\"4\"/><w:bottom w:val=\"single\" w:sz=\"4\"/><w:insideH w:val=\"single\" w:sz=\"4\"/><w:insideV w:val=\"single\" w:sz=\"4\"/></w:tblBorders></w:tblPr>");
            foreach (var r in tableRows) { body.Append("<w:tr>"); foreach (var c in r) body.Append("<w:tc><w:p><w:r><w:t xml:space=\"preserve\">").Append(X(c)).Append("</w:t></w:r></w:p></w:tc>"); body.Append("</w:tr>"); }
            body.Append("</w:tbl><w:p/>");
        }
        else
        {
            foreach (var p in paras)
                body.Append($"<w:p><w:pPr><w:spacing w:after=\"{(int)(st.FontPt * 20 * st.LineSpacing)}\" w:line=\"{(int)(240 * st.LineSpacing)}\" w:lineRule=\"auto\"/></w:pPr><w:r><w:rPr><w:rFonts w:ascii=\"{X(st.Font)}\" w:hAnsi=\"{X(st.Font)}\"/><w:sz w:val=\"{(int)(st.FontPt * 2)}\"/></w:rPr><w:t xml:space=\"preserve\">{X(p)}</w:t></w:r></w:p>");
        }
        string doc = Xml + "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" + body +
            $"<w:sectPr><w:pgSz w:w=\"{(int)(st.PageWidthPt * 20)}\" w:h=\"{(int)(st.PageHeightPt * 20)}\"/><w:pgMar w:top=\"{(int)(st.MarginPt * 20)}\" w:right=\"{(int)(st.MarginPt * 20)}\" w:bottom=\"{(int)(st.MarginPt * 20)}\" w:left=\"{(int)(st.MarginPt * 20)}\" w:header=\"720\" w:footer=\"720\" w:gutter=\"0\"/></w:sectPr></w:body></w:document>";
        return Zip(z =>
        {
            AddEntry(z, "[Content_Types].xml", Xml + "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
            AddEntry(z, "_rels/.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
            AddEntry(z, "word/document.xml", doc);
        });
    }

    static string ColName(int i) { var s = ""; i++; while (i > 0) { int m = (i - 1) % 26; s = (char)('A' + m) + s; i = (i - 1) / 26; } return s; }

    public static byte[] Xlsx(IReadOnlyList<IReadOnlyList<string>> rows, string sheetName = "Sheet1")
    {
        var sst = new List<string>(); var idx = new Dictionary<string, int>();
        int Id(string s) { if (!idx.TryGetValue(s, out var i)) { i = sst.Count; sst.Add(s); idx[s] = i; } return i; }
        var sheet = new StringBuilder(Xml + "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        for (int r = 0; r < rows.Count; r++)
        {
            sheet.Append($"<row r=\"{r + 1}\">");
            for (int c = 0; c < rows[r].Count; c++) sheet.Append($"<c r=\"{ColName(c)}{r + 1}\" t=\"s\"><v>{Id(rows[r][c])}</v></c>");
            sheet.Append("</row>");
        }
        sheet.Append("</sheetData></worksheet>");
        var ss = new StringBuilder(Xml + $"<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" count=\"{sst.Count}\" uniqueCount=\"{sst.Count}\">");
        foreach (var s in sst) ss.Append("<si><t xml:space=\"preserve\">").Append(X(s)).Append("</t></si>");
        ss.Append("</sst>");
        return Zip(z =>
        {
            AddEntry(z, "[Content_Types].xml", Xml + "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/xl/sharedStrings.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml\"/></Types>");
            AddEntry(z, "_rels/.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            AddEntry(z, "xl/workbook.xml", Xml + $"<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"{X(sheetName)}\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            AddEntry(z, "xl/_rels/workbook.xml.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings\" Target=\"sharedStrings.xml\"/></Relationships>");
            AddEntry(z, "xl/worksheets/sheet1.xml", sheet.ToString());
            AddEntry(z, "xl/sharedStrings.xml", ss.ToString());
        });
    }

    public static byte[] Pptx(IReadOnlyList<string> paras, int paragraphsPerSlide = 12)
    {
        var slides = new List<List<string>>();
        for (int i = 0; i < paras.Count; i += paragraphsPerSlide) slides.Add(paras.Skip(i).Take(paragraphsPerSlide).ToList());
        if (slides.Count == 0) slides.Add(new List<string> { "" });
        const string ns = "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"";
        return Zip(z =>
        {
            var ct = new StringBuilder(Xml + "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/ppt/presentation.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml\"/><Override PartName=\"/ppt/slideMasters/slideMaster1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml\"/><Override PartName=\"/ppt/slideLayouts/slideLayout1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml\"/><Override PartName=\"/ppt/theme/theme1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.theme+xml\"/>");
            var ids = new StringBuilder(); var prels = new StringBuilder(Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster\" Target=\"slideMasters/slideMaster1.xml\"/>");
            for (int i = 0; i < slides.Count; i++)
            {
                ct.Append($"<Override PartName=\"/ppt/slides/slide{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slide+xml\"/>");
                ids.Append($"<p:sldId id=\"{256 + i}\" r:id=\"rId{i + 2}\"/>");
                prels.Append($"<Relationship Id=\"rId{i + 2}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slide{i + 1}.xml\"/>");
                var sb = new StringBuilder(Xml + $"<p:sld {ns}><p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/><p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Body\"/><p:cNvSpPr txBox=\"1\"/><p:nvPr/></p:nvSpPr><p:spPr><a:xfrm><a:off x=\"457200\" y=\"457200\"/><a:ext cx=\"8229600\" cy=\"5943600\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></p:spPr><p:txBody><a:bodyPr wrap=\"square\"><a:normAutofit/></a:bodyPr><a:lstStyle/>");
                foreach (var p in slides[i]) sb.Append("<a:p><a:r><a:rPr lang=\"en-US\" sz=\"1400\"/><a:t>").Append(X(p)).Append("</a:t></a:r></a:p>");
                sb.Append("</p:txBody></p:sp></p:spTree></p:cSld></p:sld>");
                AddEntry(z, $"ppt/slides/slide{i + 1}.xml", sb.ToString());
                AddEntry(z, $"ppt/slides/_rels/slide{i + 1}.xml.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout\" Target=\"../slideLayouts/slideLayout1.xml\"/></Relationships>");
            }
            ct.Append("</Types>"); prels.Append($"<Relationship Id=\"rId{slides.Count + 2}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme\" Target=\"theme/theme1.xml\"/></Relationships>");
            AddEntry(z, "[Content_Types].xml", ct.ToString());
            AddEntry(z, "_rels/.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>");
            AddEntry(z, "ppt/presentation.xml", Xml + $"<p:presentation {ns}><p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rId1\"/></p:sldMasterIdLst><p:sldIdLst>{ids}</p:sldIdLst><p:sldSz cx=\"9144000\" cy=\"6858000\"/><p:notesSz cx=\"6858000\" cy=\"9144000\"/></p:presentation>");
            AddEntry(z, "ppt/_rels/presentation.xml.rels", prels.ToString());
            AddEntry(z, "ppt/slideMasters/slideMaster1.xml", Xml + $"<p:sldMaster {ns}><p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/></p:spTree></p:cSld><p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/><p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst></p:sldMaster>");
            AddEntry(z, "ppt/slideMasters/_rels/slideMaster1.xml.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout\" Target=\"../slideLayouts/slideLayout1.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme\" Target=\"../theme/theme1.xml\"/></Relationships>");
            AddEntry(z, "ppt/slideLayouts/slideLayout1.xml", Xml + $"<p:sldLayout {ns} type=\"blank\"><p:cSld name=\"Blank\"><p:spTree><p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/></p:spTree></p:cSld></p:sldLayout>");
            AddEntry(z, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster\" Target=\"../slideMasters/slideMaster1.xml\"/></Relationships>");
            AddEntry(z, "ppt/theme/theme1.xml", Xml + "<a:theme xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" name=\"Office\"><a:themeElements><a:clrScheme name=\"Office\"><a:dk1><a:srgbClr val=\"000000\"/></a:dk1><a:lt1><a:srgbClr val=\"FFFFFF\"/></a:lt1><a:dk2><a:srgbClr val=\"1F497D\"/></a:dk2><a:lt2><a:srgbClr val=\"EEECE1\"/></a:lt2><a:accent1><a:srgbClr val=\"4F81BD\"/></a:accent1><a:accent2><a:srgbClr val=\"C0504D\"/></a:accent2><a:accent3><a:srgbClr val=\"9BBB59\"/></a:accent3><a:accent4><a:srgbClr val=\"8064A2\"/></a:accent4><a:accent5><a:srgbClr val=\"4BACC6\"/></a:accent5><a:accent6><a:srgbClr val=\"F79646\"/></a:accent6><a:hlink><a:srgbClr val=\"0000FF\"/></a:hlink><a:folHlink><a:srgbClr val=\"800080\"/></a:folHlink></a:clrScheme><a:fontScheme name=\"Office\"><a:majorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:majorFont><a:minorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:minorFont></a:fontScheme><a:fmtScheme name=\"Office\"><a:fillStyleLst><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:fillStyleLst><a:lnStyleLst><a:ln w=\"9525\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln><a:ln w=\"25400\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln><a:ln w=\"38100\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln></a:lnStyleLst><a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst><a:bgFillStyleLst><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:bgFillStyleLst></a:fmtScheme></a:themeElements></a:theme>");
        });
    }

    // ---------- OpenDocument ----------
    static byte[] Odf(string mime, string contentBody, string officeTag, string automatic = "")
    {
        const string head = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\" xmlns:draw=\"urn:oasis:names:tc:opendocument:xmlns:drawing:1.0\" xmlns:style=\"urn:oasis:names:tc:opendocument:xmlns:style:1.0\" xmlns:fo=\"urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0\" office:version=\"1.2\"";
        return Zip(z =>
        {
            AddEntry(z, "mimetype", mime, store: true);
            AddEntry(z, "META-INF/manifest.xml", Xml + $"<manifest:manifest xmlns:manifest=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\" manifest:version=\"1.2\"><manifest:file-entry manifest:full-path=\"/\" manifest:media-type=\"{mime}\"/><manifest:file-entry manifest:full-path=\"content.xml\" manifest:media-type=\"text/xml\"/></manifest:manifest>");
            AddEntry(z, "content.xml", Xml + $"<office:document-content {head}>{automatic}<office:body><office:{officeTag}>{contentBody}</office:{officeTag}></office:body></office:document-content>");
        });
    }

    public static byte[] Odt(IReadOnlyList<string> paras, DocStyle? st = null)
    {
        st ??= new DocStyle();
        string auto = $"<office:automatic-styles><style:style style:name=\"P1\" style:family=\"paragraph\"><style:paragraph-properties fo:line-height=\"{(int)(st.LineSpacing * 100)}%\" fo:margin-bottom=\"{st.FontPt * 0.01:0.000}in\"/><style:text-properties style:font-name=\"{X(st.Font)}\" fo:font-size=\"{st.FontPt}pt\"/></style:style></office:automatic-styles>";
        var sb = new StringBuilder(); foreach (var p in paras) sb.Append("<text:p text:style-name=\"P1\">").Append(X(p)).Append("</text:p>");
        return Odf("application/vnd.oasis.opendocument.text", sb.ToString(), "text", auto);
    }

    public static byte[] Ods(IReadOnlyList<IReadOnlyList<string>> rows, string sheetName = "Sheet1")
    {
        var sb = new StringBuilder($"<table:table table:name=\"{X(sheetName)}\">");
        foreach (var r in rows) { sb.Append("<table:table-row>"); foreach (var c in r) sb.Append("<table:table-cell office:value-type=\"string\"><text:p>").Append(X(c)).Append("</text:p></table:table-cell>"); sb.Append("</table:table-row>"); }
        sb.Append("</table:table>");
        return Odf("application/vnd.oasis.opendocument.spreadsheet", sb.ToString(), "spreadsheet");
    }

    public static byte[] Odp(IReadOnlyList<string> paras, int perSlide = 12)
    {
        var sb = new StringBuilder(); int n = 0;
        for (int i = 0; i < paras.Count; i += perSlide)
        {
            sb.Append($"<draw:page draw:name=\"Slide{++n}\"><draw:frame draw:name=\"t{n}\" svg:width=\"20cm\" svg:height=\"15cm\" xmlns:svg=\"urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0\"><draw:text-box>");
            foreach (var p in paras.Skip(i).Take(perSlide)) sb.Append("<text:p>").Append(X(p)).Append("</text:p>");
            sb.Append("</draw:text-box></draw:frame></draw:page>");
        }
        return Odf("application/vnd.oasis.opendocument.presentation", sb.ToString(), "presentation");
    }

    // ---------- EPUB ----------
    public static byte[] Epub(string title, IReadOnlyList<string> paras, int paragraphsPerChapter = 40, string css = "")
    {
        var chapters = new List<List<string>>();
        for (int i = 0; i < paras.Count; i += paragraphsPerChapter) chapters.Add(paras.Skip(i).Take(paragraphsPerChapter).ToList());
        if (chapters.Count == 0) chapters.Add(new List<string> { "" });
        return Zip(z =>
        {
            AddEntry(z, "mimetype", "application/epub+zip", store: true);
            AddEntry(z, "META-INF/container.xml", Xml + "<container version=\"1.0\" xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\"><rootfiles><rootfile full-path=\"OEBPS/content.opf\" media-type=\"application/oebps-package+xml\"/></rootfiles></container>");
            var manifest = new StringBuilder(); var spine = new StringBuilder(); var nav = new StringBuilder();
            for (int i = 0; i < chapters.Count; i++)
            {
                manifest.Append($"<item id=\"c{i + 1}\" href=\"chapter{i + 1}.xhtml\" media-type=\"application/xhtml+xml\"/>");
                spine.Append($"<itemref idref=\"c{i + 1}\"/>");
                nav.Append($"<li><a href=\"chapter{i + 1}.xhtml\">Part {i + 1}</a></li>");
                var sb = new StringBuilder(Xml + $"<html xmlns=\"http://www.w3.org/1999/xhtml\"><head><title>{X(title)}</title>{(css.Length > 0 ? "<style>" + X(css) + "</style>" : "")}</head><body>");
                foreach (var p in chapters[i]) sb.Append("<p>").Append(X(p)).Append("</p>");
                sb.Append("</body></html>");
                AddEntry(z, $"OEBPS/chapter{i + 1}.xhtml", sb.ToString());
            }
            AddEntry(z, "OEBPS/nav.xhtml", Xml + $"<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:epub=\"http://www.idpf.org/2007/ops\"><head><title>Contents</title></head><body><nav epub:type=\"toc\"><ol>{nav}</ol></nav></body></html>");
            AddEntry(z, "OEBPS/content.opf", Xml + $"<package xmlns=\"http://www.idpf.org/2007/opf\" version=\"3.0\" unique-identifier=\"id\"><metadata xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:identifier id=\"id\">urn:uuid:00000000-0000-4000-8000-{Math.Abs(title.GetHashCode()) % 1000000000000:000000000000}</dc:identifier><dc:title>{X(title)}</dc:title><dc:language>en</dc:language></metadata><manifest><item id=\"nav\" href=\"nav.xhtml\" media-type=\"application/xhtml+xml\" properties=\"nav\"/>{manifest}</manifest><spine>{spine}</spine></package>");
        });
    }

    // ---------- PDF ----------
    /// <summary>Single-font text PDF (standard Type1 font, WinAnsi). Readable by PdfPig and any viewer.</summary>
    public static byte[] Pdf(string title, IReadOnlyList<string> paras, DocStyle? st = null)
    {
        st ??= new DocStyle(Font: "Helvetica", FontPt: 11, PageWidthPt: 595, PageHeightPt: 842, MarginPt: 56);
        string baseFont = st.Font.ToLowerInvariant() switch { var f when f.Contains("times") => "Times-Roman", var f when f.Contains("courier") => "Courier", _ => "Helvetica" };
        double avg = baseFont == "Courier" ? 0.60 : baseFont == "Times-Roman" ? 0.47 : 0.54;
        int cols = Math.Max(20, (int)((st.PageWidthPt - 2 * st.MarginPt) / (avg * st.FontPt)));
        double lead = st.FontPt * st.LineSpacing;
        int linesPerPage = Math.Max(5, (int)((st.PageHeightPt - 2 * st.MarginPt) / lead));
        var lines = new List<string>();
        foreach (var p in paras) { lines.AddRange(Wrap(p, cols)); lines.Add(""); }
        var pages = new List<List<string>>();
        for (int i = 0; i < lines.Count; i += linesPerPage) pages.Add(lines.Skip(i).Take(linesPerPage).ToList());
        if (pages.Count == 0) pages.Add(new List<string>());

        var objs = new List<byte[]>();   // index i => object i+1
        int nPages = pages.Count;
        // object numbering: 1 catalog, 2 pages, 3 font, 4 info, then (page, content) pairs from 5
        var kids = string.Join(" ", Enumerable.Range(0, nPages).Select(i => $"{5 + 2 * i} 0 R"));
        string Inv(double d) => d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        objs.Add(Encoding.Latin1.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"));
        objs.Add(Encoding.Latin1.GetBytes($"<< /Type /Pages /Kids [{kids}] /Count {nPages} >>"));
        objs.Add(Encoding.Latin1.GetBytes($"<< /Type /Font /Subtype /Type1 /BaseFont /{baseFont} /Encoding /WinAnsiEncoding >>"));
        objs.Add(Encoding.Latin1.GetBytes($"<< /Title ({PdfEsc(title)}) /Producer (DupScout.Accuracy) >>"));
        foreach (var page in pages)
        {
            var cs = new StringBuilder();
            cs.Append($"BT /F1 {Inv(st.FontPt)} Tf {Inv(lead)} TL {Inv(st.MarginPt)} {Inv(st.PageHeightPt - st.MarginPt - st.FontPt)} Td\n");
            foreach (var l in page) cs.Append('(').Append(PdfEsc(l)).Append(") Tj T*\n");
            cs.Append("ET");
            var data = Encoding.Latin1.GetBytes(cs.ToString());
            int contentNo = 5 + 2 * objs.Count(o => false) ; // placeholder, numbering computed below
            objs.Add(Array.Empty<byte>());   // page object, filled after we know its content number
            objs.Add(Encoding.Latin1.GetBytes($"<< /Length {data.Length} >>\nstream\n").Concat(data).Concat(Encoding.Latin1.GetBytes("\nendstream")).ToArray());
        }
        for (int i = 0; i < nPages; i++)
            objs[4 + 2 * i] = Encoding.Latin1.GetBytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Inv(st.PageWidthPt)} {Inv(st.PageHeightPt)}] /Resources << /Font << /F1 3 0 R >> >> /Contents {6 + 2 * i} 0 R >>");

        using var ms = new MemoryStream();
        void W(string s) { var b = Encoding.Latin1.GetBytes(s); ms.Write(b, 0, b.Length); }
        W("%PDF-1.4\n%\u00E2\u00E3\u00CF\u00D3\n");
        var offsets = new List<long>();
        for (int i = 0; i < objs.Count; i++)
        {
            offsets.Add(ms.Position);
            W($"{i + 1} 0 obj\n"); ms.Write(objs[i], 0, objs[i].Length); W("\nendobj\n");
        }
        long xref = ms.Position;
        W($"xref\n0 {objs.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) W($"{o:0000000000} 00000 n \n");
        W($"trailer\n<< /Size {objs.Count + 1} /Root 1 0 R /Info 4 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return ms.ToArray();
    }

    static string PdfEsc(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s) { if (ch == '(' || ch == ')' || ch == '\\') sb.Append('\\').Append(ch); else if (ch < 256) sb.Append(ch); }
        return sb.ToString();
    }
}

/// <summary>Deterministic text edits used for the "minor/moderate edit" and "reordered" documents.</summary>
public static class TextEdits
{
    public static List<string> ChangeWords(IReadOnlyList<string> paras, double fraction, int seed)
    {
        var rnd = new Random(seed);
        var vocab = paras.SelectMany(p => p.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(w => w.All(char.IsLetter) && w.Length > 3).Distinct().OrderBy(w => w, StringComparer.Ordinal).ToList();
        if (vocab.Count == 0) vocab.Add("changed");
        var result = new List<string>(paras.Count);
        foreach (var p in paras)
        {
            var words = p.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < words.Length; i++)
            {
                if (rnd.NextDouble() >= fraction) continue;
                string w = words[i], repl;
                int guard = 0;
                do { repl = vocab[rnd.Next(vocab.Count)]; } while (string.Equals(repl, w, StringComparison.OrdinalIgnoreCase) && ++guard < 20);
                words[i] = repl;
            }
            result.Add(string.Join(' ', words));
        }
        return result;
    }

    public static List<string> Shuffle(IReadOnlyList<string> paras, int seed)
    {
        var rnd = new Random(seed); var l = paras.ToList();
        for (int i = l.Count - 1; i > 0; i--) { int j = rnd.Next(i + 1); (l[i], l[j]) = (l[j], l[i]); }
        return l;
    }

    public static List<string> FirstFraction(IReadOnlyList<string> paras, double fraction)
    {
        long total = paras.Sum(p => (long)p.Length), acc = 0; var r = new List<string>();
        foreach (var p in paras) { if (acc >= total * fraction) break; r.Add(p); acc += p.Length; }
        return r;
    }

    public static int WordCount(IEnumerable<string> paras) => paras.Sum(p => p.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
}
