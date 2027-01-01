using Microsoft.Data.Sqlite;

namespace DupScout.Core.Storage;

/// <summary>Which model (catalogue fingerprint) produced the stored results of one feature kind, and when that was recorded.</summary>
public sealed record ModelUseRow(string Kind, string ModelKey, DateTime RecordedUtc);

/// <summary>
/// Model provenance (5.1). One row per AI feature kind: the key of the model(s) that produced the results in the feature cache. The table is created on first use
/// (idempotent, no schema-version change, nothing existing is touched); it holds no paths, names or face data. See <c>Ai.ModelProvenance</c>.
/// </summary>
public sealed partial class Store
{
    private bool _modelUseSchema;
    private void EnsureModelUseSchema()
    {
        if (_modelUseSchema) return;
        lock (_wLock)
        {
            if (_modelUseSchema) return;
            Database.Exec(_w, "CREATE TABLE IF NOT EXISTS ai_model_use(kind TEXT PRIMARY KEY, model_key TEXT NOT NULL, recorded INTEGER NOT NULL) WITHOUT ROWID;");
            _modelUseSchema = true;
        }
    }

    public List<ModelUseRow> ListModelUse()
    {
        EnsureModelUseSchema();
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT kind,model_key,recorded FROM ai_model_use ORDER BY kind";
        using var r = cmd.ExecuteReader(); var l = new List<ModelUseRow>();
        while (r.Read()) l.Add(new ModelUseRow(r.GetString(0), r.GetString(1), new DateTime(r.GetInt64(2), DateTimeKind.Utc)));
        return l;
    }

    public string? GetModelKey(string kind)
    {
        EnsureModelUseSchema();
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT model_key FROM ai_model_use WHERE kind=@k"; cmd.Parameters.AddWithValue("@k", kind);
        return cmd.ExecuteScalar() as string;
    }

    public void SetModelKey(string kind, string modelKey)
    {
        EnsureModelUseSchema();
        Run("INSERT OR REPLACE INTO ai_model_use(kind,model_key,recorded) VALUES(@k,@m,@t)", ("@k", kind), ("@m", modelKey), ("@t", DateTime.UtcNow.Ticks));
    }

    public void ClearModelKey(string kind) { EnsureModelUseSchema(); Run("DELETE FROM ai_model_use WHERE kind=@k", ("@k", kind)); }

    /// <summary>True when at least one stored result of this kind exists (cheap: stops at the first row).</summary>
    public bool HasFeatureKind(string kind)
    {
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM features WHERE kind=@k LIMIT 1"; cmd.Parameters.AddWithValue("@k", kind);
        return cmd.ExecuteScalar() != null;
    }
}
