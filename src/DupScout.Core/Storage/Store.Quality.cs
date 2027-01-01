using Microsoft.Data.Sqlite;

namespace DupScout.Core.Storage;

/// <summary>
/// Photos the user marked "fine" so the Photos page stops listing them as blurry, too dark or over-exposed (5.1.1). Keyed by content signature (size:quickhash, or "path:" + path when a photo has no hash yet) like the
/// face decisions, so a mark follows its photo when the file is renamed or moved and never applies to a different picture. The table holds no paths (except the unhashed fallback), is created on first use (idempotent,
/// no schema-version change) and a mark only hides a flag: the measurement itself is untouched and nothing is ever done to the file.
/// </summary>
public sealed partial class Store
{
    private bool _qualitySchema;
    private void EnsureQualitySchema()
    {
        if (_qualitySchema) return;
        lock (_wLock)
        {
            if (_qualitySchema) return;
            Database.Exec(_w, "CREATE TABLE IF NOT EXISTS photo_quality_fine(sig TEXT PRIMARY KEY, marked INTEGER NOT NULL) WITHOUT ROWID;");
            _qualitySchema = true;
        }
    }

    /// <summary>Content signatures of the photos marked fine.</summary>
    public HashSet<string> QualityFineSigs()
    {
        EnsureQualitySchema();
        using var c = OpenRead(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT sig FROM photo_quality_fine";
        using var r = cmd.ExecuteReader(); var s = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read()) s.Add(r.GetString(0));
        return s;
    }

    /// <summary>Marks (or unmarks) photos as fine, by content signature.</summary>
    public void SetQualityFine(IEnumerable<string> sigs, bool fine)
    {
        EnsureQualitySchema();
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction(); using var c = _w.CreateCommand(); c.Transaction = tx;
            c.CommandText = fine ? "INSERT OR REPLACE INTO photo_quality_fine(sig,marked) VALUES(@s,1)" : "DELETE FROM photo_quality_fine WHERE sig=@s";
            foreach (var sig in sigs.Where(x => !string.IsNullOrEmpty(x)).Distinct()) { c.Parameters.Clear(); c.Parameters.AddWithValue("@s", sig); c.ExecuteNonQuery(); }
            tx.Commit();
        }
    }
}
