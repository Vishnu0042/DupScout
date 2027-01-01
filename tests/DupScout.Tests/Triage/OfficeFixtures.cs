using System.IO.Compression;
using System.Text;

namespace DupScout.Tests.Triage;

/// <summary>Small but well-formed OOXML files with the real namespaces and relationships (Word, Excel and PowerPoint open them).</summary>
public static class OfficeFixtures
{
    private const string Pkg = "http://schemas.openxmlformats.org/package/2006";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string Ooxml = "application/vnd.openxmlformats-officedocument";

    /// <summary>A valid 2x1 PNG.</summary>
    public static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAIAAAB7QOjdAAAAD0lEQVR4nGP4z8DA8P8/AAj+Av6xMrqrAAAAAElFTkSuQmCC");

    private static void Put(ZipArchive z, string name, string xml)
    {
        using var w = new StreamWriter(z.CreateEntry(name).Open(), new UTF8Encoding(false));
        w.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" + xml);
    }
    private static void Bytes(ZipArchive z, string name, byte[] data) { using var s = z.CreateEntry(name).Open(); s.Write(data); }

    private static void Rels(ZipArchive z, string name, params (string Id, string Type, string Target)[] rels) =>
        Put(z, name, $"<Relationships xmlns=\"{Pkg}/relationships\">" + string.Concat(rels.Select(r => $"<Relationship Id=\"{r.Id}\" Type=\"{Rel}/{r.Type}\" Target=\"{r.Target}\"/>")) + "</Relationships>");

    private static void Types(ZipArchive z, params (string Part, string Type)[] parts) =>
        Put(z, "[Content_Types].xml", $"<Types xmlns=\"{Pkg}/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Default Extension=\"png\" ContentType=\"image/png\"/>"
            + string.Concat(parts.Select(p => $"<Override PartName=\"/{p.Part}\" ContentType=\"{p.Type}\"/>")) + "</Types>");

    private static ZipArchive Create(string path) => new(File.Create(path), ZipArchiveMode.Create);

    public static void Docx(string path, string heading = "Quarterly report")
    {
        using var z = Create(path);
        Types(z, ("word/document.xml", Ooxml + ".wordprocessingml.document.main+xml"), ("word/styles.xml", Ooxml + ".wordprocessingml.styles+xml"), ("word/numbering.xml", Ooxml + ".wordprocessingml.numbering+xml"));
        Rels(z, "_rels/.rels", ("rId1", "officeDocument", "word/document.xml"));
        Rels(z, "word/_rels/document.xml.rels", ("rId1", "styles", "styles.xml"), ("rId2", "numbering", "numbering.xml"), ("rId3", "image", "media/image1.png"));
        Put(z, "word/styles.xml", $"<w:styles xmlns:w=\"{W}\"><w:style w:type=\"paragraph\" w:styleId=\"Heading1\"><w:name w:val=\"heading 1\"/></w:style></w:styles>");
        Put(z, "word/numbering.xml", $"<w:numbering xmlns:w=\"{W}\"><w:abstractNum w:abstractNumId=\"0\"><w:lvl w:ilvl=\"0\"><w:numFmt w:val=\"decimal\"/></w:lvl></w:abstractNum><w:num w:numId=\"1\"><w:abstractNumId w:val=\"0\"/></w:num></w:numbering>");
        string Para(string text, string pr = "", string rpr = "") => $"<w:p><w:pPr>{pr}</w:pPr><w:r><w:rPr>{rpr}</w:rPr><w:t xml:space=\"preserve\">{text}</w:t></w:r></w:p>";
        string Item(string text) => Para(text, "<w:numPr><w:ilvl w:val=\"0\"/><w:numId w:val=\"1\"/></w:numPr>");
        string Cell(string text) => $"<w:tc><w:tcPr><w:tcW w:w=\"2400\" w:type=\"dxa\"/></w:tcPr>{Para(text)}</w:tc>";
        const string wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing", pic = "http://schemas.openxmlformats.org/drawingml/2006/picture";
        Put(z, "word/document.xml", $"<w:document xmlns:w=\"{W}\" xmlns:r=\"{Rel}\" xmlns:wp=\"{wp}\" xmlns:a=\"{A}\" xmlns:pic=\"{pic}\"><w:body>"
            + Para(heading, "<w:pStyle w:val=\"Heading1\"/>")
            + "<w:p><w:r><w:t xml:space=\"preserve\">Plain, then </w:t></w:r><w:r><w:rPr><w:b/></w:rPr><w:t>bold words</w:t></w:r><w:r><w:rPr><w:color w:val=\"C00000\"/><w:i/></w:rPr><w:t xml:space=\"preserve\"> and red italics.</w:t></w:r></w:p>"
            + Item("First step") + Item("Second step")
            + "<w:tbl><w:tblPr><w:tblW w:w=\"4800\" w:type=\"dxa\"/></w:tblPr><w:tblGrid><w:gridCol w:w=\"2400\"/><w:gridCol w:w=\"2400\"/></w:tblGrid><w:tr>" + Cell("Region") + Cell("Sales") + "</w:tr><w:tr>" + Cell("North") + Cell("1200") + "</w:tr></w:tbl>"
            + $"<w:p><w:r><w:drawing><wp:inline><wp:extent cx=\"914400\" cy=\"457200\"/><wp:docPr id=\"1\" name=\"Picture\"/><a:graphic><a:graphicData uri=\"{pic}\"><pic:pic><pic:nvPicPr><pic:cNvPr id=\"1\" name=\"image1.png\"/><pic:cNvPicPr/></pic:nvPicPr><pic:blipFill><a:blip r:embed=\"rId3\"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill><pic:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"914400\" cy=\"457200\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>"
            + "<w:sectPr/></w:body></w:document>");
        Bytes(z, "word/media/image1.png", Png);
    }

    public static void Xlsx(string path)
    {
        using var z = Create(path);
        Types(z, ("xl/workbook.xml", Ooxml + ".spreadsheetml.sheet.main+xml"), ("xl/worksheets/sheet1.xml", Ooxml + ".spreadsheetml.worksheet+xml"),
            ("xl/worksheets/sheet2.xml", Ooxml + ".spreadsheetml.worksheet+xml"), ("xl/sharedStrings.xml", Ooxml + ".spreadsheetml.sharedStrings+xml"), ("xl/styles.xml", Ooxml + ".spreadsheetml.styles+xml"));
        Rels(z, "_rels/.rels", ("rId1", "officeDocument", "xl/workbook.xml"));
        Rels(z, "xl/_rels/workbook.xml.rels", ("rId1", "worksheet", "worksheets/sheet2.xml"), ("rId2", "worksheet", "worksheets/sheet1.xml"), ("rId3", "sharedStrings", "sharedStrings.xml"), ("rId4", "styles", "styles.xml"));
        Put(z, "xl/workbook.xml", $"<workbook xmlns=\"{S}\" xmlns:r=\"{Rel}\"><sheets><sheet name=\"Sales\" sheetId=\"1\" r:id=\"rId2\"/><sheet name=\"Notes\" sheetId=\"2\" r:id=\"rId1\"/></sheets></workbook>");
        Put(z, "xl/styles.xml", $"<styleSheet xmlns=\"{S}\"><fonts count=\"1\"><font/></fonts><fills count=\"1\"><fill/></fills><borders count=\"1\"><border/></borders><cellStyleXfs count=\"1\"><xf/></cellStyleXfs><cellXfs count=\"4\"><xf numFmtId=\"0\"/><xf numFmtId=\"10\" applyNumberFormat=\"1\"/><xf numFmtId=\"14\" applyNumberFormat=\"1\"/><xf numFmtId=\"4\" applyNumberFormat=\"1\"/></cellXfs></styleSheet>");
        var strings = new[] { "Region", "Total", "Share", "Date", "North", "second sheet" };
        Put(z, "xl/sharedStrings.xml", $"<sst xmlns=\"{S}\" count=\"{strings.Length}\" uniqueCount=\"{strings.Length}\">" + string.Concat(strings.Select(s => $"<si><t>{s}</t></si>")) + "</sst>");
        string Str(string r, int i) => $"<c r=\"{r}\" t=\"s\"><v>{i}</v></c>";
        Put(z, "xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"{S}\"><sheetData><row r=\"1\">{Str("A1", 0)}{Str("B1", 1)}{Str("C1", 2)}{Str("D1", 3)}</row>"
            + $"<row r=\"2\">{Str("A2", 4)}<c r=\"C2\" s=\"1\"><v>0.25</v></c><c r=\"D2\" s=\"2\"><v>45352</v></c></row>"
            + "<row r=\"4\"><c r=\"B4\" s=\"3\"><v>1234.5</v></c><c r=\"C4\" t=\"b\"><v>1</v></c></row></sheetData></worksheet>");
        Put(z, "xl/worksheets/sheet2.xml", $"<worksheet xmlns=\"{S}\"><sheetData><row r=\"1\">{Str("A1", 5)}</row></sheetData></worksheet>");
    }

    public static void Pptx(string path)
    {
        using var z = Create(path);
        const string slideType = Ooxml + ".presentationml.slide+xml";
        Types(z, ("ppt/presentation.xml", Ooxml + ".presentationml.presentation.main+xml"), ("ppt/slides/slide1.xml", slideType), ("ppt/slides/slide2.xml", slideType),
            ("ppt/slideLayouts/slideLayout1.xml", Ooxml + ".presentationml.slideLayout+xml"), ("ppt/slideMasters/slideMaster1.xml", Ooxml + ".presentationml.slideMaster+xml"), ("ppt/theme/theme1.xml", Ooxml + ".theme+xml"));
        Rels(z, "_rels/.rels", ("rId1", "officeDocument", "ppt/presentation.xml"));
        string ns = $"xmlns:a=\"{A}\" xmlns:r=\"{Rel}\" xmlns:p=\"{P}\"";
        const string tree = "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>";
        string Xfrm(long x, long y, long cx, long cy) => $"<a:xfrm><a:off x=\"{x}\" y=\"{y}\"/><a:ext cx=\"{cx}\" cy=\"{cy}\"/></a:xfrm>";
        string Title(string text, string spPr = "") => $"<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Title\"/><p:cNvSpPr/><p:nvPr><p:ph type=\"title\"/></p:nvPr></p:nvSpPr><p:spPr>{spPr}</p:spPr><p:txBody><a:bodyPr/><a:p><a:r><a:rPr lang=\"en-US\"/><a:t>{text}</a:t></a:r></a:p></p:txBody></p:sp>";
        Rels(z, "ppt/_rels/presentation.xml.rels", ("rId1", "slideMaster", "slideMasters/slideMaster1.xml"), ("rId2", "slide", "slides/slide2.xml"), ("rId3", "slide", "slides/slide1.xml"), ("rId4", "theme", "theme/theme1.xml"));
        Put(z, "ppt/presentation.xml", $"<p:presentation {ns}><p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rId1\"/></p:sldMasterIdLst><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId2\"/><p:sldId id=\"257\" r:id=\"rId3\"/></p:sldIdLst><p:sldSz cx=\"9144000\" cy=\"6858000\"/><p:notesSz cx=\"6858000\" cy=\"9144000\"/></p:presentation>");
        Rels(z, "ppt/slides/_rels/slide2.xml.rels", ("rId1", "slideLayout", "../slideLayouts/slideLayout1.xml"), ("rId2", "image", "../media/image1.png"));
        Put(z, "ppt/slides/slide2.xml", $"<p:sld {ns}><p:cSld><p:spTree>{tree}{Title("First slide")}<p:pic><p:nvPicPr><p:cNvPr id=\"3\" name=\"Picture\"/><p:cNvPicPr/><p:nvPr/></p:nvPicPr><p:blipFill><a:blip r:embed=\"rId2\"/><a:stretch><a:fillRect/></a:stretch></p:blipFill><p:spPr>{Xfrm(914400, 2286000, 3657600, 1828800)}<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></p:spPr></p:pic></p:spTree></p:cSld></p:sld>");
        Rels(z, "ppt/slides/_rels/slide1.xml.rels", ("rId1", "slideLayout", "../slideLayouts/slideLayout1.xml"));
        Put(z, "ppt/slides/slide1.xml", $"<p:sld {ns}><p:cSld><p:spTree>{tree}{Title("Second slide", Xfrm(457200, 457200, 8229600, 914400))}</p:spTree></p:cSld></p:sld>");
        Rels(z, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", ("rId1", "slideMaster", "../slideMasters/slideMaster1.xml"));
        Put(z, "ppt/slideLayouts/slideLayout1.xml", $"<p:sldLayout {ns}><p:cSld><p:spTree>{tree}{Title("layout", Xfrm(457200, 228600, 8229600, 1143000))}</p:spTree></p:cSld></p:sldLayout>");
        Rels(z, "ppt/slideMasters/_rels/slideMaster1.xml.rels", ("rId1", "slideLayout", "../slideLayouts/slideLayout1.xml"), ("rId2", "theme", "../theme/theme1.xml"));
        Put(z, "ppt/slideMasters/slideMaster1.xml", $"<p:sldMaster {ns}><p:cSld><p:spTree>{tree}</p:spTree></p:cSld><p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/><p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst></p:sldMaster>");
        string Color(string n, string v) => $"<a:{n}><a:srgbClr val=\"{v}\"/></a:{n}>";
        const string fill = "<a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill>", line = "<a:ln><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln>", effect = "<a:effectStyle><a:effectLst/></a:effectStyle>";
        Put(z, "ppt/theme/theme1.xml", $"<a:theme xmlns:a=\"{A}\" name=\"t\"><a:themeElements><a:clrScheme name=\"c\">{Color("dk1", "000000")}{Color("lt1", "FFFFFF")}{Color("dk2", "1F497D")}{Color("lt2", "EEECE1")}{Color("accent1", "4F81BD")}{Color("accent2", "C0504D")}{Color("accent3", "9BBB59")}{Color("accent4", "8064A2")}{Color("accent5", "4BACC6")}{Color("accent6", "F79646")}{Color("hlink", "0000FF")}{Color("folHlink", "800080")}</a:clrScheme><a:fontScheme name=\"f\"><a:majorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:majorFont><a:minorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:minorFont></a:fontScheme><a:fmtScheme name=\"m\"><a:fillStyleLst>{fill}{fill}{fill}</a:fillStyleLst><a:lnStyleLst>{line}{line}{line}</a:lnStyleLst><a:effectStyleLst>{effect}{effect}{effect}</a:effectStyleLst><a:bgFillStyleLst>{fill}{fill}{fill}</a:bgFillStyleLst></a:fmtScheme></a:themeElements></a:theme>");
        Bytes(z, "ppt/media/image1.png", Png);
    }
}
