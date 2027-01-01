using DupScout.Core.Infrastructure;
using DupScout.Core.Storage;

namespace DupScout.Core.Ai;

/// <summary>One stored result kind that was dropped because the model behind it changed, and why.</summary>
public sealed record ProvenanceChange(string Kind, string Reason);

/// <summary>
/// Keeps AI results of different models apart. For every feature kind the cache remembers the fingerprint of the model(s) that produced it
/// (<see cref="ModelInfo.Fingerprint"/>: id, version text and the size and SHA-256 of every file). When the installed model for a kind is a different one
/// (catalogue entry with a new file or hash, a model removed and a different version installed), the stored results of that kind are dropped, so they are
/// recomputed by the new model and a search or grouping never mixes vectors, boxes or face templates of two models.
/// Results saved by DupScout 5.0 have no record; they are adopted as made by the model installed now (the catalogue has not changed since 5.0, which verified every file against it).
/// People: the user's names and corrections are kept (they are keyed by photo and face position, not by template); only templates and automatic groups go.
/// </summary>
public static class ModelProvenance
{
    /// <summary>Model ids whose files produce a feature kind.</summary>
    public static IReadOnlyList<string> ModelsFor(string kind) => kind switch
    {
        AiKinds.Dino => new[] { "dinov2-small" },
        AiKinds.Clip => new[] { "siglip2-b16" },
        AiKinds.Objects => new[] { "yolox-m" },
        AiKinds.Faces => new[] { "yunet" },
        AiKinds.People => new[] { "yunet", "sface" },
        _ => Array.Empty<string>(),
    };
    public static readonly IReadOnlyList<string> Kinds = new[] { AiKinds.Dino, AiKinds.Clip, AiKinds.Objects, AiKinds.Faces, AiKinds.People };

    /// <summary>The feature kinds a model's results end up in.</summary>
    public static IReadOnlyList<string> KindsOf(string modelId) => Kinds.Where(k => ModelsFor(k).Contains(modelId)).ToList();

    /// <summary>The key of the model(s) installed for this kind right now, or null when any of them is not installed.</summary>
    public static string? InstalledKey(ModelStore models, string kind, Func<string, string?>? fingerprintOf = null)
    {
        var parts = new List<string>();
        foreach (var id in ModelsFor(kind)) { var fp = (fingerprintOf ?? models.InstalledFingerprint)(id); if (fp == null) return null; parts.Add(id + ":" + fp); }
        return parts.Count == 0 ? null : string.Join("+", parts);
    }

    /// <summary>The key the current catalogue expects for this kind (what a freshly installed, up-to-date model would have).</summary>
    public static string CatalogueKey(string kind) => string.Join("+", ModelsFor(kind).Select(id => id + ":" + ModelCatalog.Find(id)!.Fingerprint));

    /// <summary>
    /// Compares the recorded model of every kind with the installed one and drops the results that came from another model. Records the installed model for kinds that have
    /// results (or none yet). Safe to call often: it reads a few rows and the model folders' sizes. <paramref name="dropResults"/> does the clearing (default: only the feature rows).
    /// </summary>
    public static IReadOnlyList<ProvenanceChange> Reconcile(Store store, ModelStore models, ILog? log = null, Action<string>? dropResults = null, Func<string, string?>? fingerprintOf = null)
    {
        var changes = new List<ProvenanceChange>();
        foreach (var kind in Kinds)
        {
            var installed = InstalledKey(models, kind, fingerprintOf);
            if (installed == null) continue;                       // no usable model: nothing new can be produced; stored results (if any) keep their record
            var recorded = store.GetModelKey(kind);
            if (recorded == installed) continue;
            if (recorded != null && store.HasFeatureKind(kind))
            {
                (dropResults ?? (k => store.ClearFeatureKinds(k)))(kind);
                var why = $"the model behind '{kind}' changed (was {recorded}, now {installed}); results of the old model were dropped and will be recomputed";
                changes.Add(new ProvenanceChange(kind, why)); log?.Info("Model provenance: " + why);
            }
            store.SetModelKey(kind, installed);
        }
        return changes;
    }
}
