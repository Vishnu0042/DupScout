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
    private const int MaxSlideRuns = 2000;
    private const long MaxCellChars = 8_000_000;
    private const int MaxPartName = 1024, MaxRelations = 20_000;     // characters of one part name / internal relationships of one part
    private const int MaxItemNodes = 500_000;                        // XML nodes of one spreadsheet row or shared string (a full 16,384-cell row has ~100,000)
    private const int MaxPictures = 200, MaxBlocks = 1500, MaxRows = 1000, MaxColumns = 100, MaxSheets = 30, MaxSlides = 200;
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

    private static XElement? Part(SafeZip z, string name, CancellationToken ct)
    {
        using var s = z.Open(name);
        if (s == null) return null;
        using var limited = new LimitedStream(s, MaxPart);
        using var r = Reader(limited, ct);
        return XDocument.Load(r, LoadOptions.PreserveWhitespace).Root;
    }

    // a lower depth than for text extraction: the tree built here is also walked recursively
    private static GuardedXmlReader Reader(Stream s, CancellationToken ct) { var r = Xml.Create(s, MaxDepth); r.Cancel = ct; return r; }

    /// <summary>Relationship id -> part name, for the part <paramref name="of"/>.</summary>
    private static Dictionary<string, string> Relations(SafeZip z, string of, out Dictionary<string, string> byType, CancellationToken ct)
    {
        // the folder is joined onto every target, so a long one repeated over many relationships would take gigabytes
        if (of.Length > MaxPartName) throw new InvalidDataException("part name too long");
        var slash = of.LastIndexOf('/');
        var folder = of[..(slash + 1)];
        var home = folder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var map = new Dictionary<string, string>(); byType = new(); int count = 0;
        foreach (var e in Part(z, folder + "_rels/" + of[(slash + 1)..] + ".rels", ct)?.Elements(Rels + "Relationship") ?? Enumerable.Empty<XElement>())
        {
            if ((string?)e.Attribute("TargetMode") == "External") continue;           // never followed
            var target = (string?)e.Attribute("Target") ?? "";
            if (++count > MaxRelations || target.Length > MaxPartName) throw new InvalidDataException("too many or too long relationships");
            var parts = new List<string>(target.StartsWith('/') ? Array.Empty<string>() : home);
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
        private readonly Dictionary<string, byte[]?> _loaded = new();     // a picture used again is the same array, so it is also decoded once
        public byte[]? Load(string? part)
        {
            if (part == null) return null;
            if (_loaded.TryGetValue(part, out var known)) return known;
            if (_total >= MaxPicturesTotal) return null;
            using var s = zip.Open(part);
            if (s == null) return null;
            var ms = new MemoryStream();
            var buffer = new byte[81920]; int n;
            while ((n = s.Read(buffer)) > 0) { ms.Write(buffer, 0, n); if (ms.Length > MaxPictureBytes) return _loaded[part] = null; }
            _total += ms.Length;
            return _loaded[part] = ms.ToArray();
        }
    }

    private static int Int(XAttribute? a, int fallback = 0) => int.TryParse(a?.Value, out var v) ? v : fallback;
    // infinite or absurd sizes from a damaged file must not reach a WPF Width
    private static double Num(XAttribute? a, double fallback = 0) => double.TryParse(a?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && Math.Abs(v) < 1e10 ? v : fallback;
    private static bool On(XElement? e) => e != null && (string?)e.Attribute(W + "val") is not ("0" or "false" or "none");

    // ================= DOCX =================
    public static DocData? Docx(string path, CancellationToken ct = default) => Read(path, z =>
    {
        var body = Part(z, "word/document.xml", ct)?.Element(W + "body");
        if (body == null) return null;
        var rels = Relations(z, "word/document.xml", out _, ct);
        var headings = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var style in Part(z, "word/styles.xml", ct)?.Elements(W + "style") ?? Enumerable.Empty<XElement>())
        {
            var id = (string?)style.Attribute(W + "styleId") ?? "";
            var name = (string?)style.Element(W + "name")?.Attribute(W + "val") ?? id;
            var outline = style.Element(W + "pPr")?.Element(W + "outlineLvl");
            if (name.StartsWith("heading ", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[8..], out var level)) headings[id] = level;
            else if (name.Equals("Title", StringComparison.OrdinalIgnoreCase)) headings[id] = 1;
            else if (outline != null) headings[id] = Int(outline.Attribute(W + "val")) + 1;
        }
        // which lists are numbered (the rest are bullets)
        var numbering = Part(z, "word/numbering.xml", ct);
        var abstracts = numbering?.Elements(W + "abstractNum").ToDictionary(e => (string?)e.Attribute(W + "abstractNumId") ?? "",
            e => (string?)e.Elements(W + "lvl").FirstOrDefault()?.Element(W + "numFmt")?.Attribute(W + "val") ?? "bullet") ?? new();
        var numbered = numbering?.Elements(W + "num").Where(n => abstracts.GetValueOrDefault((string?)n.Element(W + "abstractNumId")?.Attribute(W + "val") ?? "", "bullet") != "bullet")
            .Select(n => (string?)n.Attribute(W + "numId") ?? "").ToHashSet() ?? new();

        var pictures = new Pictures(z);
        var counters = new Dictionary<string, int>();
        int count = 0, runCount = 0, cells = 0, shown = 0; long chars = 0; bool truncated = false;

        List<DocBlock> Blocks(XElement container, int depth)
        {
            var list = new List<DocBlock>();
            foreach (var e in container.Elements())
            {
                ct.ThrowIfCancellationRequested();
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
                        if (row.Count == 0) cells++;              // an empty row is still a row the window has to draw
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
                if (id == null) continue;
                if (shown >= MaxPictures) { truncated = true; break; }
                if (pictures.Load(rels.GetValueOrDefault(id)) is not { } data) continue;
                shown++;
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
        var workbook = Part(z, "xl/workbook.xml", ct);
        if (workbook == null) return null;
        var rels = Relations(z, "xl/workbook.xml", out var byType, ct);
        bool date1904 = (string?)workbook.Element(S + "workbookPr")?.Attribute("date1904") is "1" or "true";
        var shared = SharedStrings(z, byType.GetValueOrDefault("sharedStrings") ?? "xl/sharedStrings.xml", ct, out var sharedCut);
        var styles = NumberStylesOf(Part(z, byType.GetValueOrDefault("styles") ?? "xl/styles.xml", ct));
        var sheets = new List<SheetData>();
        long room = MaxCellChars;
        var read = new Dictionary<string, SheetData>();          // many sheet entries may name the same part: it is read once
        foreach (var sheet in workbook.Element(S + "sheets")?.Elements(S + "sheet").Take(MaxSheets) ?? Enumerable.Empty<XElement>())
        {
            ct.ThrowIfCancellationRequested();
            if (rels.GetValueOrDefault((string?)sheet.Attribute(R + "id") ?? "") is not { } part) continue;
            if (!read.TryGetValue(part, out var data)) read[part] = data = Sheet(z, part, "", shared, sharedCut, styles, date1904, ref room, ct);
            sheets.Add(data with { Name = (string?)sheet.Attribute("name") ?? "Sheet" });
        }
        return sheets.Count == 0 ? null : sheets;
    });

    private static List<string> SharedStrings(SafeZip z, string part, CancellationToken ct, out bool cut)
    {
        var list = new List<string>(); cut = false;
        using var s = z.Open(part);
        if (s == null) return list;
        using var r = Reader(s, ct);
        long chars = 0;
        while (r.ReadToFollowing("si", S.NamespaceName))
        {
            ct.ThrowIfCancellationRequested();
            if (chars >= 4_000_000) { cut = true; break; }     // cells that point further on are shown empty, and the sheet as cut
            r.AllowNodes(MaxItemNodes);
            XElement si;
            using (var sub = r.ReadSubtree()) si = XElement.Load(sub);
            r.AllowNodes(int.MaxValue);
            var text = RichText(si);
            chars += text.Length;
            list.Add(Shorten(text));          // cut here, once: every cell that uses it then shares one copy
        }
        return list;
    }

    /// <summary>
    /// The text of a shared or inline string: its own &lt;t&gt; and those of its runs. Others are not searched for, because every level of nested
    /// &lt;t&gt; would repeat all the text below it. Phonetic hints are left out.
    /// </summary>
    private static string RichText(XElement item) => string.Concat(item.Elements(S + "t").Concat(item.Elements(S + "r").Elements(S + "t")).Select(t => t.Value));

    private static string Shorten(string text) => text.Length > 501 ? text[..500] + "…" : text;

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

    private static SheetData Sheet(SafeZip z, string part, string name, List<string> shared, bool sharedCut, List<NumberKind> styles, bool date1904, ref long room, CancellationToken ct)
    {
        var rows = new List<string[]>(); int width = 0; bool truncated = false;
        using var s = z.Open(part);
        if (s == null) return new SheetData(name, rows, 0, false);
        using var r = Reader(s, ct);
        while (r.ReadToFollowing("row", S.NamespaceName))
        {
            ct.ThrowIfCancellationRequested();
            // row numbers start at 1; int.MinValue would otherwise wrap in "number - 1" below and pad the list without end
            int number = int.TryParse(r.GetAttribute("r"), out var n) && n > 0 ? n : rows.Count + 1;
            if (number > MaxRows || rows.Count >= MaxRows) { truncated = true; break; }
            r.AllowNodes(MaxItemNodes);
            XElement row;
            using (var sub = r.ReadSubtree()) row = XElement.Load(sub);
            r.AllowNodes(int.MaxValue);
            var cells = new SortedDictionary<int, string>(); int next = 0;
            foreach (var c in row.Elements(S + "c"))
            {
                int column = ColumnOf((string?)c.Attribute("r")) ?? next;
                next = column + 1;
                if (column >= MaxColumns) { truncated = true; continue; }
                var text = CellText(c, shared, styles, date1904);
                if (text.Length == 0 && sharedCut && (string?)c.Attribute("t") == "s") truncated = true;
                if (text.Length == 0) continue;
                text = Shorten(text);
                // numbers are short and shared strings are one copy however often used; only text a cell holds itself counts
                var kind = (string?)c.Attribute("t");
                if (kind != "s" && (kind is "inlineStr" or "str" or "e" or "d" || text.Length > 40) && (room -= text.Length) < 0) { truncated = true; break; }   // shared strings are one copy however often used
                cells[column] = text;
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
        if (type == "inlineStr") return c.Element(S + "is") is { } inline ? RichText(inline) : "";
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

    // What a slide needs from its layout and master. Only this is kept: whole trees for many layouts held gigabytes, and searching them again
    // for every shape took minutes.
    private sealed record Placeholder(string? Index, string Type, XElement? Transform);
    private sealed record Inheritance(string? Background, string? Master, IReadOnlyList<Placeholder> Placeholders);

    private static string? Token(XAttribute? a) => a?.Value is { Length: <= 32 } v ? v : null;

    private static XElement? SmallCopy(XElement? transform)
    {
        if (transform == null) return null;
        XElement Copy(string name, params string[] attributes) => new(A + name,
            attributes.Select(x => Token(transform.Element(A + name)?.Attribute(x)) is { } v ? new XAttribute(x, v) : null));
        return new XElement(A + "xfrm", Copy("off", "x", "y"), Copy("ext", "cx", "cy"));
    }

    private static XElement? PlaceholderOf(XElement shape) => shape.Elements().Elements(P + "nvPr").Elements(P + "ph").FirstOrDefault();

    public static DeckData? Pptx(string path, CancellationToken ct = default) => Read(path, z =>
    {
        var presentation = Part(z, "ppt/presentation.xml", ct);
        if (presentation == null) return null;
        var rels = Relations(z, "ppt/presentation.xml", out _, ct);
        var size = presentation.Element(P + "sldSz");
        double width = Num(size?.Attribute("cx"), 9144000) / EmuPerPoint, height = Num(size?.Attribute("cy"), 6858000) / EmuPerPoint;
        var ids = presentation.Element(P + "sldIdLst")?.Elements(P + "sldId").Select(e => (string?)e.Attribute(R + "id") ?? "").ToList() ?? new();
        var pictures = new Pictures(z);
        var parents = new Dictionary<string, Inheritance>();
        Inheritance Parent(string part)
        {
            if (parents.TryGetValue(part, out var found)) return found;
            Relations(z, part, out var byType, ct);
            var root = Part(z, part, ct);
            var placeholders = (root?.Descendants(P + "sp") ?? Enumerable.Empty<XElement>()).Select(s => (Shape: s, Ph: PlaceholderOf(s))).Where(x => x.Ph != null).Take(100)
                .Select(x => new Placeholder(Token(x.Ph!.Attribute("idx")), Token(x.Ph!.Attribute("type")) ?? "body", SmallCopy(x.Shape.Element(P + "spPr")?.Element(A + "xfrm")))).ToList();
            return parents[part] = new Inheritance(Background(root), byType.GetValueOrDefault("slideMaster"), placeholders);
        }
        static string? Background(XElement? root) => SolidColor(root?.Element(P + "cSld")?.Element(P + "bg")?.Element(P + "bgPr"));
        long chars = 0;
        var slides = new List<SlideData>();
        var done = new Dictionary<string, SlideData>();           // one slide part listed many times is read once
        foreach (var id in ids.Take(MaxSlides))
        {
            ct.ThrowIfCancellationRequested();
            if (rels.GetValueOrDefault(id) is not { } part) continue;
            if (done.TryGetValue(part, out var again)) { slides.Add(again); continue; }
            if (Part(z, part, ct) is not { } slide) continue;
            var slideRels = Relations(z, part, out var byType, ct);
            var layout = byType.TryGetValue("slideLayout", out var l) ? Parent(l) : null;
            var master = layout?.Master is { } m ? Parent(m) : null;
            var background = Background(slide) ?? layout?.Background ?? master?.Background ?? "#FFFFFF";
            var shapes = new List<SlideShape>(); int visited = 0, slideRuns = 0; bool full = false;
            var tree = slide.Element(P + "cSld")?.Element(P + "spTree");
            if (tree != null) Walk(tree, 0, 0, 1, 1, 0);

            void Walk(XElement container, double dx, double dy, double sx, double sy, int depth)
            {
                foreach (var e in container.Elements())
                {
                    ct.ThrowIfCancellationRequested();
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
                    var ph = PlaceholderOf(e);
                    var phType = (string?)ph?.Attribute("type") ?? (ph != null ? "body" : null);
                    var xfrm = e.Element(P + "spPr")?.Element(A + "xfrm") ?? e.Element(P + "xfrm")
                        ?? (ph == null ? null : Inherited(layout, ph) ?? Inherited(master, ph));
                    double X = dx + sx * Num(xfrm?.Element(A + "off")?.Attribute("x")), Y = dy + sy * Num(xfrm?.Element(A + "off")?.Attribute("y"));
                    double Cx = sx * Num(xfrm?.Element(A + "ext")?.Attribute("cx")), Cy = sy * Num(xfrm?.Element(A + "ext")?.Attribute("cy"));
                    bool title = phType is "title" or "ctrTitle";
                    if (Cx <= 0 || Cy <= 0) { X = 0.05 * width * EmuPerPoint; Cx = 0.9 * width * EmuPerPoint; Y = (title ? 0.05 : 0.25) * height * EmuPerPoint; Cy = (title ? 0.15 : 0.65) * height * EmuPerPoint; }
                    byte[]? picture = e.Name == P + "pic" && e.Descendants(A + "blip").FirstOrDefault()?.Attribute(R + "embed") is { } embed ? pictures.Load(slideRels.GetValueOrDefault(embed.Value)) : null;
                    double defaultSize = title ? 36 : phType is "body" or "obj" ? 24 : 18;
                    var text = new List<SlideParagraph>();
                    foreach (var p in e.Descendants(A + "p").Take(full ? 0 : 200))
                    {
                        var runs = new List<DocRun>();
                        foreach (var r in p.Elements())
                        {
                            if (r.Name != A + "r" && r.Name != A + "fld" && r.Name != A + "br") continue;
                            if (runs.Count >= 100 || chars >= MaxChars || slideRuns >= MaxSlideRuns) { runs.Add(new DocRun("…", Points: defaultSize)); full = slideRuns >= MaxSlideRuns || chars >= MaxChars; break; }
                            slideRuns++;                               // breaks and empty runs cost a WPF element too
                            if (r.Name == A + "br") { runs.Add(new DocRun("\n", Points: defaultSize)); continue; }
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
                        if (full) break;         // the slide is full: one mark, not one per remaining paragraph
                    }
                    var fill = e.Name == P + "sp" ? SolidColor(e.Element(P + "spPr")) : null;
                    if (picture != null || text.Count > 0 || fill != null || e.Name == P + "pic")
                        shapes.Add(new SlideShape(X / EmuPerPoint, Y / EmuPerPoint, Cx / EmuPerPoint, Cy / EmuPerPoint, text, picture, fill, title));
                }
            }
            slides.Add(done[part] = new SlideData(shapes, background));
        }
        return slides.Count == 0 && ids.Count > 0 ? null : new DeckData(width, height, slides, ids.Count > MaxSlides);
    });

    private static string? SolidColor(XElement? properties) =>
        (string?)properties?.Element(A + "solidFill")?.Element(A + "srgbClr")?.Attribute("val") is { Length: 6 } v ? "#" + v : null;

    private static XElement? Inherited(Inheritance? from, XElement ph)
    {
        if (from == null) return null;
        var index = (string?)ph.Attribute("idx"); var type = (string?)ph.Attribute("type") ?? "body";
        var match = from.Placeholders.FirstOrDefault(s => index != null && s.Index == index)
            ?? from.Placeholders.FirstOrDefault(s => s.Type == (type == "ctrTitle" ? "title" : type == "subTitle" ? "body" : type));
        return match?.Transform;
    }
}
