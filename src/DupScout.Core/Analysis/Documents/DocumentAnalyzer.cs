using DupScout.Core.Models;

namespace DupScout.Core.Analysis.Documents;

/// <summary>
/// Document similarity: local text extraction (PDF, DOCX, XLSX, PPTX, ODT/ODS/ODP, EPUB, RTF, TXT/CSV/MD), NFKC-normalised text hash
/// plus a 128-slot MinHash over word 5-shingles. Legacy binary DOC/XLS/PPT are not parsed (exact-hash duplicates only).
/// Score = estimated shingle-set Jaccard (overlap estimate, not a probability); identical normalised text scores 1.0.
/// </summary>
public sealed class DocumentAnalyzer : IContentAnalyzer
{
    public const string RelSameText = "Same text content";
    public const string RelMinor = "Minor modifications";
    public const string RelSimilar = "Similar text";
    public const double MinorThreshold = 0.90;

    public string Kind => "document";
    public int Version => 2;      // 2: cut shared strings are marked truncated; older cached results could claim "same text"
    public FileCategory Category => FileCategory.Document;

    private static readonly HashSet<string> Exts = new(StringComparer.OrdinalIgnoreCase)
    { ".pdf", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".epub", ".rtf", ".txt", ".csv", ".md" };

    public bool Supports(string ext) => Exts.Contains(ext);

    internal static ITextExtractor? PickExtractor(string ext) => ext.ToLowerInvariant() switch
    {
        ".pdf" => new PdfExtractor(),
        ".docx" => new DocxExtractor(),
        ".xlsx" => new XlsxExtractor(),
        ".pptx" => new PptxExtractor(),
        ".odt" => new OdfExtractor("ODT"),
        ".ods" => new OdfExtractor("ODS"),
        ".odp" => new OdfExtractor("ODP"),
        ".epub" => new EpubExtractor(),
        ".rtf" => new RtfExtractor(),
        ".txt" => new PlainTextExtractor("TXT"),
        ".csv" => new PlainTextExtractor("CSV"),
        ".md" => new PlainTextExtractor("MD"),
        _ => null,
    };

    public FeatureResult? Extract(AnalysisInput input, CancellationToken ct)
    {
        string path = input.File.Path;
        var ext = !string.IsNullOrEmpty(input.File.Extension) ? input.File.Extension : System.IO.Path.GetExtension(path);
        var ex = PickExtractor(ext);
        if (ex == null) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            if (fs.Length == 0) return null;
            var sink = new TextSink(ct);
            if (!ex.Extract(fs, sink)) return null;
            var f = TextFeatures.Compute(sink.ToString(), sink.Truncated);
            if (f == null) return null;
            var info = $"{f.Words.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} words" + (sink.Pages > 0 ? $", {sink.Pages} pages" : "");
            return new FeatureResult(DocumentBlob.Write(f), new FileMeta(Format: ex.FormatName, Info: info));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ParserBusyException) { throw; }          // not remembered as unreadable: the next scan tries it again
        catch (Exception e)
        {
            input.Log.Warn($"document: {System.IO.Path.GetFileName(path)} skipped ({e.GetType().Name}: {e.Message})");
            return null;
        }
    }

    public IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct)
    {
        var feats = new List<DocumentFeatures>(items.Count); var src = new List<FeatureItem>(items.Count);
        foreach (var it in items)
        {
            var f = DocumentBlob.TryRead(it.Data);
            if (f != null) { feats.Add(f); src.Add(it); }
        }
        var pairs = new List<SimilarPair>();
        void Add(int a, int b, double score, string rel, string method)
        {
            long ia = src[a].FileId, ib = src[b].FileId;
            pairs.Add(ia <= ib ? new SimilarPair(ia, ib, score, rel, method) : new SimilarPair(ib, ia, score, rel, method));
        }

        // 1) identical normalised text (complete extractions only): linked through representatives, never O(n^2)
        var byText = new Dictionary<UInt128, List<int>>();
        for (int i = 0; i < feats.Count; i++)
        {
            if (feats[i].Truncated) continue;
            if (!byText.TryGetValue(feats[i].TextHash, out var l)) byText[feats[i].TextHash] = l = new List<int>();
            l.Add(i);
        }
        var reps = new List<int>();                       // one representative per distinct text, plus every truncated doc
        for (int i = 0; i < feats.Count; i++) if (feats[i].Truncated) reps.Add(i);
        foreach (var g in byText.Values)
        {
            ct.ThrowIfCancellationRequested();
            reps.Add(g[0]);
            SimilarityKit.LinkIdentical(g, m => src[m].File.Sha256, (a, b) => Add(a, b, 1.0, RelSameText, "doc-text-hash"));
        }
        ctx.Progress?.Report(0.2);

        // 2) near-duplicates among representatives: MinHash LSH + signature verification
        double min = Math.Clamp(ctx.Settings.DocumentMinSimilarity, 0.3, 1.0);
        var withSig = reps.Where(r => feats[r].Signature != null).ToList();
        var prog = ctx.Progress == null ? null : new Progress<double>(p => ctx.Progress.Report(0.2 + 0.8 * p));
        foreach (var (x, y, j) in SimilarityKit.FindSimilar(withSig.Select(r => feats[r].Signature!).ToList(), min, ct, prog))
        {
            int a = withSig[x], b = withSig[y];
            var sa = src[a].File.Sha256; var sb = src[b].File.Sha256;
            if (sa != null && sa == sb) continue;
            Add(a, b, j, j >= MinorThreshold ? RelMinor : RelSimilar, "doc-minhash");
        }
        ctx.Progress?.Report(1.0);
        return pairs;
    }
}
