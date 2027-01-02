using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using DupScout.Core.Analysis.Documents;
using Xunit;

namespace DupScout.Tests.Safety;

/// <summary>F68 (a page that takes very long to read) and F79 (streams that decode to far more than they weigh, wherever a PDF can put one).</summary>
[Collection("Timing")]
public sealed class PdfLimitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-pdf-" + Guid.NewGuid().ToString("N")[..10]);
    public PdfLimitTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // ---------------- a PDF from numbered objects ----------------
    private static byte[] Latin(string s) => Encoding.Latin1.GetBytes(s);
    private static byte[] Stream(string dictionary, byte[] data) => Latin($"<< {dictionary} /Length {data.Length} >>\nstream\n").Concat(data).Concat(Latin("\nendstream")).ToArray();

    private string Write(string name, IReadOnlyList<byte[]> objects)
    {
        var ms = new MemoryStream();
        void W(byte[] b) => ms.Write(b);
        W(Latin("%PDF-1.5\n"));
        var at = new List<long>();
        for (int i = 0; i < objects.Count; i++) { at.Add(ms.Position); W(Latin($"{i + 1} 0 obj\n")); W(objects[i]); W(Latin("\nendobj\n")); }
        long xref = ms.Position;
        W(Latin($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n"));
        foreach (var o in at) W(Latin($"{o:D10} 00000 n \n"));
        W(Latin($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"));
        var path = Path.Combine(_dir, name); File.WriteAllBytes(path, ms.ToArray()); return path;
    }

    private static byte[] Deflate(byte[] head, long zeros)
    {
        var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, true))
        {
            z.Write(head);
            var block = new byte[1 << 20];
            for (long left = zeros; left > 0; left -= block.Length) z.Write(block, 0, (int)Math.Min(block.Length, left));
        }
        return ms.ToArray();
    }

    // ---------------- F68 ----------------
    // forms that draw forms: a few kilobytes that keep the parser busy for a long time, inside one page
    private string SlowPdf(int depth)
    {
        const int fan = 10;
        var objects = new List<byte[]>
        {
            Latin("<< /Type /Catalog /Pages 2 0 R >>"), Latin("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Latin("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 10 10] /Resources << /XObject << /F 5 0 R >> >> /Contents 4 0 R >>"),
            Stream("", Latin("/F Do")),
        };
        for (int level = 0; level < depth; level++)
        {
            int number = 5 + level; bool leaf = level == depth - 1;
            objects.Add(Stream("/Type /XObject /Subtype /Form /BBox [0 0 10 10]" + (leaf ? "" : $" /Resources << /XObject << /F {number + 1} 0 R >> >>"),
                Latin(leaf ? "q Q q Q q Q q Q" : string.Concat(Enumerable.Repeat("/F Do ", fan)))));
        }
        return Write($"slow{depth}.pdf", objects);
    }

    private static void ExtractWithLimit(string path, TimeSpan limit)
    {
        var core = typeof(DocumentText).Assembly;
        var sinkType = core.GetType("DupScout.Core.Analysis.Documents.TextSink", true)!;
        var sink = Activator.CreateInstance(sinkType, CancellationToken.None, 10_000, false)!;
        sinkType.GetProperty("Limit")!.SetValue(sink, limit);
        var extractor = Activator.CreateInstance(core.GetType("DupScout.Core.Analysis.Documents.PdfExtractor", true)!, true)!;
        using var file = File.OpenRead(path);
        extractor.GetType().GetMethod("Extract")!.Invoke(extractor, new[] { file, sink });
    }

    [Fact]
    public void A_page_that_takes_too_long_is_given_up_at_the_deadline()
    {
        var path = SlowPdf(depth: 7);
        var clock = Stopwatch.StartNew();
        var error = Assert.Throws<TargetInvocationException>(() => ExtractWithLimit(path, TimeSpan.FromMilliseconds(300)));
        Assert.IsAssignableFrom<TimeoutException>(error.InnerException);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"gave up only after {clock.Elapsed}");
    }

    // ---------------- F79 ----------------
    private const long Bomb = 600L << 20;

    public static TheoryData<string> Places => new() { "content", "chained", "font map", "object stream", "xref stream" };

    [Theory]
    [MemberData(nameof(Places))]
    public void A_stream_that_decodes_to_far_too_much_is_not_built(string place)
    {
        var catalog = "<< /Type /Catalog /Pages 2 0 R >>";
        var pages = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";
        var page = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>";
        var text = Latin("BT /F1 12 Tf 10 10 Td (hello) Tj ET\n");
        var font = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";
        string path;
        switch (place)
        {
            case "content":
                path = Write("c.pdf", new[] { Latin(catalog), Latin(pages), Latin(page), Stream("/Filter /FlateDecode", Deflate(text, Bomb)), Latin(font) });
                break;
            case "chained":
                path = Write("d.pdf", new[] { Latin(catalog), Latin(pages), Latin(page), Stream("/Filter [/FlateDecode /FlateDecode]", Deflate(Deflate(text, Bomb), 0)), Latin(font) });
                break;
            case "font map":
                path = Write("f.pdf", new[] { Latin(catalog), Latin(pages), Latin(page), Stream("", text),
                    Latin("<< /Type /Font /Subtype /Type0 /BaseFont /X /Encoding /Identity-H /ToUnicode 6 0 R /DescendantFonts [<< /Type /Font /Subtype /CIDFontType2 /BaseFont /X /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> >>] >>"), Stream("/Filter /FlateDecode", Deflate(Latin("begincmap endcmap\n"), Bomb)) });
                break;
            default:
            {
                var ms = new MemoryStream();
                void W(byte[] b) => ms.Write(b);
                W(Latin("%PDF-1.5\n"));
                var offsets = new long[8];
                void Obj(int n, byte[] body) { offsets[n] = ms.Position; W(Latin($"{n} 0 obj\n")); W(body); W(Latin("\nendobj\n")); }
                Obj(2, Latin(pages)); Obj(3, Latin(page)); Obj(4, Stream("", text)); Obj(5, Latin(font));
                if (place == "object stream")
                    Obj(6, Stream("/Type /ObjStm /N 1 /First 4 /Filter /FlateDecode", Deflate(Latin("1 0 " + catalog + "\n"), Bomb)));
                else Obj(1, Latin(catalog));
                long xref = ms.Position; offsets[7] = xref;
                var table = new MemoryStream();
                void Entry(int type, long a, int b) { table.WriteByte((byte)type); for (int s = 24; s >= 0; s -= 8) table.WriteByte((byte)(a >> s)); table.WriteByte((byte)(b >> 8)); table.WriteByte((byte)b); }
                Entry(0, 0, 65535);
                for (int n = 1; n <= 7; n++)
                    if (n == 1 && place == "object stream") Entry(2, 6, 0); else if (offsets[n] == 0) Entry(0, 0, 0); else Entry(1, offsets[n], 0);
                Obj(7, Stream("/Type /XRef /Size 8 /W [1 4 2] /Root 1 0 R /Filter /FlateDecode", Deflate(table.ToArray(), place == "xref stream" ? Bomb : 0)));
                W(Latin($"startxref\n{xref}\n%%EOF\n"));
                path = Path.Combine(_dir, "x.pdf"); File.WriteAllBytes(path, ms.ToArray());
                break;
            }
        }
        long before = GC.GetTotalAllocatedBytes(true);
        var got = DocumentText.TryExtract(path, 10_000, out var cut);
        long allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(allocated < 450L << 20, $"{place}: {allocated >> 20} MB were allocated reading it");
        Assert.True(got == null || cut || place is "xref stream", $"{place}: the text was reported complete");
    }

    [Fact]
    public void Parallel_slow_pages_cannot_leave_more_than_a_few_threads_behind()
    {
        var path = SlowPdf(depth: 6);
        var type = typeof(DocumentText).Assembly.GetType("DupScout.Core.Analysis.Documents.PdfExtractor", true)!;
        var threads = Enumerable.Range(0, 12).Select(_ => new Thread(() => { try { ExtractWithLimit(path, TimeSpan.FromMilliseconds(300)); } catch (TargetInvocationException) { } })).ToList();
        threads.ForEach(t => t.Start()); threads.ForEach(t => t.Join());
        int left = (int)type.GetField("_givenUp", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        for (int i = 0; i < 600 && (int)type.GetField("_givenUp", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)! > 0; i++) Thread.Sleep(100);     // let them finish before other tests read PDFs
        Assert.InRange(left, 0, 4);
    }
}
