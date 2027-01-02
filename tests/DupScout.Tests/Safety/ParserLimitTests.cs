using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using DupScout.App.Results.Logic;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Archives;
using DupScout.Core.Analysis.Documents;
using DupScout.Core.Compare;
using DupScout.Core.Triage.Preview;
using DupScout.Tests.Documents;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Safety;

/// <summary>Small crafted documents, archives and names must not stall the app, exhaust memory or be reported as identical when they are not.</summary>
public sealed class ParserLimitTests : IDisposable
{
    private readonly string _d = Directory.CreateTempSubdirectory("dupscout-limits").FullName;
    public void Dispose() { try { Directory.Delete(_d, true); } catch { } }

    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string S = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
    private const string W = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";
    private const string PA = "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"" + Rel + "\"";

    private static string Rels(params (string Id, string Type, string Target)[] r) =>
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
        string.Concat(r.Select(x => $"<Relationship Id=\"{x.Id}\" Type=\"{Rel}/{x.Type}\" Target=\"{x.Target}\"/>")) + "</Relationships>";

    private string Zip(string name, params (string Part, string Content)[] parts)
    {
        var file = Path.Combine(_d, name);
        using var z = ZipFile.Open(file, ZipArchiveMode.Create);
        foreach (var (part, content) in parts) { using var w = new StreamWriter(z.CreateEntry(part, CompressionLevel.Fastest).Open()); w.Write(content); }
        return file;
    }

    private static string Repeat(string s, int n) { var b = new StringBuilder(s.Length * n); for (int i = 0; i < n; i++) b.Append(s); return b.ToString(); }

    private string Docx(string name, string body) => Zip(name, ("word/document.xml", $"<w:document {W}><w:body>{body}</w:body></w:document>"));

    private string Xlsx(string name, string sheet, string? shared = null) => Zip(name,
        ("xl/workbook.xml", $"<workbook {S} xmlns:r=\"{Rel}\"><sheets><sheet name=\"one\" r:id=\"r1\"/></sheets></workbook>"),
        ("xl/_rels/workbook.xml.rels", Rels(("r1", "worksheet", "worksheets/sheet1.xml"), ("r2", "sharedStrings", "sharedStrings.xml"))),
        ("xl/sharedStrings.xml", $"<sst {S}>{shared}</sst>"),
        ("xl/worksheets/sheet1.xml", $"<worksheet {S}><sheetData>{sheet}</sheetData></worksheet>"));

    // ---------- XML (F65, F76, F78) ----------

    [Fact]
    public void Text_cut_into_very_many_pieces_is_refused_by_the_preview()
    {
        var piece = new string('x', 100) + "<?a?>";
        Assert.NotNull(OfficePreview.Docx(Docx("ok.docx", $"<w:p><w:r><w:t>{Repeat(piece, 200)}</w:t></w:r></w:p>")));
        Assert.Null(OfficePreview.Docx(Docx("a.docx", $"<w:p><w:r><w:t>{Repeat(piece, 20_000)}</w:t></w:r></w:p>")));
        Assert.Null(OfficePreview.Xlsx(Xlsx("a.xlsx", $"<row r=\"1\"><c t=\"inlineStr\"><is><t>{Repeat(piece, 20_000)}</t></is></c></row>")));
        Assert.Null(OfficePreview.Xlsx(Xlsx("b.xlsx", "<row r=\"1\"/>", $"<si><t>{Repeat(piece, 20_000)}</t></si>")));
    }

    [Fact]
    public void A_row_with_millions_of_nodes_is_not_loaded_but_a_full_width_row_is()
    {
        var wide = OfficePreview.Xlsx(Xlsx("wide.xlsx", $"<row r=\"1\">{Repeat("<c><v>1</v></c>", 16_384)}</row>"))!;
        Assert.Equal(100, wide[0].Rows[0].Length);
        Assert.True(wide[0].Truncated);
        Assert.Null(OfficePreview.Xlsx(Xlsx("huge.xlsx", $"<row r=\"1\">{Repeat("<c/>", 600_000)}</row>")));
    }

    [Fact]
    public void Text_extraction_refuses_deeply_nested_xml()
    {
        var words = "<w:p><w:r><w:t>some ordinary words in a paragraph</w:t></w:r></w:p>";
        Assert.NotNull(DocumentText.TryExtract(Docx("ok.docx", Repeat("<w:x>", 100) + words + Repeat("</w:x>", 100))));
        Assert.Null(DocumentText.TryExtract(Docx("deep.docx", words + Repeat("<w:x>", 3000) + Repeat("</w:x>", 3000))));
    }

    // ---------- spreadsheet preview and extraction (F41, F125, F45, F60, F92) ----------

    [Fact]
    public void Nested_text_elements_do_not_repeat_their_text()
    {
        var nested = Repeat("<t>", 50) + "abc" + Repeat("</t>", 50);
        var sheets = OfficePreview.Xlsx(Xlsx("a.xlsx",
            $"<row r=\"1\"><c t=\"s\"><v>0</v></c><c t=\"inlineStr\"><is>{nested}</is></c><c t=\"s\"><v>1</v></c></row>",
            $"<si>{nested}</si><si><r><t>two </t></r><r><t>runs</t></r><rPh><t>phonetic</t></rPh></si>"))!;
        Assert.Equal(new[] { "abc", "abc", "two runs" }, sheets[0].Rows[0]);
    }

    [Fact]
    public void The_most_negative_row_number_does_not_pad_the_sheet_without_end()
    {
        var sheets = OfficePreview.Xlsx(Xlsx("a.xlsx", "<row r=\"-2147483648\"><c><v>7</v></c></row>"))!;
        Assert.Equal("7", Assert.Single(sheets[0].Rows)[0]);
    }

    [Fact]
    public void A_cell_value_is_used_once_however_many_cells_are_nested_around_it()
    {
        var file = Xlsx("a.xlsx", "<row r=\"1\">" + Repeat("<c>", 20) + "<v>123456789</v>" + Repeat("</c>", 20) + "</row>");
        var text = DocumentText.TryExtract(file)!;
        Assert.Equal(1, text.Split("123456789").Length - 1);
    }

    [Fact]
    public void Workbooks_that_differ_after_the_shared_string_limit_are_not_the_same_text()
    {
        string Book(string name, string last) => Xlsx(name, "<row r=\"1\"><c t=\"s\"><v>0</v></c><c t=\"s\"><v>2</v></c></row>",
            $"<si><t>the quarterly figures for the northern office are listed here in full</t></si><si><t>{new string('z', 5_100_000)}</t></si><si><t>{last}</t></si>");
        var a = Book("a.xlsx", "total one thousand"); var b = Book("b.xlsx", "total nine million");
        var analyzer = new DocumentAnalyzer();
        Assert.True(DocumentBlob.TryRead(Harness.Extract(analyzer, a)!.Data)!.Truncated);
        Assert.DoesNotContain(Harness.MatchFiles(analyzer, a, b), p => p.Relation == DocumentAnalyzer.RelSameText);
    }

    // ---------- Word and PowerPoint preview (F100, F48, F66, F85) ----------

    [Fact]
    public void Empty_table_rows_count_towards_the_preview_limits()
    {
        var doc = OfficePreview.Docx(Docx("a.docx", Repeat("<w:tbl>" + Repeat("<w:tr/>", 300) + "</w:tbl>", 100)))!;
        Assert.InRange(doc.Blocks.OfType<DocTable>().Sum(t => t.Rows.Count), 1, 2000);
        Assert.True(doc.Truncated);
    }

    [Fact]
    public void A_very_long_part_folder_is_not_copied_into_every_relationship()
    {
        var folder = "ppt/" + new string('f', 5000);
        var file = Zip("a.pptx",
            ("ppt/presentation.xml", $"<p:presentation {PA}><p:sldIdLst><p:sldId id=\"256\" r:id=\"r1\"/></p:sldIdLst></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", Rels(("r1", "slide", "/" + folder + "/s.xml"))),
            (folder + "/s.xml", $"<p:sld {PA}><p:cSld><p:spTree/></p:cSld></p:sld>"),
            (folder + "/_rels/s.xml.rels", Rels(Enumerable.Range(1, 100).Select(i => ($"x{i}", "image", "p.png")).ToArray())));
        Assert.Null(OfficePreview.Pptx(file));
    }

    [Fact]
    public void Placeholders_take_their_place_from_layout_or_master_and_are_looked_up_once()
    {
        static string Box(int x) => $"<p:spPr><a:xfrm><a:off x=\"{x * 12700}\" y=\"0\"/><a:ext cx=\"127000\" cy=\"127000\"/></a:xfrm></p:spPr>";
        static string Shape(string ph, string inside = "") => $"<p:sp><p:nvSpPr><p:nvPr>{ph}</p:nvPr></p:nvSpPr>{inside}</p:sp>";
        static string Text(string t) => $"<p:txBody><a:p><a:r><a:t>{t}</a:t></a:r></a:p></p:txBody>";
        var junk = Repeat("<a:j/>", 200_000);
        var file = Zip("a.pptx",
            ("ppt/presentation.xml", $"<p:presentation {PA}><p:sldIdLst>{Repeat("<p:sldId id=\"256\" r:id=\"r1\"/>", 100)}</p:sldIdLst></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", Rels(("r1", "slide", "slides/s.xml"))),
            ("ppt/slides/s.xml", $"<p:sld {PA}><p:cSld><p:spTree>{Shape("<p:ph idx=\"1\"/>", Text("body"))}{Shape("<p:ph type=\"ctrTitle\"/>", Text("title"))}{Repeat(Shape("<p:ph idx=\"9\"/>"), 490)}</p:spTree></p:cSld></p:sld>"),
            ("ppt/slides/_rels/s.xml.rels", Rels(("l", "slideLayout", "../slideLayouts/l.xml"))),
            ("ppt/slideLayouts/l.xml", $"<p:sldLayout {PA}><p:cSld><p:spTree><p:sp>{junk}<p:nvSpPr><p:nvPr><p:ph type=\"body\" idx=\"1\"/></p:nvPr></p:nvSpPr>{Box(10)}</p:sp>{Shape("<p:ph type=\"title\"/>")}</p:spTree></p:cSld></p:sldLayout>"),
            ("ppt/slideLayouts/_rels/l.xml.rels", Rels(("m", "slideMaster", "../slideMasters/m.xml"))),
            ("ppt/slideMasters/m.xml", $"<p:sldMaster {PA}><p:cSld><p:bg><p:bgPr><a:solidFill><a:srgbClr val=\"102030\"/></a:solidFill></p:bgPr></p:bg><p:spTree>{Shape("<p:ph type=\"title\"/>", Box(20))}</p:spTree></p:cSld></p:sldMaster>"));
        var clock = Stopwatch.StartNew();
        var deck = OfficePreview.Pptx(file)!;
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
        Assert.Equal(100, deck.Slides.Count);
        var slide = deck.Slides[99];
        Assert.Equal("#102030", slide.Background);
        Assert.Equal(10, slide.Shapes[0].X);          // from the layout
        Assert.Equal(20, slide.Shapes[1].X);          // the layout's title has no position: from the master
    }

    // ---------- other extractors (F43, F67) ----------

    [Fact]
    public void A_book_listing_one_enormous_path_thousands_of_times_is_read_quickly_and_marked_cut()
    {
        var href = Repeat("a/", 200_000) + "c.xhtml";
        var file = Zip("a.epub",
            ("META-INF/container.xml", "<container><rootfiles><rootfile full-path=\"content.opf\"/></rootfiles></container>"),
            ("content.opf", $"<package><manifest><item id=\"i\" href=\"{href}\"/></manifest><spine>{Repeat("<itemref idref=\"i\"/>", 20_000)}</spine></package>"),
            ("ch.xhtml", "<html><body><p>the only real chapter of this little book, with enough words to count</p></body></html>"));
        var clock = Stopwatch.StartNew();
        var data = DocumentBlob.TryRead(Harness.Extract(new DocumentAnalyzer(), file)!.Data)!;
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        Assert.True(data.Truncated);
    }

    [Fact]
    public void A_very_long_run_of_combining_marks_does_not_stall_normalisation()
    {
        var file = Path.Combine(_d, "a.txt");
        File.WriteAllText(file, "some words before the long run of marks a" + new string('\u0301', 150_000) + new string('\u0316', 150_000));
        var clock = Stopwatch.StartNew();
        Assert.NotNull(Harness.Extract(new DocumentAnalyzer(), file));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        // ordinary combining sequences still compare as before, in either order
        var x = Path.Combine(_d, "x.txt"); var y = Path.Combine(_d, "y.txt");
        File.WriteAllText(x, "ordinary accented words a\u0301\u0316 and some more of them here");
        File.WriteAllText(y, "ordinary accented words a\u0316\u0301 and some more of them here");
        Assert.Equal(Hash(x), Hash(y));
        static UInt128 Hash(string f) => DocumentBlob.TryRead(Harness.Extract(new DocumentAnalyzer(), f)!.Data)!.TextHash;
    }

    // ---------- PDF (F79) ----------

    private string Pdf(string name, IReadOnlyList<(string Dictionary, byte[]? Stream)> objects)
    {
        var file = Path.Combine(_d, name);
        using var f = File.Create(file);
        void Write(string s) => f.Write(Encoding.Latin1.GetBytes(s));
        var at = new List<long>();
        Write("%PDF-1.5\n");
        for (int i = 0; i < objects.Count; i++)
        {
            var (dictionary, stream) = objects[i];
            at.Add(f.Position);
            Write($"{i + 1} 0 obj\n<<{dictionary}");
            if (stream == null) Write(">>\nendobj\n");
            else { Write($"/Length {stream.Length}>>\nstream\n"); f.Write(stream); Write("\nendstream\nendobj\n"); }
        }
        long xref = f.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n{string.Concat(at.Select(o => $"{o:0000000000} 00000 n \n"))}trailer\n<</Size {objects.Count + 1}/Root 1 0 R>>\nstartxref\n{xref}\n%%EOF");
        return file;
    }

    private static List<(string, byte[]?)> Page(byte[] content, string contentDictionary) => new()
    {
        ("/Type/Catalog/Pages 2 0 R", null),
        ("/Type/Pages/Kids[3 0 R]/Count 1", null),
        ($"/Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Resources<</Font<</F1 4 0 R>>>>/Contents 5 0 R", null),
        ("/Type/Font/Subtype/Type1/BaseFont/Helvetica", null),
        (contentDictionary, content),
    };

    private static byte[] Latin(string s) => Encoding.Latin1.GetBytes(s);
    private const string Hello = "BT /F1 12 Tf 20 700 Td (hello from a small page of ordinary text) Tj ET ";

    [Fact]
    public void A_page_that_inflates_to_hundreds_of_megabytes_is_not_decoded()
    {
        var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            z.Write(Latin(Hello));
            var spaces = new byte[1 << 20]; Array.Fill(spaces, (byte)' ');
            for (int i = 0; i < 300; i++) z.Write(spaces);
        }
        var result = Harness.Extract(new DocumentAnalyzer(), Pdf("bomb.pdf", Page(packed.ToArray(), "/Filter/FlateDecode")));
        Assert.True(result == null || DocumentBlob.TryRead(result.Data)!.Truncated);
        // an ordinary compressed page is still read, completely
        var small = new MemoryStream();
        using (var z = new ZLibStream(small, CompressionLevel.Fastest, leaveOpen: true)) z.Write(Latin(Hello));
        var ok = Harness.Extract(new DocumentAnalyzer(), Pdf("ok.pdf", Page(small.ToArray(), "/Filter/FlateDecode")));
        Assert.False(DocumentBlob.TryRead(ok!.Data)!.Truncated);
    }

    /// <summary>LZW as PDF writes it (9 to 12 bit codes, early change): the codes are given, only their width is tracked here.</summary>
    private static byte[] Lzw(IEnumerable<int> codes)
    {
        var bytes = new List<byte>(); int buffer = 0, have = 0, size = 9, next = 258; bool first = true;
        foreach (var code in codes)
        {
            buffer = (buffer << size | code) & 0xFFFFFF; have += size;
            while (have >= 8) { bytes.Add((byte)(buffer >> (have - 8))); have -= 8; }
            if (code == 256) { size = 9; next = 258; first = true; continue; }
            if (code == 257) break;
            if (!first) next++;
            first = false;
            if (next + 1 >= 1 << size && size < 12) size++;
        }
        if (have > 0) bytes.Add((byte)(buffer << (8 - have)));
        return bytes.ToArray();
    }

    [Fact]
    public void Lzw_and_run_length_pages_are_bounded_too()
    {
        static bool Refused(FeatureResult? r) => r == null || DocumentBlob.TryRead(r.Data)!.Truncated;
        var analyzer = new DocumentAnalyzer();
        var ordinary = Latin(Repeat(Hello, 100));
        var ok = Harness.Extract(analyzer, Pdf("ok-lzw.pdf", Page(Lzw(new[] { 256 }.Concat(ordinary.Select(x => (int)x)).Append(257)), "/Filter/LZWDecode")));
        Assert.False(DocumentBlob.TryRead(ok!.Data)!.Truncated);

        // each code one longer than the last: a run of spaces that grows with the square of the input
        IEnumerable<int> Bomb()
        {
            foreach (var x in Latin(Hello)) yield return x;
            for (int block = 0; block < 45; block++)
            {
                yield return 256; yield return ' ';
                for (int code = 258; code < 4090; code++) yield return code;
            }
            yield return 257;
        }
        Assert.True(Refused(Harness.Extract(analyzer, Pdf("lzw.pdf", Page(Lzw(new[] { 256 }.Concat(Bomb())), "/Filter/LZWDecode")))));

        var runs = new MemoryStream();
        var text = Latin(Hello);
        runs.WriteByte((byte)(text.Length - 1)); runs.Write(text);
        for (int i = 0; i < 2_400_000; i++) { runs.WriteByte(129); runs.WriteByte((byte)' '); }     // 128 spaces from two bytes
        runs.WriteByte(128);
        Assert.True(Refused(Harness.Extract(analyzer, Pdf("rle.pdf", Page(runs.ToArray(), "/Filter/RunLengthDecode")))));
    }

    [Fact]
    public void A_large_paragraph_full_of_entities_and_line_breaks_is_still_read()
    {
        var text = Repeat("fish &amp; chips &lt;3\r\n", 60_000);
        var file = Docx("a.docx", $"<w:p><w:r><w:t>{text}</w:t></w:r></w:p>");
        Assert.True(DocumentText.TryExtract(file, 5_000_000)!.Length > 900_000);
        Assert.NotNull(OfficePreview.Docx(file));
    }

    // ---------- compare and export (F99, F97) ----------

    [Fact]
    public void Texts_that_differ_after_the_compared_part_are_not_identical()
    {
        var a = Path.Combine(_d, "a.txt"); var b = Path.Combine(_d, "b.txt");
        var start = new string('q', 4_000_000);
        File.WriteAllText(a, start + "first ending"); File.WriteAllText(b, start + "other ending");
        Assert.False(TextCompare.Compare(a, b).Identical);
        File.WriteAllText(a, "short"); File.WriteAllText(b, "short");
        Assert.True(TextCompare.Compare(a, b).Identical);
    }

    [Theory]
    [InlineData("a;=1+1;.jpg", "a;'=1+1;.jpg")]
    [InlineData("a; @SUM(1).jpg", "a; '@SUM(1).jpg")]
    [InlineData("a\t-2.jpg", "a\t'-2.jpg")]
    [InlineData("a;\uFF1D1.jpg", "a;'\uFF1D1.jpg")]
    [InlineData("\uFF1D1.jpg", "'\uFF1D1.jpg")]
    [InlineData("=1", "'=1")]
    [InlineData("a=b; c-d.jpg", "a=b; c-d.jpg")]
    public void A_formula_after_a_separator_inside_a_value_is_defused(string name, string cell) => Assert.Equal(cell, CsvWriter.Cell(name));

    // ---------- archives (F42, F94, F44, F93) ----------

    [Fact]
    public void Very_long_dot_slash_prefixes_are_stripped_in_one_pass()
    {
        var file = Path.Combine(_d, "a.zip");
        using (var z = ZipFile.Open(file, ZipArchiveMode.Create))
            for (int i = 0; i < 150; i++) { using var s = z.CreateEntry(Repeat("./", 32_000) + i).Open(); s.WriteByte(1); }
        var clock = Stopwatch.StartNew();
        Assert.NotNull(Harness.Extract(new ArchiveAnalyzer(), file));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
    }

    private string Tar(string name, params (char Type, string Name, string Data)[] members)
    {
        var file = Path.Combine(_d, name);
        using var f = File.Create(file);
        foreach (var (type, member, data) in members)
        {
            var h = new byte[512];
            void Put(int at, string s) => Encoding.ASCII.GetBytes(s).CopyTo(h, at);
            Put(0, member); Put(100, "0000644\0"); Put(124, Convert.ToString(data.Length, 8).PadLeft(11, '0') + "\0");
            h[156] = (byte)type; Put(257, "ustar\000"); Put(148, "        ");
            Put(148, Convert.ToString(h.Sum(x => x), 8).PadLeft(6, '0') + "\0 ");
            f.Write(h); f.Write(Encoding.ASCII.GetBytes(data)); f.Write(new byte[(512 - data.Length % 512) % 512]);
        }
        f.Write(new byte[1024]);
        return file;
    }

    [Fact]
    public void Tar_members_of_an_unknown_type_are_listed_and_sparse_ones_make_the_archive_uncomparable()
    {
        var odd = TextPreview.ReadArchive(Tar("a.tar", ('0', "doc.txt", "hello"), ('Q', "hidden.exe", "payload"), ('2', "link", ""), ('0', "trick/", "data")), default)!;
        Assert.Equal(new[] { "doc.txt", "hidden.exe", "link", "trick/" }, odd.Entries.Select(e => e.Name));
        Assert.Equal(7, odd.Entries[1].Size);
        Assert.False(odd.Entries[3].IsFolder);        // a member with data is not a folder, whatever its name
        Assert.Null(TextPreview.ReadArchive(Tar("b.tar", ('0', "doc.txt", "hello"), ('S', "sparse.bin", "x")), default));
    }

    private string ZipOf(string name, byte[] data, CompressionLevel level)
    {
        var file = Path.Combine(_d, name);
        using var z = ZipFile.Open(file, ZipArchiveMode.Create);
        using var s = z.CreateEntry("a.bin", level).Open(); s.Write(data);
        return file;
    }

    /// <summary>Alters the stored data of a member. With <paramref name="keepCrc"/> the five bytes are the CRC-32 polynomial, so size and CRC stay.</summary>
    private static void Forge(string zip, byte[] data, bool keepCrc)
    {
        var bytes = File.ReadAllBytes(zip);
        int at = bytes.AsSpan().IndexOf(data.AsSpan(100, 32)) + 3;
        var change = keepCrc ? new byte[] { 0x41, 0x06, 0x71, 0xDB, 0x01 } : new byte[] { 0xFF };
        for (int i = 0; i < change.Length; i++) bytes[at + i] ^= change[i];
        File.WriteAllBytes(zip, bytes);
    }

    [Theory]
    [InlineData(true)]      // same size and CRC-32, different data
    [InlineData(false)]     // the listing says something the data does not
    public async Task A_library_scan_calls_archives_the_same_only_when_their_data_is(bool keepCrc)
    {
        var data = TestEnv.Bytes(11, 20_000);
        using var e = new TestEnv(new IContentAnalyzer[] { new ArchiveAnalyzer() });
        var forged = ZipOf("forged.zip", data, CompressionLevel.NoCompression); Forge(forged, data, keepCrc);
        File.Move(forged, Path.Combine(e.Files, "a.zip"));
        File.Move(ZipOf("one.zip", data, CompressionLevel.NoCompression), Path.Combine(e.Files, "b.zip"));
        File.Move(ZipOf("two.zip", data, CompressionLevel.Optimal), Path.Combine(e.Files, "c.zip"));
        var (_, groups) = await e.Scan();
        var confirmed = Assert.Single(groups, g => !g.NeedsReview);
        Assert.Equal(new[] { "b.zip", "c.zip" }, confirmed.Members.Select(m => m.File.Name).OrderBy(n => n));
        Assert.Contains(groups, g => g.NeedsReview && g.Members.Any(m => m.File.Name == "a.zip"));
    }
}
