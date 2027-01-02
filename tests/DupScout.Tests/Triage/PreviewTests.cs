using System.IO.Compression;
using System.Text;
using DupScout.Core.Triage.Preview;
using DupScout.Tests.Documents;

namespace DupScout.Tests.Triage;

public class PreviewTests : IDisposable
{
    private readonly TempDir _d = new();
    public void Dispose() { _d.Dispose(); Directory.Delete(_hostile, true); }   // its own temp folder, made by this test

    // ---------- text ----------
    [Theory]
    [InlineData("utf-8", false, "UTF-8")]
    [InlineData("utf-8", true, "UTF-8 (BOM)")]
    [InlineData("utf-16", true, "UTF-16 LE")]
    [InlineData("utf-16BE", true, "UTF-16 BE")]
    [InlineData("utf-16", false, "UTF-16 LE")]
    public void Text_encodings_are_detected(string encoding, bool bom, string expected)
    {
        const string text = "Héllo wörld, line one\r\nline two with plain words";
        var e = Encoding.GetEncoding(encoding);
        var bytes = (bom ? e.GetPreamble().Length > 0 ? e.GetPreamble() : new byte[] { 0xEF, 0xBB, 0xBF } : Array.Empty<byte>()).Concat(e.GetBytes(text)).ToArray();
        File.WriteAllBytes(_d.File("a.txt"), bytes);
        var data = TextPreview.Read(_d.File("a.txt"))!;
        Assert.Equal((text, expected, false), (data.Text, data.Encoding, data.Truncated));
    }

    [Fact]
    public void Ansi_falls_back_to_windows_1252_binary_is_refused_and_long_files_are_cut()
    {
        File.WriteAllBytes(_d.File("a.txt"), new byte[] { (byte)'c', (byte)'a', (byte)'f', 0xE9 });
        Assert.Equal(("café", "Windows-1252"), (TextPreview.Read(_d.File("a.txt"))!.Text, TextPreview.Read(_d.File("a.txt"))!.Encoding));
        File.WriteAllBytes(_d.File("b.txt"), Enumerable.Range(0, 5000).Select(i => (byte)(i * 7 % 256)).ToArray());
        Assert.Null(TextPreview.Read(_d.File("b.txt")));
        File.WriteAllText(_d.File("c.txt"), new string('é', 2_000_000));
        var c = TextPreview.Read(_d.File("c.txt"))!;
        Assert.True(c.Truncated);
        Assert.Equal("UTF-8", c.Encoding);
        Assert.All(c.Text.Split('\n'), line => Assert.True(line.Length <= 4000));
        File.WriteAllText(_d.File("empty.txt"), "");
        Assert.Equal("", TextPreview.Read(_d.File("empty.txt"))!.Text);
    }

    [Fact]
    public void Archive_contents_are_listed_without_extracting()
    {
        using (var z = ZipFile.Open(_d.File("a.zip"), ZipArchiveMode.Create)) { z.CreateEntry("folder/"); var e = z.CreateEntry("folder/x.txt"); using var w = new StreamWriter(e.Open()); w.Write("hello"); }
        var data = TextPreview.ReadArchive(_d.File("a.zip"), default)!;
        Assert.Contains(data.Entries, x => x.Name.EndsWith("x.txt") && x.Size == 5);
        File.WriteAllText(_d.File("bad.zip"), "not a zip");
        Assert.Null(TextPreview.ReadArchive(_d.File("bad.zip"), default));
        Assert.Single(Directory.GetFiles(_d.Path, "*.zip", SearchOption.AllDirectories), f => f.EndsWith("a.zip"));
    }

    // ---------- Word ----------
    [Fact]
    public void A_document_keeps_headings_lists_formatting_tables_and_pictures()
    {
        OfficeFixtures.Docx(_d.File("a.docx"));
        var d = OfficePreview.Docx(_d.File("a.docx"))!;
        var p = d.Blocks.OfType<DocParagraph>().ToList();
        Assert.Equal(1, p[0].Heading);
        Assert.Equal("Quarterly report", p[0].Runs[0].Text);
        Assert.Contains(p, x => x.Runs.Any(r => r.Bold && r.Text == "bold words") && x.Runs.Any(r => r.Color == "#C00000"));
        Assert.Contains(p, x => x.Bullet == "1.");
        Assert.Contains(p, x => x.Bullet == "2.");
        var table = Assert.Single(d.Blocks.OfType<DocTable>());
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal("North", ((DocParagraph)table.Rows[1][0][0]).Runs[0].Text);
        var image = Assert.Single(d.Blocks.OfType<DocImage>());
        Assert.Equal((96.0, 48.0), (image.Width, image.Height));
        Assert.Equal(OfficeFixtures.Png.Length, image.Data.Length);
    }

    // ---------- Excel ----------
    [Fact]
    public void A_workbook_keeps_sheet_order_cell_positions_and_number_formats()
    {
        OfficeFixtures.Xlsx(_d.File("a.xlsx"));
        var sheets = OfficePreview.Xlsx(_d.File("a.xlsx"))!;
        Assert.Equal(new[] { "Sales", "Notes" }, sheets.Select(s => s.Name));
        var s = sheets[0];
        Assert.Equal(new[] { "Region", "Total", "Share", "Date" }, s.Rows[0]);
        Assert.Equal("North", s.Rows[1][0]);
        Assert.Equal("", s.Rows[1][1]);                                    // B2 is empty, C2 stays in column C
        Assert.Equal(0.25.ToString("0.##%"), s.Rows[1][2]);
        Assert.Equal(new DateTime(2024, 3, 1).ToString("d"), s.Rows[1][3]);
        Assert.Empty(s.Rows[2]);                                           // row 3 is missing in the file
        Assert.Equal(1234.5.ToString("#,##0.00"), s.Rows[3][1]);
        Assert.Equal("TRUE", s.Rows[3][2]);
        Assert.Equal("second sheet", sheets[1].Rows[0][0]);
    }

    // ---------- PowerPoint ----------
    [Fact]
    public void A_presentation_keeps_slide_order_positions_and_placeholder_places()
    {
        OfficeFixtures.Pptx(_d.File("a.pptx"));
        var d = OfficePreview.Pptx(_d.File("a.pptx"))!;
        Assert.Equal((720.0, 540.0), (d.Width, d.Height));
        Assert.Equal(2, d.Slides.Count);
        var title = d.Slides[0].Shapes[0];
        Assert.True(title.Title);
        Assert.Equal("First slide", title.Text[0].Runs[0].Text);                    // order comes from presentation.xml, not the file name
        Assert.Equal((36.0, 18.0), (title.X, title.Y));                             // inherited from the layout
        Assert.Contains(d.Slides[0].Shapes, x => x.Picture != null && x.X == 72);
        Assert.Equal("Second slide", d.Slides[1].Shapes[0].Text[0].Runs[0].Text);
    }

    [Fact]
    public void Damaged_or_hostile_files_give_no_preview_instead_of_a_crash()
    {
        foreach (var name in new[] { "a.docx", "a.xlsx", "a.pptx" })
        {
            File.WriteAllText(_d.File(name), "this is not a zip file");
            Assert.Null(OfficePreview.Docx(_d.File(name)));
            Assert.Null(OfficePreview.Xlsx(_d.File(name)));
            Assert.Null(OfficePreview.Pptx(_d.File(name)));
        }
        DocGen.Docx(_d.File("xxe.docx"), new[] { "&e;" }, "<!DOCTYPE w [<!ENTITY e SYSTEM 'file:///c:/windows/win.ini'>]>");
        Assert.Null(OfficePreview.Docx(_d.File("xxe.docx")));
        using (var z = ZipFile.Open(_d.File("broken.xlsx"), ZipArchiveMode.Create)) { using var w = new StreamWriter(z.CreateEntry("xl/workbook.xml").Open()); w.Write("<workbook><unclosed>"); }
        Assert.Null(OfficePreview.Xlsx(_d.File("broken.xlsx")));
        OfficeFixtures.Docx(_d.File("t.docx"));
        var bytes = File.ReadAllBytes(_d.File("t.docx"));
        File.WriteAllBytes(_d.File("t.docx"), bytes[..(bytes.Length / 2)]);
        Assert.Null(OfficePreview.Docx(_d.File("t.docx")));
    }

    /// <summary>Office's own templates, when Office is installed: files made by the real applications, not by our fixtures. Read only.</summary>
    [SkippableFact]
    public void Templates_made_by_Microsoft_Office_render()
    {
        var root = @"C:\Program Files\Microsoft Office\root";
        Skip.IfNot(Directory.Exists(root), "Office is not installed");
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var seen = new Dictionary<string, (int Ok, int Total)>();
        var failed = new List<string>();
        foreach (var (pattern, render) in new (string, Func<string, bool>)[]
        {
            ("*.dotx", f => OfficePreview.Docx(f) is { Blocks.Count: > 0 }),
            ("*.xltx", f => OfficePreview.Xlsx(f) is { Count: > 0 }),
            ("*.potx", f => OfficePreview.Pptx(f) is { Slides.Count: > 0 }),
            ("*.pptx", f => OfficePreview.Pptx(f) is { Slides.Count: > 0 }),
        })
        {
            foreach (var file in Directory.EnumerateFiles(root, pattern, options).Take(25))
            {
                var ok = render(file);
                var t = seen.GetValueOrDefault(pattern);
                seen[pattern] = (t.Ok + (ok ? 1 : 0), t.Total + 1);
                if (!ok) failed.Add(file);
            }
        }
        Skip.If(seen.Count == 0, "no templates found");
        Console.WriteLine("Office templates rendered: " + string.Join(", ", seen.Select(x => $"{x.Key} {x.Value.Ok}/{x.Value.Total}")));
        var word = seen.GetValueOrDefault("*.dotx"); var excel = seen.GetValueOrDefault("*.xltx");
        Assert.True(word.Ok >= word.Total * 0.9 && excel.Ok >= excel.Total * 0.9, "failed: " + string.Join(" | ", failed));
    }

    // ---------- hostile documents ----------
    private string Package(string name, params (string Part, string Xml)[] parts)
    {
        var path = Path.Combine(_hostile, name);
        using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (part, xml) in parts) { using var w = new StreamWriter(zip.CreateEntry(part).Open()); w.Write(xml); }
        return path;
    }
    private readonly string _hostile = Directory.CreateTempSubdirectory("dupscout-hostile-").FullName;

    private static (string, string) Body(string inner) => ("word/document.xml", "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" + inner + "</w:body></w:document>");
    private static string Times(string s, int n) => string.Concat(Enumerable.Repeat(s, n));

    [Fact]
    public void Endlessly_nested_content_controls_do_not_overflow_the_stack()
    {
        const int depth = 100_000;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(OfficePreview.Docx(Package("deep.docx", Body(Times("<w:sdt><w:sdtContent>", depth) + Times("</w:sdtContent></w:sdt>", depth)))));
        const string s = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
        Assert.Null(OfficePreview.Xlsx(Package("deep.xlsx",
            ("xl/workbook.xml", $"<workbook {s} xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"a\" r:id=\"r1\"/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"r1\" Type=\"x/worksheet\" Target=\"sheet1.xml\"/></Relationships>"),
            ("xl/sheet1.xml", $"<worksheet {s}><sheetData><row r=\"1\">" + Times("<c>", depth) + Times("</c>", depth) + "</row></sheetData></worksheet>"))));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
    }

    [Fact]
    public void A_huge_paragraph_and_a_huge_table_are_cut_short()
    {
        var runs = Times("<w:r><w:t>" + new string('x', 200) + "</w:t></w:r>", 20_000);
        var cells = "<w:tbl>" + Times("<w:tr>" + Times("<w:tc/>", 30) + "</w:tr>", 300) + "</w:tbl>";
        var doc = OfficePreview.Docx(Package("big.docx", Body("<w:p>" + runs + "</w:p>" + cells)));
        Assert.NotNull(doc);
        Assert.True(doc.Truncated);
        Assert.True(((DocParagraph)doc.Blocks[0]).Runs.Sum(r => r.Text.Length) <= 300_000);
        Assert.True(doc.Blocks.OfType<DocTable>().Single().Rows.Sum(r => r.Count) <= 2100);
    }

    [Fact]
    public void Absurd_slide_sizes_and_number_formats_stay_bounded()
    {
        const string ns = "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"";
        var deck = OfficePreview.Pptx(Package("inf.pptx",
            ("ppt/presentation.xml", $"<p:presentation {ns}><p:sldSz cx=\"1e400\" cy=\"1e300\"/></p:presentation>")));
        Assert.NotNull(deck);
        Assert.True(double.IsFinite(deck.Width) && double.IsFinite(deck.Height) && deck.Width < 10_000);

        const string s = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        OfficePreview.Xlsx(Package("fmt.xlsx",
            ("xl/workbook.xml", $"<workbook {s}><sheets/></workbook>"),
            ("xl/styles.xml", $"<styleSheet {s}><numFmts><numFmt numFmtId=\"200\" formatCode=\"{new string('[', 2_000_000)}\"/></numFmts></styleSheet>")));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
    }

    [Fact]
    public void No_dotnet_stream_is_ever_handed_to_a_Windows_component()
    {
        // Windows keeps what it is given until the process ends; releasing a .NET object then hung or crashed DupScout on every exit after a PDF preview
        var root = AppContext.BaseDirectory;
        while (root != null && !Directory.Exists(Path.Combine(root, "src", "DupScout.App"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(@"\obj\") && File.ReadAllText(f).Contains("AsRandomAccessStream(")).Select(Path.GetFileName);
        Assert.Empty(offenders);
    }

    [Fact]
    public void Audio_is_opened_by_starting_it_not_by_pausing_it()
    {
        // a paused audio-only MediaElement reports "opened" only after as long as the recording lasts, so long files never became playable
        var root = AppContext.BaseDirectory;
        while (root != null && !Directory.Exists(Path.Combine(root, "src", "DupScout.App"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        Assert.Contains("if (isVideo) Player.Pause(); else Player.Play();", File.ReadAllText(Path.Combine(root, "src", "DupScout.App", "Compare", "MediaPane.xaml.cs")));
    }

    [Fact]
    public void The_app_ends_without_unloading_native_libraries()
    {
        // letting Windows unload them hung DupScout inside the graphics driver after a PDF preview; removing this line brings the hang back
        var root = AppContext.BaseDirectory;
        while (root != null && !Directory.Exists(Path.Combine(root, "src", "DupScout.App"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        Assert.Contains("TerminateProcess(GetCurrentProcess()", File.ReadAllText(Path.Combine(root, "src", "DupScout.App", "App.xaml.cs")));
    }
}
