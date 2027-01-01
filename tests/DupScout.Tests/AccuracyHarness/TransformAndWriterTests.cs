using System.Text.RegularExpressions;
using DupScout.Accuracy;
using DupScout.Core.Analysis.Documents;

namespace DupScout.Tests.AccuracyHarness;

public class RasterTests
{
    static Raster Sample(int w = 7, int h = 5)
    {
        var r = new Raster(w, h);
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { int o = (y * w + x) * 4; r.Px[o] = (byte)(x * 30); r.Px[o + 1] = (byte)(y * 40); r.Px[o + 2] = (byte)(x * y); }
        return r;
    }
    static bool Same(Raster a, Raster b) => a.W == b.W && a.H == b.H && a.Px.AsSpan().SequenceEqual(b.Px);
    static (byte b, byte g, byte r) At(Raster r, int x, int y) { int o = (y * r.W + x) * 4; return (r.Px[o], r.Px[o + 1], r.Px[o + 2]); }

    [Fact]
    public void Rotation_IsClockwise_AndFourTurnsAreIdentity()
    {
        var s = Sample();
        var r1 = s.Rotate(1);
        Assert.Equal((s.H, s.W), (r1.W, r1.H));
        Assert.Equal(At(s, 0, 0), At(r1, s.H - 1, 0));            // top-left goes to top-right
        Assert.Equal(At(s, s.W - 1, 0), At(r1, s.H - 1, s.W - 1)); // top-right goes to bottom-right
        Assert.True(Same(s, s.Rotate(1).Rotate(1).Rotate(1).Rotate(1)));
        Assert.True(Same(s.Rotate(2), s.Rotate(1).Rotate(1)));
        Assert.True(Same(s.Rotate(3), s.Rotate(1).Rotate(2)));
        Assert.True(Same(s, s.Rotate(0)));
    }

    [Fact]
    public void Mirrors_AreInvolutions_AndDiffer()
    {
        var s = Sample();
        Assert.True(Same(s, s.MirrorH().MirrorH()));
        Assert.True(Same(s, s.MirrorV().MirrorV()));
        Assert.False(Same(s.MirrorH(), s.MirrorV()));
        Assert.True(Same(s.MirrorH().MirrorV(), s.Rotate(2)));
        Assert.Equal(At(s, 0, 2), At(s.MirrorH(), s.W - 1, 2));
    }

    [Fact]
    public void Crops_HaveExpectedGeometry()
    {
        var s = new Raster(100, 50);
        var c = s.CropFraction(0.8, 0.8, 0.5, 0.5);
        Assert.Equal((80, 40), (c.W, c.H));
        Assert.Equal((50, 30), (s.CropFraction(0.5, 0.6, 1, 1).W, s.CropFraction(0.5, 0.6, 1, 1).H));
        var t = Sample(); var tl = t.Crop(2, 1, 3, 2);
        Assert.Equal(At(t, 2, 1), At(tl, 0, 0)); Assert.Equal(At(t, 4, 2), At(tl, 2, 1));
        Assert.Equal((1, 1), (t.Crop(100, 100, 5, 5).W, t.Crop(100, 100, 5, 5).H));   // clamped, never throws
    }

    [Fact]
    public void Resize_KeepsSolidColours_AndHasRequestedSize()
    {
        var s = new Raster(40, 30); for (int i = 0; i < s.Px.Length; i += 4) { s.Px[i] = 10; s.Px[i + 1] = 200; s.Px[i + 2] = 90; }
        foreach (var f in new[] { 0.25, 0.5, 0.75, 1.5, 2.0 })
        {
            var r = s.Scale(f);
            Assert.Equal((int)Math.Round(40 * f), r.W); Assert.Equal((int)Math.Round(30 * f), r.H);
            Assert.Equal((10, 200, 90), At(r, r.W / 2, r.H / 2));
            Assert.Equal((10, 200, 90), At(r, 0, 0));
        }
        var half = Sample(8, 8).Scale(0.5);                                            // 2x2 averaging of a gradient stays close
        Assert.InRange(At(half, 1, 1).b, 40, 120);
    }

    [Fact]
    public void Photometric_Transforms()
    {
        var s = Sample();
        Assert.True(Same(s, s.Brightness(0)));
        Assert.True(Same(s, s.Contrast(0)));
        Assert.True(At(s.Brightness(0.2), 5, 3).b > At(s, 5, 3).b);
        var white = new Raster(2, 2); Array.Fill(white.Px, (byte)250);
        Assert.Equal(255, white.Brightness(0.2).Px[0]);                                // clamped
        var dark = new Raster(2, 2); Array.Fill(dark.Px, (byte)5);
        Assert.Equal(0, dark.Contrast(5).Px[0]);
        var shifted = s.HueShift(0);
        for (int i = 0; i < s.Px.Length; i++) Assert.InRange(Math.Abs(shifted.Px[i] - s.Px[i]), 0, 2);
        var red = new Raster(1, 1); red.Px[2] = 255;
        Assert.True(red.HueShift(120).Px[1] > 250);                                    // red -> green
    }

    [Fact]
    public void MinorEdit_TouchesAboutThreePercent_AndIsDeterministic()
    {
        var s = Sample(200, 150);
        for (int i = 0; i < s.Px.Length; i += 4) s.Px[i] = s.Px[i + 1] = s.Px[i + 2] = 128;      // flat grey: blur leaves it unchanged
        var e = s.MinorEdit(3);
        Assert.True(Same(e, s.MinorEdit(3)));
        int changed = 0; for (int i = 0; i < s.Px.Length; i += 4) if (e.Px[i] != 128) changed++;
        double frac = changed / (200.0 * 150);
        Assert.InRange(frac, 0.02, 0.04);
    }

    [Fact]
    public void SmallAngleRotation_KeepsCanvas_AndBlacksTheCorners()
    {
        var s = Sample(60, 40); for (int i = 0; i < s.Px.Length; i += 4) s.Px[i] = s.Px[i + 1] = s.Px[i + 2] = 200;
        var r = s.RotateAngle(5);
        Assert.Equal((60, 40), (r.W, r.H));
        Assert.Equal((0, 0, 0), At(r, 0, 0));
        Assert.Equal((200, 200, 200), At(r, 30, 20));
        Assert.True(Same(s, s.RotateAngle(0)) || Math.Abs(s.RotateAngle(0).Px[40] - s.Px[40]) <= 1);
    }

    [Theory]
    [InlineData(Raster.Format.Png)]
    [InlineData(Raster.Format.Bmp)]
    [InlineData(Raster.Format.Tiff)]
    [InlineData(Raster.Format.Jpeg)]
    [InlineData(Raster.Format.Gif)]
    public void SaveAndLoad_RoundTripsThroughWic(Raster.Format fmt)
    {
        using var t = new HarnessTemp();
        var s = Sample(32, 24); var p = t.Combine("x." + fmt.ToString().ToLowerInvariant());
        s.Save(p, fmt, 95);
        var back = Raster.Load(p);
        Assert.Equal((32, 24), (back.W, back.H));
        if (fmt is Raster.Format.Png or Raster.Format.Bmp or Raster.Format.Tiff) Assert.True(Same(s, back));
    }
}

public class DocWriterTests
{
    static readonly List<string> Paras = new()
    {
        "The quick brown fox jumps over the lazy dog while seven wizards quietly box.",
        "Pack my box with five dozen liquor jugs, said the bright red parrot loudly.",
        "How vexingly quick daft zebras jump! Sphinx of black quartz, judge my vow.",
        "A third paragraph keeps the page break logic honest for the longer formats today.",
    };
    static List<string> Words(string s) => Regex.Matches(s, @"[A-Za-z]+").Select(m => m.Value).ToList();
    static List<string> Expect => Paras.SelectMany(Words).ToList();

    static void AssertEndsWith(List<string> got, List<string> exp)
    {
        Assert.True(got.Count >= exp.Count, $"got {got.Count} words, expected at least {exp.Count}");
        Assert.Equal(exp, got.Skip(got.Count - exp.Count).ToList());
    }

    [Theory]
    [InlineData("txt")] [InlineData("docx")] [InlineData("pdf")] [InlineData("odt")] [InlineData("rtf")] [InlineData("epub")]
    [InlineData("pptx")] [InlineData("xlsx")] [InlineData("ods")] [InlineData("odp")] [InlineData("csv")]
    public void Prose_RoundTripsThroughDocumentText(string fmt)
    {
        using var t = new HarnessTemp();
        var path = t.Combine("doc." + fmt);
        File.WriteAllBytes(path, DocumentGen.Write(fmt, new DocContent { Title = "Fox Tales", Paras = Paras }));
        var text = DocumentText.TryExtract(path);
        Assert.NotNull(text);
        AssertEndsWith(Words(text!), Expect);
    }

    [Theory]
    [InlineData("txt")] [InlineData("docx")] [InlineData("pdf")] [InlineData("odt")] [InlineData("rtf")] [InlineData("epub")]
    public void StyleChanges_KeepTheWords_ButChangeTheBytes(string fmt)
    {
        using var t = new HarnessTemp();
        var c = new DocContent { Title = "Fox Tales", Paras = Paras };
        var a = DocumentGen.Write(fmt, c);
        var style = new DocStyle(Font: "Courier New", FontPt: 14, LineSpacing: 1.0, PageWidthPt: 420, PageHeightPt: 595, MarginPt: 40, Crlf: true, WrapColumns: 40);
        var b = DocumentGen.Write(fmt, c, style);
        if (fmt != "epub") Assert.False(a.AsSpan().SequenceEqual(b));          // epub has no layout knobs
        var pa = t.Combine("a." + fmt); var pb = t.Combine("b." + fmt);
        File.WriteAllBytes(pa, a); File.WriteAllBytes(pb, b);
        AssertEndsWith(Words(DocumentText.TryExtract(pb)!), Expect);
        AssertEndsWith(Words(DocumentText.TryExtract(pa)!), Expect);
    }

    [Fact]
    public void EveryFormat_HasAFormattingOnlyVariant_ThatDiffersFromTheDefault_ButKeepsTheWords()
    {
        // regression: csv / xlsx / ods / epub used to ignore the style and the "reformatted" file was byte-identical to the reference
        using var t = new HarnessTemp();
        var s1 = new DocStyle(Font: "Arial", FontPt: 10, LineSpacing: 1.5, Crlf: true, WrapColumns: 60);
        var s2 = new DocStyle(Font: "Courier New", FontPt: 14, LineSpacing: 1.0, Crlf: false, WrapColumns: 90);
        foreach (var table in new[] { false, true })
            foreach (var fmt in new[] { "txt", "csv", "docx", "xlsx", "odt", "ods", "rtf", "epub", "pdf" })
            {
                if (table && fmt is not ("csv" or "xlsx" or "ods")) continue;   // table references are csv/xlsx/ods only (only those get reformat variants)
                var c = new DocContent { Title = "T", Paras = table ? new List<string> { "alpha beta gamma delta", "epsilon zeta eta theta" } : Paras.Select(p => p + " " + p + " " + p).ToList(), IsTable = table };   // long paragraphs so line wrapping matters
                var d = DocumentGen.Write(fmt, c);
                Assert.False(d.AsSpan().SequenceEqual(DocumentGen.Write(fmt, c, s1)), $"{fmt} reformat-1 identical (table={table})");
                Assert.False(d.AsSpan().SequenceEqual(DocumentGen.Write(fmt, c, s2)), $"{fmt} reformat-2 identical (table={table})");
                var p = t.Combine($"x{(table ? "t" : "p")}." + fmt); File.WriteAllBytes(p, DocumentGen.Write(fmt, c, s2));
                AssertEndsWith(Words(DocumentText.TryExtract(p)!), c.Paras.SelectMany(Words).ToList());
            }
    }

    [Fact]
    public void ReorderedTables_ShuffleRows()
    {
        var rows = Enumerable.Range(0, 40).Select(i => $"w{i}a w{i}b w{i}c").ToList();
        var sh = TextEdits.Shuffle(rows, 3);
        Assert.NotEqual(rows, sh); Assert.Equal(rows.OrderBy(x => x), sh.OrderBy(x => x));
    }

    [Fact]
    public void Tables_RoundTrip_AsRowsOfWords()
    {
        using var t = new HarnessTemp();
        var rows = new List<string> { "alpha beta gamma delta", "epsilon zeta eta theta", "iota kappa lambda mu" };
        var c = new DocContent { Title = "Greek", Paras = rows, IsTable = true };
        foreach (var fmt in new[] { "csv", "xlsx", "ods", "docx" })
        {
            var p = t.Combine("t." + fmt); File.WriteAllBytes(p, DocumentGen.Write(fmt, c));
            AssertEndsWith(Words(DocumentText.TryExtract(p)!), rows.SelectMany(Words).ToList());
        }
    }

    [Fact]
    public void Html_IsWritten_ButNotExtractable()
    {
        using var t = new HarnessTemp(); var p = t.Combine("d.html");
        File.WriteAllBytes(p, DocumentGen.Write("html", new DocContent { Title = "T", Paras = Paras }));
        Assert.Contains("<p>The quick brown fox", File.ReadAllText(p));
        Assert.Null(DocumentText.TryExtract(p));                                 // the product has no HTML extractor: labelled expected-miss
    }

    [Fact]
    public void Pdf_IsStructurallyValid_AndPaginates()
    {
        var long_ = Enumerable.Range(0, 400).Select(i => $"Paragraph number {i} has quite a few ordinary words to fill whole lines of the page nicely.").ToList();
        var bytes = DocWriters.Pdf("Long", long_);
        var s = System.Text.Encoding.Latin1.GetString(bytes);
        Assert.StartsWith("%PDF-1.4", s); Assert.EndsWith("%%EOF\n", s);
        int pages = Regex.Matches(s, "/Type /Page /").Count;
        Assert.True(pages > 5);
        // xref offsets point at "N 0 obj"
        var xref = s.LastIndexOf("startxref", StringComparison.Ordinal);
        long xo = long.Parse(s[(xref + 10)..].Split('\n')[0]);
        Assert.StartsWith("xref", s[(int)xo..]);
        using var t = new HarnessTemp(); var p = t.Combine("l.pdf"); File.WriteAllBytes(p, bytes);
        var text = DocumentText.TryExtract(p, 2_000_000)!;
        Assert.Contains("Paragraph number 399", text);
        Assert.Contains("Paragraph number 0 ", text);
    }

    [Fact]
    public void Sanitize_FoldsTypography()
    {
        Assert.Equal("\"Don't\" - ok...", DocWriters.Sanitize("“Don’t” — ok…"));
        Assert.Equal("ab", DocWriters.Sanitize("a中文b"));
    }

    [Fact]
    public void TextEdits_AreDeterministic_AndHitTheRequestedFraction()
    {
        var paras = Enumerable.Range(0, 100).Select(i => string.Join(' ', Enumerable.Range(0, 30).Select(j => "word" + (i * 30 + j) % 211 + "abc"))).ToList();
        var a = TextEdits.ChangeWords(paras, 0.10, 5); var b = TextEdits.ChangeWords(paras, 0.10, 5);
        Assert.Equal(a, b);
        int total = TextEdits.WordCount(paras), diff = 0;
        for (int i = 0; i < paras.Count; i++) { var x = paras[i].Split(' '); var y = a[i].Split(' '); Assert.Equal(x.Length, y.Length); diff += x.Zip(y).Count(p => p.First != p.Second); }
        Assert.InRange(diff / (double)total, 0.07, 0.13);
        Assert.NotEqual(a, TextEdits.ChangeWords(paras, 0.10, 6));
        var sh = TextEdits.Shuffle(paras, 1);
        Assert.Equal(paras.OrderBy(x => x), sh.OrderBy(x => x)); Assert.NotEqual(paras, sh);
        var first = TextEdits.FirstFraction(paras, 0.3);
        Assert.InRange(first.Count, 28, 32); Assert.Equal(paras.Take(first.Count), first);
    }

    [Fact]
    public void Gutenberg_BookLoading_StripsBoilerplate()
    {
        using var t = new HarnessTemp(); var p = t.Combine("b.txt");
        var body = string.Join("\n\n", Enumerable.Range(0, 40).Select(i => $"This is paragraph {i}, it has “quotes” and plenty of ordinary words in it."));
        File.WriteAllText(p, $"The Project Gutenberg eBook\nTitle: A Tale\nAuthor: Some One\n\n*** START OF THE PROJECT GUTENBERG EBOOK A TALE ***\n\n{body}\n\n*** END OF THE PROJECT GUTENBERG EBOOK A TALE ***\nlicense text that must go\n");
        var book = DocumentGen.LoadBook(new SourceFile { Path = p, Rel = "sources/documents/b.txt", Category = "documents", Ext = ".txt" });
        Assert.NotNull(book);
        Assert.Equal("A Tale", book!.Title); Assert.Equal("Some One", book.Author);
        Assert.Equal(40, book.Paras.Count);
        Assert.DoesNotContain(book.Paras, x => x.Contains("license") || x.Contains('“'));
        Assert.Equal(10, DocumentGen.Excerpt(book.Paras, 0, 100).Count == 0 ? 0 : 10);
    }
}
