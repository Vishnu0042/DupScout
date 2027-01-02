using DupScout.Core.Analysis.Documents;
using DupScout.Core.Models;

namespace DupScout.Core.Analysis.Archives;

/// <summary>
/// Archive similarity from listings only (nothing is extracted to disk, names are never used as paths): content identity is
/// size + CRC32 per member. Relations: identical member multiset => "Same contents, different archive"; estimated multiset
/// Jaccard (MinHash over size+CRC items, empty files ignored) >= <see cref="MinOverlap"/> => "Overlapping contents". Score = that estimate.
/// Encrypted, corrupt, truncated, over-cap or unsupported archives yield no features (exact-hash duplicates only).
/// </summary>
public sealed class ArchiveAnalyzer : IContentAnalyzer
{
    public const string RelSame = "Same contents, different archive";
    public const string RelOverlap = "Overlapping contents";
    /// <summary>Fixed overlap threshold (independent of SimilaritySettings, which has no archive knob).</summary>
    public const double MinOverlap = 0.80;

    public string Kind => "archive";
    public int Version => 2;      // 2: tar members of other types are listed; older cached listings hid them
    public FileCategory Category => FileCategory.Archive;

    public bool Supports(string ext) => FileTypes.Archives.Contains(ext);

    public FeatureResult? Extract(AnalysisInput input, CancellationToken ct)
    {
        string path = input.File.Path;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            if (fs.Length < 4) return null;
            var r = ArchiveReaders.Read(fs, System.IO.Path.GetFileName(path), ct);
            if (r == null) return null;
            var f = ArchiveFeatureBuilder.Build(r.Value.Entries);
            if (f == null) return null;
            var meta = new FileMeta(Format: $"{r.Value.Format}, {f.Files.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} entries", Info: Human(f.TotalSize));
            return new FeatureResult(ArchiveBlob.Write(f), meta);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            input.Log.Warn($"archive: {System.IO.Path.GetFileName(path)} skipped ({e.GetType().Name}: {e.Message})");
            return null;
        }
    }

    private static string Human(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" }; double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{b} B" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{v:0.#} {u[i]}");
    }

    public IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct)
    {
        var feats = new List<ArchiveFeatures>(items.Count); var src = new List<FeatureItem>(items.Count);
        foreach (var it in items)
        {
            var f = ArchiveBlob.TryRead(it.Data);
            if (f != null) { feats.Add(f); src.Add(it); }
        }
        var pairs = new List<SimilarPair>();
        void Add(int a, int b, double score, string rel, string method)
        {
            long ia = src[a].FileId, ib = src[b].FileId;
            pairs.Add(ia <= ib ? new SimilarPair(ia, ib, score, rel, method) : new SimilarPair(ib, ia, score, rel, method));
        }

        var byContent = new Dictionary<UInt128, List<int>>();
        for (int i = 0; i < feats.Count; i++)
        {
            if (!byContent.TryGetValue(feats[i].ContentHash, out var l)) byContent[feats[i].ContentHash] = l = new List<int>();
            l.Add(i);
        }
        var reps = new List<int>();
        foreach (var g in byContent.Values)
        {
            ct.ThrowIfCancellationRequested();
            reps.Add(g[0]);
            SimilarityKit.LinkIdentical(g, m => src[m].File.Sha256,
                (a, b) => Add(a, b, 1.0, RelSame, feats[a].NameContentHash == feats[b].NameContentHash ? "archive-names+content" : "archive-content-hash"));
        }
        ctx.Progress?.Report(0.2);

        var withSig = reps.Where(r => feats[r].Signature != null).ToList();
        var prog = ctx.Progress == null ? null : new Progress<double>(p => ctx.Progress.Report(0.2 + 0.8 * p));
        foreach (var (x, y, j) in SimilarityKit.FindSimilar(withSig.Select(r => feats[r].Signature!).ToList(), MinOverlap, ct, prog))
        {
            int a = withSig[x], b = withSig[y];
            var sa = src[a].File.Sha256;
            if (sa != null && sa == src[b].File.Sha256) continue;
            Add(a, b, j, RelOverlap, "archive-minhash");
        }
        ctx.Progress?.Report(1.0);
        return pairs;
    }
}
