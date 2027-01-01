using System.Buffers.Binary;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Analysis;
using DupScout.Core.Models;

namespace DupScout.Core.Ai;

public static class AiKinds { public const string Dino = "photo-dino", Clip = "photo-siglip2", Objects = "photo-objects", Faces = "photo-faces", People = "photo-people", Quality = "photo-quality"; }

/// <summary>Binary forms of the AI results kept in the feature cache (no pictures, no face templates).</summary>
public static class AiBlob
{
    public static byte[] Vector(float[] v)
    {
        var b = new byte[3 + v.Length * 4]; b[0] = 1; BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), (ushort)v.Length);
        Buffer.BlockCopy(v, 0, b, 3, v.Length * 4); return b;
    }
    public static float[]? ReadVector(byte[] b)
    {
        if (b.Length < 3 || b[0] != 1) return null; int n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(1));
        if (b.Length != 3 + n * 4) return null; var v = new float[n]; Buffer.BlockCopy(b, 3, v, 0, n * 4); return v;
    }
    public static byte[] Objects(IReadOnlyList<ObjectBox> l)
    {
        var b = new byte[3 + l.Count * 21]; b[0] = 1; BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), (ushort)l.Count); int o = 3;
        foreach (var x in l) { b[o++] = (byte)x.Class; foreach (var f in new[] { x.Score, x.X, x.Y, x.W, x.H }) { BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o), f); o += 4; } }
        return b;
    }
    public static List<ObjectBox>? ReadObjects(byte[] b)
    {
        if (b.Length < 3 || b[0] != 1) return null; int n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(1)); if (b.Length != 3 + n * 21) return null;
        var l = new List<ObjectBox>(n); int o = 3;
        for (int i = 0; i < n; i++) { int c = b[o++]; float F() { var v = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(o)); o += 4; return v; } float s = F(), x = F(), y = F(), w = F(), h = F(); l.Add(new ObjectBox(c, s, x, y, w, h)); }
        return l;
    }
    public static byte[] Faces(IReadOnlyList<FaceBox> l)
    {
        var b = new byte[3 + l.Count * 20]; b[0] = 1; BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), (ushort)l.Count); int o = 3;
        foreach (var x in l) foreach (var f in new[] { x.Score, x.X, x.Y, x.W, x.H }) { BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o), f); o += 4; }
        return b;
    }
    public static List<FaceBox>? ReadFaces(byte[] b)
    {
        if (b.Length < 3 || b[0] != 1) return null; int n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(1)); if (b.Length != 3 + n * 20) return null;
        var l = new List<FaceBox>(n); int o = 3;
        for (int i = 0; i < n; i++) { float F() { var v = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(o)); o += 4; return v; } float s = F(), x = F(), y = F(), w = F(), h = F(); l.Add(new FaceBox(x, y, w, h, s)); }
        return l;
    }
}

/// <summary>
/// Feature-cache adapters for the optional AI models. They implement <see cref="IContentAnalyzer"/> only to reuse the cache/batching pipeline;
/// <c>Supports</c> is always false and they have a constructor argument, so duplicate scans never discover or run them: Photo Intelligence
/// calls the pipeline on them explicitly. They find no "pairs": semantic similarity is never reported as a duplicate.
/// </summary>
public abstract class AiAnalyzer(string kind, int version) : IContentAnalyzer
{
    public string Kind => kind; public int Version => version; public FileCategory Category => FileCategory.Image;
    public bool Supports(string ext) => false;
    public virtual int WorkerMemoryMb => 0;
    public virtual bool DedicatedThreads => false;
    public abstract FeatureResult? Extract(AnalysisInput input, CancellationToken ct);
    public IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct) => Array.Empty<SimilarPair>();
    protected static FeatureResult Done(byte[] data) => new(data, new FileMeta());
}

public sealed class DinoAnalyzer(Func<DinoEmbedder> engine) : AiAnalyzer(AiKinds.Dino, 1)
{
    public override FeatureResult? Extract(AnalysisInput i, CancellationToken ct) { ct.ThrowIfCancellationRequested(); var v = engine().Embed(i.File.Path); return v == null ? null : Done(AiBlob.Vector(v)); }
}
public sealed class SigLipAnalyzer(Func<SigLipEmbedder> engine) : AiAnalyzer(AiKinds.Clip, 1)
{
    public override FeatureResult? Extract(AnalysisInput i, CancellationToken ct) { ct.ThrowIfCancellationRequested(); var v = engine().EmbedImage(i.File.Path); return v == null ? null : Done(AiBlob.Vector(v)); }
}
public sealed class ObjectsAnalyzer(Func<ObjectDetector> engine) : AiAnalyzer(AiKinds.Objects, 3)   // 3: pictures are turned upright by EXIF before detection
{
    public override FeatureResult? Extract(AnalysisInput i, CancellationToken ct) { ct.ThrowIfCancellationRequested(); var l = engine().Detect(i.File.Path); return l == null ? null : Done(AiBlob.Objects(l)); }
}
public sealed class FacesAnalyzer(Func<FaceDetector> engine) : AiAnalyzer(AiKinds.Faces, 2)   // 2: upright
{
    public override FeatureResult? Extract(AnalysisInput i, CancellationToken ct) { ct.ThrowIfCancellationRequested(); var l = engine().Detect(i.File.Path); return l == null ? null : Done(AiBlob.Faces(l)); }
}

/// <summary>Faces with their (encrypted) templates for recognising people. Version 1 = SFace templates, YuNet boxes and landmarks, EXIF-upright pictures.</summary>
public sealed class PeopleAnalyzer(Func<FaceEngine> engine) : AiAnalyzer(AiKinds.People, 2)   // 2 (5.1): larger decode and detection size, small faces in big photos are found
{
    /// <summary>
    /// Measured (docs/history/V5_1_SCALE_REPORT.md): a worker thread keeps one YuNet detector per picture size it has seen, about 265 MB of native buffers for a 2700 x 1800 picture (portrait and landscape are two sizes), plus about 65 MB
    /// for the decoded picture. With the 96 MB default the Balanced budget allowed 10 workers and the process reached 4-5 GB.
    /// </summary>
    public override int WorkerMemoryMb => 560;
    /// <summary>The per-size detectors are thread-static: on their own threads they are freed when the pass ends instead of staying with idle pool threads (2-3 GB measured after a finished run).</summary>
    public override bool DedicatedThreads => true;
    public override FeatureResult? Extract(AnalysisInput i, CancellationToken ct) { ct.ThrowIfCancellationRequested(); var l = engine().Analyse(i.File.Path); return l == null ? null : Done(FaceBlob.Write(l)); }
}
