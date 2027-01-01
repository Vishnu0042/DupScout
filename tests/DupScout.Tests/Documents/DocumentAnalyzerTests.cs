using System.IO.Compression;
using System.Text;
using DupScout.Core.Analysis.Documents;
using DupScout.Core.Models;

namespace DupScout.Tests.Documents;

public class DocumentAnalyzerTests : IDisposable
{
    private readonly TempDir _t = new();
    private readonly DocumentAnalyzer _a = new();
    public void Dispose() => _t.Dispose();

    [Fact]
    public void Metadata_AndSupports()
    {
        Assert.Equal("document", _a.Kind);
        Assert.Equal(FileCategory.Document, _a.Category);
        foreach (var e in new[] { ".pdf", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".epub", ".rtf", ".txt", ".csv", ".md" }) Assert.True(_a.Supports(e), e);
        foreach (var e in new[] { ".doc", ".xls", ".ppt", ".zip", ".jpg" }) Assert.False(_a.Supports(e), e);   // legacy OLE formats are not parsed
    }

    [Fact]
    public void SameText_AcrossAllFormats_IsIdenticalTextMatch()
    {
        var paras = TextGen.Paragraphs(1, 700);
        var files = new List<string>();
        string P(string n) { var p = _t.File(n); files.Add(p); return p; }
        DocGen.Txt(P("a.txt"), paras); DocGen.Txt(P("a.md"), paras); DocGen.Docx(P("a.docx"), paras); DocGen.Pdf(P("a.pdf"), paras);
        DocGen.Rtf(P("a.rtf"), paras); DocGen.Odf(P("a.odt"), "application/vnd.oasis.opendocument.text", paras);
        DocGen.Pptx(P("a.pptx"), paras); DocGen.Epub(P("a.epub"), paras);

        var hashes = new Dictionary<string, UInt128>();
        foreach (var f in files)
        {
            var r = Harness.Extract(_a, f);
            Assert.NotNull(r);
            var feat = DocumentBlob.TryRead(r!.Data)!;
            hashes[Path.GetExtension(f)] = feat.TextHash;
            Assert.StartsWith(Path.GetExtension(f).TrimStart('.').ToUpperInvariant(), r.Meta.Format!.ToUpperInvariant());
            Assert.Contains("words", r.Meta.Info);
        }
        Assert.True(hashes.Values.Distinct().Count() == 1, string.Join(" | ", hashes.GroupBy(h => h.Value).Select(g => string.Join("/", g.Select(x => x.Key)))));

        var pairs = Harness.MatchFiles(_a, files.ToArray());
        Assert.Equal(files.Count - 1, pairs.Count);                      // linked through a representative, not all pairs
        Assert.All(pairs, p => { Assert.Equal(DocumentAnalyzer.RelSameText, p.Relation); Assert.Equal(1.0, p.Score); });
        Assert.True(Harness.AllConnected(pairs, files.Count));
    }

    [Fact]
    public void NormalisationUnifiesLigaturesCaseUnicodeAndPunctuation()
    {
        var a = _t.File("a.txt"); var b = _t.File("b.docx");
        var body = "The ﬁnal version of the Café report: ÉTÉ 2024, totals and findings for the whole region were reviewed carefully";
        File.WriteAllText(a, body, new UTF8Encoding(true));
        DocGen.Docx(b, new[] { "the final version   of the CAFÉ REPORT -- été 2024; totals... and findings (for the whole region) were reviewed carefully" });
        var ha = DocumentBlob.TryRead(Harness.Extract(_a, a)!.Data)!; var hb = DocumentBlob.TryRead(Harness.Extract(_a, b)!.Data)!;
        Assert.Equal(ha.TextHash, hb.TextHash);
    }

    [Fact]
    public void XlsxOdsAndCsv_TextIsExtracted()
    {
        var x = _t.File("t.xlsx");
        var rows = new[] { new[] { "Customer", "Amount", "#1234.5" }, new[] { "Zebra Holdings", "#42" } };
        DocGen.Xlsx(x, rows);
        var text = DocumentText.TryExtract(x)!;
        foreach (var w in new[] { "Customer", "Amount", "1234.5", "Zebra Holdings", "42" }) Assert.Contains(w, text);
        Assert.DoesNotContain("PHONETICNOISE", text);
        var ods = _t.File("t.ods"); DocGen.Odf(ods, "application/vnd.oasis.opendocument.spreadsheet", new[] { "Customer", "Amount" });
        Assert.Contains("Customer", DocumentText.TryExtract(ods)!); Assert.DoesNotContain("STYLENOISE", DocumentText.TryExtract(ods)!);
        var csv = _t.File("t.csv"); File.WriteAllText(csv, "Customer,Amount\nZebra Holdings,42\n");
        Assert.Contains("Zebra Holdings", DocumentText.TryExtract(csv)!);
        var r = Harness.Extract(_a, x);                                   // < 20 chars?  "customer amount 1234.5 zebra holdings 42" = ok
        Assert.NotNull(r);
    }

    [Fact]
    public void Epub_FollowsSpine_StripsMarkupScriptsAndDecodesEntities()
    {
        var paras = new List<string> { "Alpha first chapter text", "Fish & chips <b> are é great" };
        paras.AddRange(Enumerable.Range(0, 10).Select(i => "filler paragraph number " + i));
        var e = _t.File("b.epub"); DocGen.Epub(e, paras, reverseSpine: true);
        var text = DocumentText.TryExtract(e)!;
        Assert.DoesNotContain("SCRIPTNOISE", text); Assert.DoesNotContain("color:red", text); Assert.DoesNotContain("<p>", text);
        Assert.Contains("Fish & chips <b> are é great", text);
        Assert.True(text.IndexOf("filler paragraph number 9", StringComparison.Ordinal) < text.IndexOf("Alpha first", StringComparison.Ordinal), "spine is reversed");
    }

    [Fact]
    public void Rtf_HandlesEscapesDestinationsAndUnicode()
    {
        var p = _t.File("x.rtf");
        File.WriteAllText(p, @"{\rtf1\ansi\ansicpg1252\uc1{\fonttbl{\f0 Arial;}}{\*\generator Hidden Gen;}{\info{\title Secret Title}}\pard Caf\'e9 \u" + @"8364? \u233\'e9 {\b bold}\par next line \{braces\} \tab end of the sample document text.}");
        var t = DocumentText.TryExtract(p)!;
        Assert.Contains("Café", t); Assert.Contains("€", t); Assert.Contains("é", t);
        Assert.Contains("bold", t); Assert.Contains("{braces}", t);
        Assert.DoesNotContain("Arial", t); Assert.DoesNotContain("Hidden", t); Assert.DoesNotContain("Secret", t);
        Assert.Contains("\n", t);
        Assert.DoesNotContain("éé", t);                         // \u233 + fallback \'e9 skipped via \uc1
    }

    [Fact]
    public void PlainText_DetectsEncodings()
    {
        var s = "Zażółć gęślą jaźń and café € naïve, a long enough sentence of ordinary words.";
        var enc = new (string name, Encoding e, bool bom)[]
        {
            ("u8bom", new UTF8Encoding(true), true), ("u8", new UTF8Encoding(false), false),
            ("u16le", new UnicodeEncoding(false, true), true), ("u16be", new UnicodeEncoding(true, true), true),
            ("u16nobom", new UnicodeEncoding(false, false), false),
        };
        foreach (var (name, e, bom) in enc)
        {
            var p = _t.File(name + ".txt");
            var body = e.GetBytes(s); var pre = bom ? e.GetPreamble() : Array.Empty<byte>();
            File.WriteAllBytes(p, pre.Concat(body).ToArray());
            Assert.Equal(s, DocumentText.TryExtract(p));
        }
        var ansi = _t.File("ansi.txt");
        File.WriteAllBytes(ansi, new byte[] { (byte)'c', (byte)'a', (byte)'f', 0xE9, (byte)' ', (byte)'m', (byte)'e', (byte)'n', (byte)'u' });   // invalid UTF-8 => ANSI fallback
        var t = DocumentText.TryExtract(ansi);
        Assert.NotNull(t); Assert.StartsWith("caf", t); Assert.EndsWith(" menu", t);
    }

    [Fact]
    public void OneOrTwoWordEdits_AreMinorModifications()
    {
        var words = TextGen.Words(7, 2000);
        var edited = (string[])words.Clone();
        edited[400] = "zzzedited"; edited[1500] = "qqqchanged";
        string Join(string[] w) => string.Join(' ', w.Chunk(80).Select(c => string.Join(' ', c)));
        var f1 = _t.File("v1.docx"); var f2 = _t.File("v2.txt"); var f3 = _t.File("v3.pdf");
        DocGen.Docx(f1, new[] { Join(words) }); DocGen.Txt(f2, new[] { Join(edited) });
        DocGen.Pdf(f3, new[] { Join(edited) });
        var pairs = Harness.MatchFiles(_a, f1, f2, f3);
        var p12 = pairs.Single(p => p.A == 1 && p.B == 2);
        Assert.Equal(DocumentAnalyzer.RelMinor, p12.Relation); Assert.InRange(p12.Score!.Value, 0.9, 1.0);
        Assert.Contains(pairs, p => p.A == 2 && p.B == 3 && p.Relation == DocumentAnalyzer.RelSameText);
        Assert.True(Harness.AllConnected(pairs, 3));
    }

    [Fact]
    public void ModerateEdits_AreSimilarText_AndThresholdIsHonoured()
    {
        var words = TextGen.Words(9, 1000);
        var edited = (string[])words.Clone();
        for (int i = 20; i < 1000; i += 18) edited[i] = "mod" + i;                // ~54 edits => J ~ 0.6
        var f1 = _t.File("a.txt"); var f2 = _t.File("b.txt");
        DocGen.Txt(f1, new[] { string.Join(' ', words) }); DocGen.Txt(f2, new[] { string.Join(' ', edited) });
        var low = Harness.MatchFiles(_a, f1, f2);
        Assert.Empty(low);                                                   // below default 0.80
        var items = new[] { f1, f2 }.Select((p, i) => new FeatureItem(i + 1, Harness.Rec(p, i + 1), Harness.Extract(_a, p)!.Data)).ToList();
        var relaxed = Harness.MatchBlobs(_a, items, 0.4);
        var pair = Assert.Single(relaxed);
        Assert.Equal(DocumentAnalyzer.RelSimilar, pair.Relation); Assert.InRange(pair.Score!.Value, 0.3, 0.85);
    }

    [Fact]
    public void UnrelatedTexts_ProduceNoPairs()
    {
        var files = new List<string>();
        for (int s = 100; s < 124; s++)
        {
            var p = _t.File($"u{s}" + (s % 3 == 0 ? ".docx" : s % 3 == 1 ? ".txt" : ".rtf"));
            var paras = TextGen.Paragraphs(s, 300 + s);
            if (p.EndsWith(".docx")) DocGen.Docx(p, paras); else if (p.EndsWith(".txt")) DocGen.Txt(p, paras); else DocGen.Rtf(p, paras);
            files.Add(p);
        }
        Assert.Empty(Harness.MatchFiles(_a, files.ToArray()));
    }

    [Fact]
    public void TinyDocs_DoNotCollide_ButIdenticalTinyTextStillMatches()
    {
        string[] tiny = { "the red fox jumped high", "the blue fox jumped high", "a green fox jumped high up", "alpha beta gamma delta epsilon" };
        var ps = new List<string>();
        for (int i = 0; i < tiny.Length; i++) { var p = _t.File($"t{i}.txt"); File.WriteAllText(p, tiny[i]); ps.Add(p); }
        Assert.Empty(Harness.MatchFiles(_a, ps.ToArray()));                 // < 20 words: no similarity path at all
        var s = DocumentBlob.TryRead(Harness.Extract(_a, ps[0])!.Data)!;
        Assert.Null(s.Signature);

        var x = _t.File("same1.txt"); var y = _t.File("same2.rtf");
        File.WriteAllText(x, "This is a short note ok."); DocGen.Rtf(y, new[] { "This is a short note ok." });
        var pairs = Harness.MatchFiles(_a, x, y);
        Assert.Equal(DocumentAnalyzer.RelSameText, Assert.Single(pairs).Relation);

        var z = _t.File("nano.txt"); File.WriteAllText(z, "too short");   // < 20 chars
        Assert.Null(Harness.Extract(_a, z));
    }

    [Fact]
    public void IdenticalNonNullSha_IsSkipped_AndIdenticalFilesDoNotBlockOthers()
    {
        var paras = TextGen.Paragraphs(3, 300);
        var a = _t.File("a.txt"); var b = _t.File("b.txt"); var c = _t.File("c.docx");
        DocGen.Txt(a, paras); File.Copy(a, b); DocGen.Docx(c, paras);
        var items = new[] { (a, "S1"), (b, "S1"), (c, "S2") }.Select((x, i) => new FeatureItem(i + 1, Harness.Rec(x.Item1, i + 1, x.Item2), Harness.Extract(_a, x.Item1)!.Data)).ToList();
        var pairs = Harness.MatchBlobs(_a, items);
        Assert.DoesNotContain(pairs, p => p.A == 1 && p.B == 2);
        Assert.Equal(2, pairs.Count);                                       // a-c and b-c: both exact copies still reach the docx
        Assert.True(Harness.AllConnected(pairs, 3));
    }

    [Fact]
    public void CorruptTruncatedEmptyAndEncryptedFiles_ReturnNull_WithoutThrowing()
    {
        var paras = TextGen.Paragraphs(5, 400);
        string[] good = { "g.docx", "g.pdf", "g.xlsx", "g.pptx", "g.odt", "g.epub", "g.rtf" };
        DocGen.Docx(_t.File("g.docx"), paras); DocGen.Pdf(_t.File("g.pdf"), paras); DocGen.Xlsx(_t.File("g.xlsx"), new[] { paras.ToArray() });
        DocGen.Pptx(_t.File("g.pptx"), paras); DocGen.Odf(_t.File("g.odt"), "x", paras); DocGen.Epub(_t.File("g.epub"), paras); DocGen.Rtf(_t.File("g.rtf"), paras);
        var rnd = new Random(1); int checkedFiles = 0;
        foreach (var g in good)
        {
            var bytes = File.ReadAllBytes(_t.File(g)); var ext = Path.GetExtension(g);
            Assert.NotNull(Harness.Extract(_a, _t.File(g)));
            void Check(string tag, byte[] data) { var p = _t.File(tag + ext); File.WriteAllBytes(p, data); var r = Record.Exception(() => Harness.Extract(_a, p)); Assert.Null(r); checkedFiles++; }
            Check("empty", Array.Empty<byte>());
            Check("trunc50", bytes[..(bytes.Length / 2)]);
            Check("trunc10", bytes[..Math.Max(1, bytes.Length / 10)]);
            var noise = new byte[4096]; rnd.NextBytes(noise); Check("noise", noise);
            if (ext is not (".rtf" or ".pdf")) { Assert.Null(Harness.Extract(_a, _t.File("empty" + ext))); Assert.Null(Harness.Extract(_a, _t.File("noise" + ext))); Assert.Null(Harness.Extract(_a, _t.File("trunc10" + ext))); }
            if (ext is ".docx" or ".xlsx" or ".pptx") Assert.Null(Harness.Extract(_a, _t.File("trunc50" + ext)));   // central directory is at the end
        }
        Assert.Null(Harness.Extract(_a, _t.File("noise.pdf")));
        Assert.Null(Harness.Extract(_a, _t.File("noise.rtf")));              // no {\rtf header
        // password-protected OOXML is an OLE compound file, not a zip; legacy .doc likewise
        var ole = new byte[8192]; new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(ole, 0); rnd.NextBytes(ole.AsSpan(512));
        File.WriteAllBytes(_t.File("enc.docx"), ole); File.WriteAllBytes(_t.File("legacy.doc"), ole);
        Assert.Null(Harness.Extract(_a, _t.File("enc.docx"))); Assert.Null(Harness.Extract(_a, _t.File("legacy.doc")));
        Assert.Null(Harness.Extract(_a, _t.File("does-not-exist.docx")));
        Assert.Null(DocumentText.TryExtract(_t.File("enc.docx")));
        Assert.True(checkedFiles >= 28);
        // zip without the expected part
        using (var fs = File.Create(_t.File("hollow.docx"))) using (var z = new ZipArchive(fs, ZipArchiveMode.Create)) { using var w = new StreamWriter(z.CreateEntry("readme.txt").Open()); w.Write("nothing here"); }
        Assert.Null(Harness.Extract(_a, _t.File("hollow.docx")));
        // XML that is not well-formed
        using (var fs = File.Create(_t.File("badxml.docx"))) using (var z = new ZipArchive(fs, ZipArchiveMode.Create)) { using var w = new StreamWriter(z.CreateEntry("word/document.xml").Open()); w.Write("<w:document><w:p><w:t>unclosed"); }
        Assert.Null(Harness.Extract(_a, _t.File("badxml.docx")));
    }

    [Fact]
    public void PdfWithBrokenXref_IsHandledLeniently_OrRejected_NeverThrows()
    {
        var p = _t.File("x.pdf"); DocGen.Pdf(p, TextGen.Paragraphs(2, 300));
        var s = File.ReadAllText(p, Encoding.Latin1).Replace("startxref\n", "startxref\n9");
        File.WriteAllText(_t.File("y.pdf"), s, Encoding.Latin1);
        Assert.Null(Record.Exception(() => Harness.Extract(_a, _t.File("y.pdf"))));
    }

    private static void WriteBombDocx(string path, long uncompressed)
    {
        using var fs = File.Create(path); using var z = new ZipArchive(fs, ZipArchiveMode.Create);
        using var s = z.CreateEntry("word/document.xml", CompressionLevel.SmallestSize).Open();
        s.Write("<w:document xmlns:w=\"w\"><w:body>"u8);
        var blank = new byte[1 << 20]; Array.Fill(blank, (byte)' ');
        for (long w = 0; w < uncompressed; w += blank.Length) s.Write(blank);
        s.Write("<w:p><w:r><w:t>bomb</w:t></w:r></w:p></w:body></w:document>"u8);
    }

    [Fact]
    public void ZipBombStyleDocx_IsRejectedQuickly_WithoutMemoryBlowup()
    {
        var big = _t.File("bomb200.docx"); WriteBombDocx(big, 200L << 20);           // > 64 MB declared => rejected before reading
        var mid = _t.File("bomb60.docx"); WriteBombDocx(mid, 60L << 20);             // under size cap but ratio ~1000:1 => rejected
        Assert.True(new FileInfo(big).Length < 1_000_000, "bomb should be tiny on disk");
        foreach (var f in new[] { big, mid })
        {
            long before = GC.GetAllocatedBytesForCurrentThread();   // this thread only: the process-wide counter also counted tests running in parallel (5.2 build failure)
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.Null(Harness.Extract(_a, f));
            sw.Stop(); long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(sw.ElapsedMilliseconds < 2000, $"{Path.GetFileName(f)} took {sw.ElapsedMilliseconds} ms");
            Assert.True(alloc < 40L << 20, $"allocated {alloc >> 20} MB");
        }
    }

    [Fact]
    public void HugeTextRun_HitsCharCap_FlaggedTruncated_AndStaysBounded()
    {
        var p = _t.File("huge.txt");
        using (var w = new StreamWriter(p)) { var line = string.Join(' ', TextGen.Words(1, 100)); for (int i = 0; i < 100_000; i++) w.WriteLine(line + i); }   // ~60 MB > byte cap
        var r = Harness.Extract(_a, p)!;
        var f = DocumentBlob.TryRead(r.Data)!;
        Assert.True(f.Truncated);
        Assert.InRange(f.Chars, 1_000_000, 5_000_100);
    }

    [Fact]
    public void XxeAndDtdPayloads_AreNotResolved()
    {
        var secret = _t.File("secret.txt"); File.WriteAllText(secret, "TOPSECRETMARKER1234 " + string.Join(' ', TextGen.Words(1, 50)));
        var uri = new Uri(secret).AbsoluteUri;
        var dt = $"<!DOCTYPE d [<!ENTITY xxe SYSTEM \"{uri}\">]>";
        var body = new[] { "intro paragraph with enough words to be a real document in this test case", "&xxe;" };
        var d = _t.File("xxe.docx"); DocGen.Docx(d, body, dt);
        Assert.Null(Harness.Extract(_a, d));                                         // DTD is prohibited => whole part rejected
        Assert.Null(DocumentText.TryExtract(d));
        var laughs = "<!DOCTYPE l [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\"><!ENTITY c \"&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;\"><!ENTITY d \"&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;\">]>";
        var l = _t.File("laughs.docx"); DocGen.Docx(l, new[] { "&d;&d;&d;&d;&d;&d;&d;&d;&d;&d;" }, laughs);
        var sw = System.Diagnostics.Stopwatch.StartNew(); Assert.Null(Harness.Extract(_a, l)); Assert.True(sw.ElapsedMilliseconds < 1000);
        // external parameter entity in an ODF part
        var o = _t.File("xxe.odt");
        using (var fs = File.Create(o)) using (var z = new ZipArchive(fs, ZipArchiveMode.Create)) { using var w = new StreamWriter(z.CreateEntry("content.xml").Open()); w.Write($"<?xml version=\"1.0\"?>{dt}<r><text:p xmlns:text=\"t\">&xxe;</text:p></r>"); }
        Assert.Null(DocumentText.TryExtract(o));
    }

    [Fact]
    public void DocumentText_KeepsLineBreaks_RespectsCap_AndRejectsUnsupported()
    {
        var d = _t.File("p.docx"); DocGen.Docx(d, new[] { "First paragraph here", "Second paragraph here" });
        Assert.Equal("First paragraph here\nSecond paragraph here", DocumentText.TryExtract(d));
        var cut = DocumentText.TryExtract(d, 10)!; Assert.True(cut.Length <= 10); Assert.StartsWith("First para", cut);
        var pdf = _t.File("p.pdf"); DocGen.Pdf(pdf, new[] { "Alpha beta gamma", "Delta epsilon zeta" });
        var pt = DocumentText.TryExtract(pdf)!; Assert.Contains("Alpha beta gamma", pt); Assert.Contains("\n", pt);
        File.WriteAllBytes(_t.File("old.doc"), new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 1, 2, 3, 4 });
        Assert.Null(DocumentText.TryExtract(_t.File("old.doc")));
        Assert.Null(DocumentText.TryExtract(_t.File("missing.txt")));
        Assert.Null(DocumentText.TryExtract(_t.File("x.unknown")));
    }

    [Fact]
    public void Extract_HonoursCancellation()
    {
        var d = _t.File("c.docx"); DocGen.Docx(d, TextGen.Paragraphs(1, 5000));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Harness.Extract(_a, d, cts.Token));
    }

    [Fact]
    public void Extract_WorksOnFilesOpenedByOthers_AndDoesNotModifyThem()
    {
        var p = _t.File("lock.txt"); DocGen.Txt(p, TextGen.Paragraphs(4, 200));
        var before = File.ReadAllBytes(p); var stamp = File.GetLastWriteTimeUtc(p);
        using (var other = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            Assert.NotNull(Harness.Extract(_a, p));
        Assert.Equal(before, File.ReadAllBytes(p)); Assert.Equal(stamp, File.GetLastWriteTimeUtc(p));
        Assert.Equal(new[] { "lock.txt" }, Directory.GetFiles(_t.Path, "lock*").Select(Path.GetFileName));   // no temp files next to the source
    }
}
