using DupScout.Core.Models;
using Microsoft.Data.Sqlite;

namespace DupScout.Core.Storage;

public sealed record CollectionRow(long Id, string Name, string Kind, int Items);

/// <summary>Photo Intelligence storage: image listings for search, and user-managed albums / person labels (v4). All user data, all local.</summary>
public sealed partial class Store
{
    /// <summary>Indexed image files whose path is under any of <paramref name="roots"/> (empty = all indexed images).</summary>
    public List<FileRecord> ListImages(IReadOnlyList<string> roots)
    {
        using var c = OpenRead();
        using var cmd = c.CreateCommand();
        var where = new List<string> { "category=1" };
        for (int i = 0; i < roots.Count; i++)
        {
            var r = roots[i].TrimEnd('\\') + "\\";
            where.Add("@r" + i);   // placeholder, replaced below
            cmd.Parameters.AddWithValue("@r" + i, r.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        }
        string pathFilter = roots.Count == 0 ? "" : " AND (" + string.Join(" OR ", Enumerable.Range(0, roots.Count).Select(i => $"path LIKE @r{i} ESCAPE '\\'")) + ")";
        cmd.CommandText = $"SELECT id,path,size,ext,ctime,mtime,attrs,category,quick,sha256,width,height FROM files WHERE category=1{pathFilter}";
        using var rd = cmd.ExecuteReader();
        var list = new List<FileRecord>();
        while (rd.Read())
            list.Add(new FileRecord
            {
                Id = rd.GetInt64(0), Path = rd.GetString(1), Size = rd.GetInt64(2), Extension = rd.GetString(3),
                CreatedUtc = new DateTime(rd.IsDBNull(4) ? 0 : rd.GetInt64(4), DateTimeKind.Utc), ModifiedUtc = new DateTime(rd.IsDBNull(5) ? 0 : rd.GetInt64(5), DateTimeKind.Utc),
                Attributes = (FileAttributes)(rd.IsDBNull(6) ? 0 : rd.GetInt32(6)), Category = (FileCategory)rd.GetInt32(7),
                QuickHash = rd.IsDBNull(8) ? null : rd.GetString(8), Sha256 = rd.IsDBNull(9) ? null : rd.GetString(9),
                Meta = rd.IsDBNull(10) && rd.IsDBNull(11) ? null : new FileMeta(rd.IsDBNull(10) ? null : rd.GetInt32(10), rd.IsDBNull(11) ? null : rd.GetInt32(11)),
            });
        return list;
    }

    /// <summary>One indexed image by its path (case-insensitive), or null.</summary>
    public FileRecord? FindImage(string path)
    {
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,path,size,ext,mtime,width,height FROM files WHERE category=1 AND path=@p LIMIT 1"; cmd.Parameters.AddWithValue("@p", path);
        using var rd = cmd.ExecuteReader(); if (!rd.Read()) return null;
        return new FileRecord { Id = rd.GetInt64(0), Path = rd.GetString(1), Size = rd.GetInt64(2), Extension = rd.GetString(3), ModifiedUtc = new DateTime(rd.IsDBNull(4) ? 0 : rd.GetInt64(4), DateTimeKind.Utc), Category = FileCategory.Image,
            Meta = rd.IsDBNull(5) && rd.IsDBNull(6) ? null : new FileMeta(rd.IsDBNull(5) ? null : rd.GetInt32(5), rd.IsDBNull(6) ? null : rd.GetInt32(6)) };
    }

    /// <summary>Ids of the files that have a stored result of this kind (no data read).</summary>
    public List<long> FeatureIds(string kind)
    {
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT file_id FROM features WHERE kind=@k"; cmd.Parameters.AddWithValue("@k", kind);
        using var r = cmd.ExecuteReader(); var l = new List<long>(); while (r.Read()) l.Add(r.GetInt64(0)); return l;
    }
    /// <summary>Deletes the stored result of one kind for the given files only (one transaction). Nothing else is touched.</summary>
    public void ClearFeatureRows(string kind, IReadOnlyCollection<long> fileIds)
    {
        if (fileIds.Count == 0) return;
        EnsurePeopleSchema();
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction(); using var c = _w.CreateCommand(); c.Transaction = tx;
            c.CommandText = "DELETE FROM features WHERE file_id=@i AND kind=@k"; c.Parameters.AddWithValue("@k", kind); var p = c.Parameters.Add("@i", SqliteType.Integer);
            foreach (var id in fileIds) { p.Value = id; c.ExecuteNonQuery(); }
            if (kind == "photo-people") BumpDecisions(tx);
            tx.Commit();
        }
    }
    public int FeatureCount(string kind)
    {
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM features WHERE kind=@k"; cmd.Parameters.AddWithValue("@k", kind);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
    /// <summary>Every stored blob of one kind (used for the face-data summary only; face boxes are tiny).</summary>
    public List<byte[]> LoadAllFeatureData(string kind)
    {
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT data FROM features WHERE +kind=@k"; cmd.Parameters.AddWithValue("@k", kind);
        using var r = cmd.ExecuteReader(); var l = new List<byte[]>(); while (r.Read()) l.Add((byte[])r[0]); return l;
    }

    // ---------- albums and person labels (user-made) ----------
    public long CreateCollection(string kind, string name)
    {
        name = name.Trim(); if (name.Length == 0) throw new ArgumentException("A name is required.");
        lock (_wLock)
        {
            using var c = _w.CreateCommand();
            c.CommandText = "INSERT INTO collections(name,kind,created) VALUES(@n,@k,@t) ON CONFLICT(kind,name) DO UPDATE SET name=name RETURNING id";
            c.Parameters.AddWithValue("@n", name); c.Parameters.AddWithValue("@k", kind); c.Parameters.AddWithValue("@t", DateTime.UtcNow.Ticks);
            return (long)c.ExecuteScalar()!;
        }
    }

    public void RenameCollection(long id, string name) => Run("UPDATE collections SET name=@n WHERE id=@i", ("@n", name.Trim()), ("@i", id));
    public void DeleteCollection(long id) => Run("DELETE FROM collections WHERE id=@i", ("@i", id));

    public List<CollectionRow> ListCollections(string kind)
    {
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT c.id,c.name,c.kind,(SELECT COUNT(*) FROM collection_items i WHERE i.collection_id=c.id) FROM collections c WHERE c.kind=@k ORDER BY c.name";
        cmd.Parameters.AddWithValue("@k", kind);
        using var r = cmd.ExecuteReader(); var l = new List<CollectionRow>();
        while (r.Read()) l.Add(new CollectionRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3)));
        return l;
    }

    public void AddToCollection(long id, IEnumerable<string> paths)
    {
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction(); using var c = _w.CreateCommand(); c.Transaction = tx;
            c.CommandText = "INSERT OR IGNORE INTO collection_items(collection_id,path,added) VALUES(@i,@p,@t)";
            foreach (var p in paths) { c.Parameters.Clear(); c.Parameters.AddWithValue("@i", id); c.Parameters.AddWithValue("@p", p); c.Parameters.AddWithValue("@t", DateTime.UtcNow.Ticks); c.ExecuteNonQuery(); }
            tx.Commit();
        }
    }

    public void RemoveFromCollection(long id, IEnumerable<string> paths)
    {
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction(); using var c = _w.CreateCommand(); c.Transaction = tx;
            c.CommandText = "DELETE FROM collection_items WHERE collection_id=@i AND path=@p";
            foreach (var p in paths) { c.Parameters.Clear(); c.Parameters.AddWithValue("@i", id); c.Parameters.AddWithValue("@p", p); c.ExecuteNonQuery(); }
            tx.Commit();
        }
    }

    public List<string> CollectionPaths(long id)
    {
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path FROM collection_items WHERE collection_id=@i ORDER BY path"; cmd.Parameters.AddWithValue("@i", id);
        using var r = cmd.ExecuteReader(); var l = new List<string>(); while (r.Read()) l.Add(r.GetString(0)); return l;
    }

    public List<CollectionRow> CollectionsOf(string path)
    {
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT c.id,c.name,c.kind,0 FROM collections c JOIN collection_items i ON i.collection_id=c.id WHERE i.path=@p ORDER BY c.kind,c.name"; cmd.Parameters.AddWithValue("@p", path);
        using var r = cmd.ExecuteReader(); var l = new List<CollectionRow>();
        while (r.Read()) l.Add(new CollectionRow(r.GetInt64(0), r.GetString(1), r.GetString(2), 0));
        return l;
    }

    /// <summary>
    /// Deletes everything person-related: face boxes found by the detector and every person label with its assignments. Albums are kept.
    /// False when the data was erased but could not be wiped from disk as well (the database is in use, disk full, an old copy cannot be deleted).
    /// </summary>
    public bool ClearPeopleData()
    {
        EnsurePeopleSchema();       // may make the v5-people safety copy, so before anything is deleted
        bool wiped;
        lock (_wLock)               // the erased rows (paths, names, face data) must not linger in free pages or the write-ahead log
            wiped = DeleteAndWipe(() =>
            {
                using (var tx = _w.BeginTransaction())
                {
                    Database.Exec(_w, "DELETE FROM features WHERE kind='photo-faces' OR kind='photo-people'; DELETE FROM collections WHERE kind='person';", tx);
                    tx.Commit();
                }
                ClearAllPeople();
            });
        return _db.DeleteOldCopies() && wiped;       // the old safety and set-aside copies still hold the erased rows
    }

    /// <summary>Removes all stored AI results of the given feature kinds (e.g. when a model is removed).</summary>
    public void ClearFeatureKinds(params string[] kinds)
    {
        lock (_wLock) foreach (var k in kinds) { using var c = _w.CreateCommand(); c.CommandText = "DELETE FROM features WHERE kind=@k"; c.Parameters.AddWithValue("@k", k); c.ExecuteNonQuery(); }
    }

    private void Run(string sql, params (string, object)[] ps)
    {
        lock (_wLock) { using var c = _w.CreateCommand(); c.CommandText = sql; foreach (var (n, v) in ps) c.Parameters.AddWithValue(n, v); c.ExecuteNonQuery(); }
    }
}
