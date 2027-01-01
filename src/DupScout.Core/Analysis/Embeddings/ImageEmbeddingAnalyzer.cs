using DupScout.Core.Models;

namespace DupScout.Core.Analysis.Embeddings;

/// <summary>
/// Optional "looks alike" matching via a user-imported ONNX image-embedding model (see EmbeddingConfig for the contract).
/// Inert (Supports == false) until EmbeddingConfig.ModelPath points to an existing file; this class and its members never
/// reference onnxruntime types, so the native library is only loaded by EmbeddingRuntime when a model is configured and used.
/// </summary>
public sealed class ImageEmbeddingAnalyzer : IContentAnalyzer
{
    public string Kind => "image-embed";
    /// <summary>1 without a model; otherwise derived from the model file + preprocessing options so a new model re-extracts.</summary>
    public int Version => EmbeddingConfig.ModelVersion;
    public FileCategory Category => FileCategory.Image;

    public bool Supports(string extensionLowerWithDot) => EmbeddingConfig.HasModel && FileTypes.Images.Contains(extensionLowerWithDot);

    public FeatureResult? Extract(AnalysisInput input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { return EmbeddingRuntime.Extract(input, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { input.Log.Warn($"Embedding failed for '{input.File.Path}': {ex.Message}"); return null; }
    }

    public IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct) =>
        EmbeddingMatcher.Match(items, ctx, ct);
}
