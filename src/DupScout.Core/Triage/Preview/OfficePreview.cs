using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using DupScout.Core.Analysis.Documents;

namespace DupScout.Core.Triage.Preview;

// ---------- Word ----------
public sealed record DocRun(string Text, bool Bold = false, bool Italic = false, bool Underline = false, double? Points = null, string? Color = null);
public abstract record DocBlock;
public sealed record DocParagraph(IReadOnlyList<DocRun> Runs, int Heading = 0, string? Bullet = null, string Align = "") : DocBlock;
public sealed record DocTable(IReadOnlyList<IReadOnlyList<IReadOnlyList<DocBlock>>> Rows) : DocBlock;
public sealed record DocImage(byte[] Data, double Width, double Height) : DocBlock;      // size in 96 dpi pixels, 0 = natural
public sealed record DocData(IReadOnlyList<DocBlock> Blocks, bool Truncated);

// ---------- Excel ----------
public sealed record SheetData(string Name, IReadOnlyList<string[]> Rows, int Columns, bool Truncated);

// ---------- PowerPoint ----------
public sealed record SlideParagraph(IReadOnlyList<DocRun> Runs, bool Bullet, string Align);
/// <summary>Position and size in slide points.</summary>
public sealed record SlideShape(double X, double Y, double Width, double Height, IReadOnlyList<SlideParagraph> Text, byte[]? Picture, string? Fill, bool Title);
public sealed record SlideData(IReadOnlyList<SlideShape> Shapes, string Background);
public sealed record DeckData(double Width, double Height, IReadOnlyList<SlideData> Slides, bool Truncated);

/// <summary>
/// Readable previews of OOXML documents: text layout, headings, lists, tables and pictures. Not a layout engine - an approximation.
/// Same safety limits as the text extractors (no DTDs, zip-bomb guards), plus caps on what is shown. Damaged input returns null.
/// </summary>
public static class OfficePreview
{
    private const long MaxPart = 16L << 20, MaxPictureBytes = 16L << 20, MaxPicturesTotal = 64L << 20;
    private const int MaxBlocks = 1500, MaxRows = 1000, MaxColumns = 100, MaxSheets = 30, MaxSlides = 200;
    // what is handed to the UI is laid out on the UI thread, so it is capped in every dimension, not just in paragraphs
    private const int MaxRuns = 6000, MaxChars = 300_000, MaxCells = 2000, MaxDepth = 100;

    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rels = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";

    private static T? Read<T>(string path, Func<SafeZip, T?> read) where T : class
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = SafeZip.Open(fs);
            return zip == null ? null : read(zip);
        }
        catch (Exception e) when (e is InvalidDataException or XmlException or IOException or ArgumentException or FormatException or OverflowException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException) { return null; }
    }

    private static XElement? Part(SafeZip z, string name)
    {
        using var s = z.Open(name);
        if (s == null) return null;
        using var limited = new LimitedStream(s, MaxPart);
        using var r = Reader(limited);
        return XDocument.Load(r, LoadOptions.PreserveWhitespace).Root;
    }

    private static XmlReader Reader(Stream s) => new Shallow(Xml.Create(s));

    /// <summary>
    /// Refuses deeply nested XML while it is being read. Building the tree of such a part takes quadratic time (a few kilobytes: minutes, with no way to
    /// cancel) and walking it recursively can overflow the stack. Real Office files stay far below the limit.
    /// </summary>
    private sealed class Shallow(XmlReader inner) : XmlReader
    {
        public override bool Read()
        {
            var more = inner.Read();
            if (more && inner.Depth > MaxDepth) throw new InvalidDataException("XML nested too deeply");
            return more;
        }
        public override int AttributeCount => inner.AttributeCount;
        public override string BaseURI => inner.BaseURI;
        public override int Depth => inner.Depth;
        public override bool EOF => inner.EOF;
        public override bool IsEmptyElement => inner.IsEmptyElement;
        public override string LocalName => inner.LocalName;
        public override string NamespaceURI => inner.NamespaceURI;
        public override XmlNameTable NameTable => inner.NameTable;
        public override XmlNodeType NodeType => inner.NodeType;
        public override string Prefix => inner.Prefix;
        public override ReadState ReadState => inner.ReadState;
        public override string Value => inner.Value;
        public override string GetAttribute(int i) => inner.GetAttribute(i);
        public override string? GetAttribute(string name) => inner.GetAttribute(name);
        public override string? GetAttribute(string name, string? ns) => inner.GetAttribute(name, ns);
        public override string? LookupNamespace(string prefix) => inner.LookupNamespace(prefix);
        public override bool MoveToAttribute(string name) => inner.MoveToAttribute(name);
        public override bool MoveToAttribute(string name, string? ns) => inner.MoveToAttribute(name, ns);
        public override bool MoveToElement() => inner.MoveToElement();
        public override bool MoveToFirstAttribute() => inner.MoveToFirstAttribute();
        public override bool MoveToNextAttribute() => inner.MoveToNextAttribute();
        public override bool ReadAttributeValue() => inner.ReadAttributeValue();
        public override void ResolveEntity() => inner.ResolveEntity();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); }
    }

    /// <summary>Relationship id -> part name, for the part <paramref name="of"/>.</summary>
    private static Dictionary<string, string> Relations(SafeZip z, string of, out Dictionary<string, string> byType)
    {
        var slash = of.LastIndexOf('/');
        var folder = of[..(slash + 1)];
        var map = new Dictionary<string, string>(); byType = new();
        foreach (var e in Part(z, folder + "_rels/" + of[(slash + 1)..] + ".rels")?.Elements(Rels + "Relationship") ?? Enumerable.Empty<XElement>())
        {
            if ((string?)e.Attribute("TargetMode") == "External") continue;           // never followed
            var target = (string?)e.Attribute("Target") ?? "";
            var parts = new List<string>(target.StartsWith('/') ? Array.Empty<string>() : folder.Split('/', StringSplitOptions.RemoveEmptyEntries));
            foreach (var segment in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
                if (segment == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); } else if (segment != ".") parts.Add(segment);
            var full = string.Join('/', parts);
            map[(string?)e.Attribute("Id") ?? ""] = full;
            var type = (string?)e.Attribute("Type") ?? "";
            byType.TryAdd(type[(type.LastIndexOf('/') + 1)..], full);
        }
        return map;
    }

    private sealed class Pictures(SafeZip zip)
    {
        private long _total;
        public byte[]? Load(string? part)
        {
            if (part == null || _total >= MaxPicturesTotal) return null;
            using var s = zip.Open(part);
            if (s == null) return null;
            var ms = new MemoryStream();
            var buffer = new byte[81920]; int n;
            while ((n = s.Read(buffer)) > 0) { ms.Write(buffer, 0, n); if (ms.Length > MaxPictureBytes) return null; }
            _total += ms.Length;
            return ms.ToArray();
        }
    }

    private static int Int(XAttribute? a, int fallback = 0) => int.TryParse(a?.Value, out var v) ? v : fallback;
    // infinite or absurd sizes from a damaged file must not reach a WPF Width
    private static double Num(XAttribute? a, double fallback = 0) => double.TryParse(a?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && Math.Abs(v) < 1e10 ? v : fallback;
    private static bool On(XElement? e) => e != null && (string?)e.Attribute(W + "val") is not ("0" or "false" or "none");

    // ================= DOCX =================
    public static DocData? Docx(string path) => Read(path, z =>
    {
        var body = Part(z, "word/document.xml")?.Element(W + "body");
        if (body == null) return null;
        var rels = Relations(z, "word/document.xml", out _);
        var headings = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var style in Part(z, "word/styles.xml")?.Elements(W + "style") ?? Enumerable.Empty<XElement>())
        {
            var id = (string?)style.Attribute(W + "styleId") ?? "";
            var name = (string?)style.Element(W + "name")?.Attribute(W + "val") ?? id;
            var outline = style.Element(W + "pPr")?.Element(W + "outlineLvl");
            if (name.StartsWith("heading ", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[8..], out var level)) headings[id] = level;
            else if (name.Equals("Title", StringComparison.OrdinalIgnoreCase)) headings[id] = 1;
            else if (outline != null) headings[id] = Int(outline.Attribute(W + "val")) + 1;
        }
        // which lists are numbered (the rest are bullets)
        var numbering = Part(z, "word/numbering.xml");
        var abstracts = numbering?.Elements(W + "abstractNum").ToDictionary(e => (string?)e.Attribute(W + "abstractNumId") ?? "",
            e => (string?)e.Elements(W + "lvl").FirstOrDefault()?.Element(W + "numFmt")?.Attribute(W + "val") ?? "bullet") ?? new();
        var numbered = numbering?.Elements(W + "num").Where(n => abstracts.GetValueOrDefault((string?)n.Element(W + "abstractNumId")?.Attribute(W + "val") ?? "", "bullet") != "bullet")
            .Select(n => (string?)n.Attribute(W + "numId") ?? "").ToHashSet() ?? new();

        var pictures = new Pictures(z);
        var counters = new Dictionary<string, int>();
        int count = 0, runCount = 0, cells = 0; long chars = 0; bool truncated = false;

        List<DocBlock> Blocks(XElement container, int depth)
        {
            var list = new List<DocBlock>();
            foreach (var e in container.Elements())
            {
                if (count >= MaxBlocks) { truncated = true; break; }
                if (e.Name == W + "p") Paragraph(e, list);
                else if (e.Name == W + "tbl" && depth < 3)
                {
                    count++;
                    var rows = new List<IReadOnlyList<IReadOnlyList<DocBlock>>>();
                    foreach (var tr in e.Elements(W + "tr"))
                    {
                        if (rows.Count >= 300 || cells >= MaxCells) { truncated = true; break; }
                        var row = tr.Elements(W + "tc").Take(30).Select(tc => { cells++; return (IReadOnlyList<DocBlock>)Blocks(tc, depth + 1); }).ToList();
                        rows.Add(row);
                    }
                    list.Add(new DocTable(rows));
                }
                else if (e.Name == W + "sdt" && e.Element(W + "sdtContent") is { } content) list.AddRange(Blocks(content, depth));   // bounded by MaxDepth
            }
            return list;
        }

        void Paragraph(XElement p, List<DocBlock> into)
        {
            count++;
            var pr = p.Element(W + "pPr");
            var styleId = (string?)pr?.Element(W + "pStyle")?.Attribute(W + "val") ?? "";
            int heading = headings.GetValueOrDefault(styleId);
            string? bullet = null;
            if (pr?.Element(W + "numPr")?.Element(W + "numId")?.Attribute(W + "val")?.Value is { } num && num != "0")
                bullet = numbered.Contains(num) ? (counters[num] = counters.GetValueOrDefault(num) + 1) + "." : "•";
            var runs = new List<DocRun>(); var drawings = new List<XElement>();
            foreach (var r in p.Descendants(W + "r"))
            {
                if (runCount >= MaxRuns || chars >= MaxChars) { truncated = true; break; }
                var rp = r.Element(W + "rPr");
                var text = new StringBuilder();
                foreach (var c in r.Elements())
                {
                    if (c.Name == W + "t") text.Append(c.Value);
                    else if (c.Name == W + "tab") text.Append('\t');
                    else if (c.Name == W + "br" || c.Name == W + "cr") text.Append('\n');
                    else if (c.Name == W + "drawing") drawings.Add(c);
                }
                if (text.Length == 0) continue;
                if (text.Length > MaxChars - chars) { text.Length = (int)(MaxChars - chars); truncated = true; }
                chars += text.Length; runCount++;
                var color = (string?)rp?.Element(W + "color")?.Attribute(W + "val");
                var half = Num(rp?.Element(W + "sz")?.Attribute(W + "val"));
                runs.Add(new DocRun(text.ToString(), On(rp?.Element(W + "b")), On(rp?.Element(W + "i")), On(rp?.Element(W + "u")),
                    half > 0 ? half / 2 : null, color is { Length: 6 } ? "#" + color : null));
            }
            if (runs.Count > 0 || drawings.Count == 0) into.Add(new DocParagraph(runs, heading, bullet, (string?)pr?.Element(W + "jc")?.Attribute(W + "val") ?? ""));
            foreach (var d in drawings)
            {
                var id = (string?)d.Descendants(A + "blip").FirstOrDefault()?.Attribute(R + "embed");
                if (id == null || pictures.Load(rels.GetValueOrDefault(id)) is not { } data) continue;
                var extent = d.Descendants(Wp + "extent").FirstOrDefault();
                into.Add(new DocImage(data, Num(extent?.Attribute("cx")) / 9525, Num(extent?.Attribute("cy")) / 9525));
            }
        }

        var blocks = Blocks(body, 0);
        return new DocData(blocks, truncated);
    });

    // ================= XLSX =================
    public static IReadOnlyList<SheetData>? Xlsx(string path, CancellationToken ct = default) => Read<IReadOnlyList<SheetData>>(path, z =>
    {
        var workbook = Part(z, "xl/workbook.xml");
        if (workbook == null) return null;
        var rels = Relations(z, "xl/workbook.xml", out var byType);
        bool date1904 = (string?)workbook.Element(S + "workbookPr")?.Attribute("date1904") is "1" or "true";
        var shared = SharedStrings(z, byType.GetValueOrDefault("sharedStrings") ?? "xl/sharedStrings.xml", ct);
        var styles = NumberStylesOf(Part(z, byType.GetValueOrDefault("styles") ?? "xl/styles.xml"));
        var sheets = new List<SheetData>();
        foreach (var sheet in workbook.Element(S + "sheets")?.Elements(S + "sheet").Take(MaxSheets) ?? Enumerable.Empty<XElement>())
        {
            ct.ThrowIfCancellationRequested();
            if (rels.GetValueOrDefault((string?)sheet.Attribute(R + "id") ?? "") is not { } part) continue;
            sheets.Add(Sheet(z, part, (string?)sheet.Attribute("name") ?? "Sheet", shared, styles, date1904, ct));
        }
        return sheets.Count == 0 ? null : sheets;
    });

    private static List<string> SharedStrings(SafeZip z, string part, CancellationToken ct)
    {
        var list = new List<string>();
        using var s = z.Open(part);
        if (s == null) return list;
        using var r = Reader(s);
        long chars = 0;
        while (chars < 4_000_000 && r.ReadToFollowing("si", S.NamespaceName))
        {
            ct.ThrowIfCancellationRequested();
            using var sub = r.ReadSubtree();
            var si = XElement.Load(sub);
            var text = string.Concat(si.Descendants(S + "t").Where(t => t.Parent?.Name != S + "rPh").Select(t => t.Value));
            chars += text.Length;
            list.Add(text);
        }
        return list;
    }

    private enum NumberKind { General, Date, Time, DateTime, Percent, Fixed2 }

    private static List<NumberKind> NumberStylesOf(XElement? styles)
    {
        var custom = new Dictionary<int, NumberKind>();
        foreach (var f in styles?.Element(S + "numFmts")?.Elements(S + "numFmt") ?? Enumerable.Empty<XElement>())
        {
            var raw = ((string?)f.Attribute("formatCode") ?? "").ToLowerInvariant();
            if (raw.Length > 255) raw = raw[..255];      // Excel's own limit; the expression below is quadratic on hostile input
            var code = System.Text.RegularExpressions.Regex.Replace(raw, "\"[^\"]*\"|\\[[^\\]]*\\]|\\\\.", "");
            bool date = code.Contains('y') || code.Contains('d'), time = code.Contains('h') || code.Contains('s');
            custom[Int(f.Attribute("numFmtId"))] = date && time ? NumberKind.DateTime : date ? NumberKind.Date : time ? NumberKind.Time : code.Contains('%') ? NumberKind.Percent : code.Contains("0.00") ? NumberKind.Fixed2 : NumberKind.General;
        }
        return styles?.Element(S + "cellXfs")?.Elements(S + "xf").Select(x => Int(x.Attribute("numFmtId")) switch
        {
            >= 14 and <= 17 => NumberKind.Date, >= 18 and <= 21 => NumberKind.Time, 22 => NumberKind.DateTime, >= 45 and <= 47 => NumberKind.Time,
            9 or 10 => NumberKind.Percent, 2 or 4 => NumberKind.Fixed2, var id => custom.GetValueOrDefault(id),
        }).ToList() ?? new();
    }

    private static SheetData Sheet(SafeZip z, string part, string name, List<string> shared, List<NumberKind> styles, bool date1904, CancellationToken ct)
    {
        var rows = new List<string[]>(); int width = 0; bool truncated = false;
        using var s = z.Open(part);
        if (s == null) return new SheetData(name, rows, 0, false);
        using var r = Reader(s);
        while (r.ReadToFollowing("row", S.NamespaceName))
        {
            ct.ThrowIfCancellationRequested();
            int number = int.TryParse(r.GetAttribute("r"), out var n) ? n : rows.Count + 1;
            if (number > MaxRows || rows.Count >= MaxRows) { truncated = true; break; }
            using var sub = r.ReadSubtree();
            var row = XElement.Load(sub);
            var cells = new SortedDictionary<int, string>(); int next = 0;
            foreach (var c in row.Elements(S + "c"))
            {
                int column = ColumnOf((string?)c.Attribute("r")) ?? next;
                next = column + 1;
                if (column >= MaxColumns) { truncated = true; continue; }
                var text = CellText(c, shared, styles, date1904);
                if (text.Length > 0) cells[column] = text.Length > 500 ? text[..500] + "…" : text;
            }
            while (rows.Count < number - 1) rows.Add(Array.Empty<string>());
            var line = new string[cells.Count == 0 ? 0 : cells.Keys.Max() + 1];
            Array.Fill(line, "");
            foreach (var (k, v) in cells) line[k] = v;
            rows.Add(line);
            width = Math.Max(width, line.Length);
        }
        return new SheetData(name, rows, width, truncated);
    }

    private static int? ColumnOf(string? reference)
    {
        if (reference == null) return null;
        int column = 0, i = 0;
        while (i < reference.Length && i < 4 && char.IsAsciiLetterUpper(reference[i])) column = column * 26 + (reference[i++] - 'A' + 1);
        return column == 0 ? null : column - 1;
    }

    private static string CellText(XElement c, List<string> shared, List<NumberKind> styles, bool date1904)
    {
        var type = (string?)c.Attribute("t");
        if (type == "inlineStr") return string.Concat(c.Descendants(S + "t").Select(t => t.Value));
        var v = c.Element(S + "v")?.Value;
        if (v == null) return "";
        if (type == "s") return int.TryParse(v, out var i) && i >= 0 && i < shared.Count ? shared[i] : "";
        if (type == "b") return v == "1" ? "TRUE" : "FALSE";
        if (type is "str" or "e" or "d") return v;
        if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return v;
        int style = Int(c.Attribute("s"), -1);
        var kind = style >= 0 && style < styles.Count ? styles[style] : NumberKind.General;
        if (kind is NumberKind.Date or NumberKind.Time or NumberKind.DateTime && number is >= 0 and < 2_900_000)
        {
            var date = DateTime.FromOADate(number + (date1904 ? 1462 : 0));
            return date.ToString(kind == NumberKind.Date ? "d" : kind == NumberKind.Time ? "T" : "g", CultureInfo.CurrentCulture);
        }
        return kind switch
        {
            NumberKind.Percent => number.ToString("0.##%", CultureInfo.CurrentCulture),
            NumberKind.Fixed2 => number.ToString("#,##0.00", CultureInfo.CurrentCulture),
            _ => number.ToString("0.##########", CultureInfo.CurrentCulture),
        };
    }

    // ================= PPTX =================
    private const double EmuPerPoint = 12700;

    public static DeckData? Pptx(string path, CancellationToken ct = default) => Read(path, z =>
    {
        var presentation = Part(z, "ppt/presentation.xml");
        if (presentation == null) return null;
        var rels = Relations(z, "ppt/presentation.xml", out _);
        var size = presentation.Element(P + "sldSz");
        double width = Num(size?.Attribute("cx"), 9144000) / EmuPerPoint, height = Num(size?.Attribute("cy"), 6858000) / EmuPerPoint;
        var ids = presentation.Element(P + "sldIdLst")?.Elements(P + "sldId").Select(e => (string?)e.Attribute(R + "id") ?? "").ToList() ?? new();
        var pictures = new Pictures(z);
        var parents = new Dictionary<string, (XElement? Root, Dictionary<string, string> ByType)>();
        (XElement? Root, Dictionary<string, string> ByType) Parent(string part)
        {
            if (!parents.TryGetValue(part, out var found)) { Relations(z, part, out var byType); parents[part] = found = (Part(z, part), byType); }
            return found;
        }
        // a layout's placeholders are looked up for every shape on every slide: listed once
        var placeholders = new Dictionary<XElement, List<XElement>>();
        List<XElement> Placeholders(XElement? root)
        {
            if (root == null) return new();
            if (!placeholders.TryGetValue(root, out var found)) placeholders[root] = found = root.Descendants(P + "sp").Where(s => s.Descendants(P + "ph").Any()).Take(100).ToList();
            return found;
        }
        long chars = 0;
        var slides = new List<SlideData>();
        foreach (var id in ids.Take(MaxSlides))
        {
            ct.ThrowIfCancellationRequested();
            if (rels.GetValueOrDefault(id) is not { } part || Part(z, part) is not { } slide) continue;
            var slideRels = Relations(z, part, out var byType);
            var layout = byType.TryGetValue("slideLayout", out var l) ? Parent(l) : default;
            var master = layout.ByType != null && layout.ByType.TryGetValue("slideMaster", out var m) ? Parent(m).Root : null;
            var background = new[] { slide, layout.Root, master }.Select(x => SolidColor(x?.Element(P + "cSld")?.Element(P + "bg")?.Element(P + "bgPr"))).FirstOrDefault(c => c != null) ?? "#FFFFFF";
            var shapes = new List<SlideShape>(); int visited = 0;
            var tree = slide.Element(P + "cSld")?.Element(P + "spTree");
            if (tree != null) Walk(tree, 0, 0, 1, 1, 0);

            void Walk(XElement container, double dx, double dy, double sx, double sy, int depth)
            {
                foreach (var e in container.Elements())
                {
                    if (shapes.Count >= 100 || ++visited > 500) return;
                    if (e.Name == P + "grpSp" && depth < 4)
                    {
                        var x = e.Element(P + "grpSpPr")?.Element(A + "xfrm");
                        var off = x?.Element(A + "off"); var ext = x?.Element(A + "ext"); var chOff = x?.Element(A + "chOff"); var chExt = x?.Element(A + "chExt");
                        double kx = Num(chExt?.Attribute("cx")) > 0 ? Num(ext?.Attribute("cx")) / Num(chExt!.Attribute("cx")) : 1;
                        double ky = Num(chExt?.Attribute("cy")) > 0 ? Num(ext?.Attribute("cy")) / Num(chExt!.Attribute("cy")) : 1;
                        Walk(e, dx + sx * (Num(off?.Attribute("x")) - Num(chOff?.Attribute("x")) * kx), dy + sy * (Num(off?.Attribute("y")) - Num(chOff?.Attribute("y")) * ky), sx * kx, sy * ky, depth + 1);
                        continue;
                    }
                    if (e.Name != P + "sp" && e.Name != P + "pic" && e.Name != P + "graphicFrame") continue;
                    var ph = e.Descendants(P + "ph").FirstOrDefault();
                    var phType = (string?)ph?.Attribute("type") ?? (ph != null ? "body" : null);
                    var xfrm = e.Element(P + "spPr")?.Element(A + "xfrm") ?? e.Element(P + "xfrm")
                        ?? (ph == null ? null : Inherited(Placeholders(layout.Root), ph) ?? Inherited(Placeholders(master), ph));
                    double X = dx + sx * Num(xfrm?.Element(A + "off")?.Attribute("x")), Y = dy + sy * Num(xfrm?.Element(A + "off")?.Attribute("y"));
                    double Cx = sx * Num(xfrm?.Element(A + "ext")?.Attribute("cx")), Cy = sy * Num(xfrm?.Element(A + "ext")?.Attribute("cy"));
                    bool title = phType is "title" or "ctrTitle";
                    if (Cx <= 0 || Cy <= 0) { X = 0.05 * width * EmuPerPoint; Cx = 0.9 * width * EmuPerPoint; Y = (title ? 0.05 : 0.25) * height * EmuPerPoint; Cy = (title ? 0.15 : 0.65) * height * EmuPerPoint; }
                    byte[]? picture = e.Name == P + "pic" && e.Descendants(A + "blip").FirstOrDefault()?.Attribute(R + "embed") is { } embed ? pictures.Load(slideRels.GetValueOrDefault(embed.Value)) : null;
                    double defaultSize = title ? 36 : phType is "body" or "obj" ? 24 : 18;
                    var text = new List<SlideParagraph>();
                    foreach (var p in e.Descendants(A + "p").Take(200))
                    {
                        var runs = new List<DocRun>();
                        foreach (var r in p.Elements())
                        {
                            if (r.Name == A + "br") { runs.Add(new DocRun("\n", Points: defaultSize)); continue; }
                            if (r.Name != A + "r" && r.Name != A + "fld") continue;
                            if (runs.Count >= 100 || chars >= MaxChars) break;
                            var rp = r.Element(A + "rPr");
                            var sz = Num(rp?.Attribute("sz")) / 100;
                            var words = r.Element(A + "t")?.Value ?? "";
                            if (words.Length > 2000) words = words[..2000] + "…";
                            chars += words.Length;
                            runs.Add(new DocRun(words, (string?)rp?.Attribute("b") == "1", (string?)rp?.Attribute("i") == "1", false, sz > 0 ? sz : defaultSize, SolidColor(rp)));
                        }
                        // a table cell's paragraph is shown as a line of its own
                        var pPr = p.Element(A + "pPr");
                        bool bullet = phType == "body" && pPr?.Element(A + "buNone") == null || pPr?.Element(A + "buChar") != null;
                        if (runs.Count > 0) text.Add(new SlideParagraph(runs, bullet, (string?)pPr?.Attribute("algn") ?? (phType == "ctrTitle" || phType == "subTitle" ? "ctr" : "")));
                    }
                    var fill = e.Name == P + "sp" ? SolidColor(e.Element(P + "spPr")) : null;
                    if (picture != null || text.Count > 0 || fill != null || e.Name == P + "pic")
                        shapes.Add(new SlideShape(X / EmuPerPoint, Y / EmuPerPoint, Cx / EmuPerPoint, Cy / EmuPerPoint, text, picture, fill, title));
                }
            }
            slides.Add(new SlideData(shapes, background));
        }
        return slides.Count == 0 && ids.Count > 0 ? null : new DeckData(width, height, slides, ids.Count > MaxSlides);
    });

    private static string? SolidColor(XElement? properties) =>
        (string?)properties?.Element(A + "solidFill")?.Element(A + "srgbClr")?.Attribute("val") is { Length: 6 } v ? "#" + v : null;

    private static XElement? Inherited(List<XElement> shapes, XElement ph)
    {
        var index = (string?)ph.Attribute("idx"); var type = (string?)ph.Attribute("type") ?? "body";
        var match = shapes.FirstOrDefault(s => index != null && (string?)s.Descendants(P + "ph").First().Attribute("idx") == index)
            ?? shapes.FirstOrDefault(s => ((string?)s.Descendants(P + "ph").First().Attribute("type") ?? "body") == (type == "ctrTitle" ? "title" : type == "subTitle" ? "body" : type));
        return match?.Element(P + "spPr")?.Element(A + "xfrm");
    }
}
