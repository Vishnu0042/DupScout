using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using DupScout.Core.Analysis.Documents;
using DupScout.Core.Models;
using Xunit.Abstractions;

namespace DupScout.Tests.Documents;

public class DocumentScaleTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly TempDir _t = new();
    private readonly DocumentAnalyzer _a = new();
    public DocumentScaleTests(ITestOutputHelper o) { _out = o; }
    public void Dispose() => _t.Dispose();

    private static uint[] RandSig(Random r) { var s = new uint[SimilarityKit.SigLen]; for (int i = 0; i < s.Length; i++) s[i] = (uint)r.NextInt64(); return s; }
    private static uint[] Perturb(uint[] s, Random r, double frac) { var c = (uint[])s.Clone(); for (int i = 0; i < c.Length; i++) if (r.NextDouble() < frac) c[i] = (uint)r.NextInt64(); return c; }
    private static UInt128 RandHash(Random r) => new((ulong)r.NextInt64(), (ulong)r.NextInt64());

    private static FeatureItem Item(long id, DocumentFeatures f) =>
        new(id, new FileRecord { Id = id, Path = $"c:\\x\\{id}.txt", Extension = ".txt", Size = 1000 + id }, DocumentBlob.Write(f));

    [Fact]
    public void Match_20kBlobs_MixedWorkload_IsFastAndExact()
    {
        var r = new Random(42); var items = new List<FeatureItem>(); long id = 1;
        var baseSigs = new List<(long id, uint[] sig)>();
        for (int i = 0; i < 16000; i++) { var s = RandSig(r); baseSigs.Add((id, s)); items.Add(Item(id++, new DocumentFeatures(RandHash(r), 5000, 800, false, s))); }
        var planted = new HashSet<(long, long)>();
        for (int i = 0; i < 2000; i++)                                  // ~92% identical signature slots
        {
            var b = baseSigs[i]; items.Add(Item(id, new DocumentFeatures(RandHash(r), 5000, 800, false, Perturb(b.sig, r, 0.08)))); planted.Add((b.id, id)); id++;
        }
        var exact = new HashSet<(long, long)>();
        for (int i = 0; i < 1000; i++)                                  // same normalised text twice
        {
            var h = RandHash(r); var s = RandSig(r);
            items.Add(Item(id, new DocumentFeatures(h, 5000, 800, false, s))); items.Add(Item(id + 1, new DocumentFeatures(h, 5000, 800, false, s))); exact.Add((id, id + 1)); id += 2;
        }
        Assert.Equal(20000, items.Count);
        var sw = Stopwatch.StartNew();
        var pairs = Harness.MatchBlobs(_a, items);
        sw.Stop();
        _out.WriteLine($"[scale] documents Match(20,000 blobs: 16k random + 2k near-dup + 1k exact-text pairs) = {sw.ElapsedMilliseconds} ms, {pairs.Count} pairs");
        var found = pairs.Select(p => (p.A, p.B)).ToHashSet();
        int hits = planted.Count(found.Contains);
        Assert.True(hits >= 1980, $"planted near-duplicates found: {hits}/2000");
        Assert.All(exact, e => Assert.Contains(e, found));
        Assert.Equal(planted.Count(found.Contains) + exact.Count, pairs.Count);   // no false positives among unrelated documents
        Assert.True(sw.ElapsedMilliseconds < 8000, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Match_DegenerateBucket_10kIdenticalDocs_LinksInLinearPairs()
    {
        var r = new Random(7); var items = new List<FeatureItem>(); var h = RandHash(r); var sig = RandSig(r);
        for (int i = 1; i <= 10000; i++) items.Add(Item(i, new DocumentFeatures(h, 9000, 1500, false, sig)));
        for (int i = 10001; i <= 20000; i++) items.Add(Item(i, new DocumentFeatures(RandHash(r), 5000, 800, false, RandSig(r))));
        var sw = Stopwatch.StartNew();
        var pairs = Harness.MatchBlobs(_a, items);
        sw.Stop();
        _out.WriteLine($"[scale] documents Match(10,000 identical + 10,000 random) = {sw.ElapsedMilliseconds} ms, {pairs.Count} pairs");
        Assert.Equal(9999, pairs.Count);
        Assert.All(pairs, p => Assert.Equal(DocumentAnalyzer.RelSameText, p.Relation));
        Assert.True(Harness.AllConnected(pairs, 10000));
        Assert.True(sw.ElapsedMilliseconds < 5000, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Match_DegenerateBucket_10kNearIdenticalDistinctDocs_StaysSubQuadratic()
    {
        var r = new Random(11); var items = new List<FeatureItem>(); var core = RandSig(r);
        for (int i = 1; i <= 10000; i++) items.Add(Item(i, new DocumentFeatures(RandHash(r), 9000, 1500, false, Perturb(core, r, 0.03))));   // J ~ 0.94 pairwise
        for (int i = 10001; i <= 20000; i++) items.Add(Item(i, new DocumentFeatures(RandHash(r), 5000, 800, false, RandSig(r))));
        var sw = Stopwatch.StartNew();
        var pairs = Harness.MatchBlobs(_a, items);
        sw.Stop();
        _out.WriteLine($"[scale] documents Match(10,000 near-identical cluster + 10,000 random) = {sw.ElapsedMilliseconds} ms, {pairs.Count} pairs (a full pairwise scan would be 50,000,000)");
        Assert.True(Harness.AllConnected(pairs, 10000));
        Assert.True(pairs.Count < 200_000);
        Assert.True(sw.ElapsedMilliseconds < 8000, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Timing_Pdf200Pages_Docx5MB_AndTextHeavyDocx()
    {
        // ~200-page PDF
        var paras = TextGen.Paragraphs(1, 96_000);
        var pdf = _t.File("big.pdf"); DocGen.Pdf(pdf, paras, wrap: 12, linesPerPage: 48);
        var sw = Stopwatch.StartNew(); var r = Harness.Extract(_a, pdf); sw.Stop();
        Assert.NotNull(r);
        _out.WriteLine($"[perf] PDF {new FileInfo(pdf).Length / 1024} KB, {r!.Meta.Info}: Extract = {sw.ElapsedMilliseconds} ms");
        Assert.Contains("200 pages", r.Meta.Info);
        Assert.True(sw.ElapsedMilliseconds < 30000);

        // 5 MB DOCX: realistic word document = 200k words of text + incompressible embedded media
        var docx = _t.File("five.docx");
        using (var fs = File.Create(docx)) using (var z = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(z.CreateEntry("word/document.xml").Open(), new UTF8Encoding(false)))
            {
                w.Write("<w:document xmlns:w=\"w\"><w:body>");
                foreach (var p in TextGen.Paragraphs(2, 200_000)) w.Write("<w:p><w:r><w:t>" + p + "</w:t></w:r></w:p>");
                w.Write("</w:body></w:document>");
            }
            var noise = new byte[4_600_000]; new Random(3).NextBytes(noise);
            using var m = z.CreateEntry("word/media/image1.png", CompressionLevel.NoCompression).Open(); m.Write(noise);
        }
        sw.Restart(); var rd = Harness.Extract(_a, docx); sw.Stop();
        Assert.NotNull(rd);
        _out.WriteLine($"[perf] DOCX {new FileInfo(docx).Length / 1024} KB ({rd!.Meta.Info}): Extract = {sw.ElapsedMilliseconds} ms");
        Assert.True(new FileInfo(docx).Length > 5_000_000);
        Assert.True(sw.ElapsedMilliseconds < 30000);

        // text-heavy DOCX that hits the 5M char cap
        var heavy = _t.File("heavy.docx");
        using (var fs = File.Create(heavy)) using (var z = new ZipArchive(fs, ZipArchiveMode.Create))
        using (var w = new StreamWriter(z.CreateEntry("word/document.xml").Open(), new UTF8Encoding(false)))
        {
            w.Write("<w:document xmlns:w=\"w\"><w:body>");
            foreach (var p in TextGen.Paragraphs(5, 1_200_000)) w.Write("<w:p><w:r><w:t>" + p + "</w:t></w:r></w:p>");
            w.Write("</w:body></w:document>");
        }
        sw.Restart(); var rh = Harness.Extract(_a, heavy); sw.Stop();
        _out.WriteLine($"[perf] DOCX text-heavy {new FileInfo(heavy).Length / 1024} KB ({DocumentBlob.TryRead(rh!.Data)!.Words:N0} words kept, truncated={DocumentBlob.TryRead(rh.Data)!.Truncated}): Extract = {sw.ElapsedMilliseconds} ms");
        Assert.True(DocumentBlob.TryRead(rh.Data)!.Truncated);
        Assert.True(sw.ElapsedMilliseconds < 30000);
    }
}
