using System.Text.Json;
using DupScout.Core.Models;
using DupScout.Core.Search;
using Microsoft.Data.Sqlite;

namespace DupScout.Core.Storage;

public sealed partial class Store
{
    public long BeginRefSearch(ReferenceSearchOptions o, FileRecord reference, FileCategory category)
    {
        lock (_wLock)
        {
            using var c = _w.CreateCommand();
            c.CommandText = "INSERT INTO ref_searches(created_utc,status,ref_path,ref_size,ref_mtime,ref_sha256,category,roots,options) VALUES(@t,'Running',@p,@s,@m,@h,@c,@r,@o); SELECT last_insert_rowid();";
            c.Parameters.AddWithValue("@t", DateTime.UtcNow.Ticks); c.Parameters.AddWithValue("@p", reference.Path);
            c.Parameters.AddWithValue("@s", reference.Size); c.Parameters.AddWithValue("@m", reference.ModifiedUtc.Ticks); c.Parameters.AddWithValue("@h", (object?)reference.Sha256 ?? DBNull.Value);
            c.Parameters.AddWithValue("@c", (int)category); c.Parameters.AddWithValue("@r", string.Join("|", o.Roots));
            c.Parameters.AddWithValue("@o", JsonSerializer.Serialize(o));
            return (long)c.ExecuteScalar()!;
        }
    }

    public void FinishRefSearch(long id, string status, RefSearchStats stats, IReadOnlyList<string> warnings, IReadOnlyList<RefMatch> matches, string? refSha = null)
    {
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using (var del = _w.CreateCommand())
            {
                del.Transaction = tx; del.CommandText = "DELETE FROM ref_matches WHERE search_id=@i"; del.Parameters.AddWithValue("@i", id); del.ExecuteNonQuery();
            }
            using (var ins = _w.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = "INSERT OR REPLACE INTO ref_matches(search_id,file_id,class,relation,method,score,score_note,status,size,mtime,sha256) VALUES(@s,@f,@c,@r,@m,@sc,@n,@st,@sz,@mt,@sha)";
                foreach (var m in matches.Where(m => m.File.Id > 0))
                {
                    ins.Parameters.Clear();
                    ins.Parameters.AddWithValue("@s", id); ins.Parameters.AddWithValue("@f", m.File.Id); ins.Parameters.AddWithValue("@c", (int)m.Class);
                    ins.Parameters.AddWithValue("@r", m.Relation); ins.Parameters.AddWithValue("@m", m.Method);
                    ins.Parameters.AddWithValue("@sc", (object?)m.Score ?? DBNull.Value); ins.Parameters.AddWithValue("@n", m.ScoreNote); ins.Parameters.AddWithValue("@st", m.Status);
                    ins.Parameters.AddWithValue("@sz", m.File.Size); ins.Parameters.AddWithValue("@mt", m.File.ModifiedUtc.Ticks); ins.Parameters.AddWithValue("@sha", (object?)m.File.Sha256 ?? DBNull.Value);
                    ins.ExecuteNonQuery();
                }
            }
            using var up = _w.CreateCommand();
            up.Transaction = tx;
            up.CommandText = "UPDATE ref_searches SET finished_utc=@t,status=@s,stats=@st,warnings=@w,match_count=@n,ref_sha256=COALESCE(@h,ref_sha256) WHERE id=@i";
            up.Parameters.AddWithValue("@t", DateTime.UtcNow.Ticks); up.Parameters.AddWithValue("@s", status);
            up.Parameters.AddWithValue("@st", JsonSerializer.Serialize(stats)); up.Parameters.AddWithValue("@w", JsonSerializer.Serialize(warnings));
            up.Parameters.AddWithValue("@n", matches.Count); up.Parameters.AddWithValue("@i", id); up.Parameters.AddWithValue("@h", (object?)refSha ?? DBNull.Value);
            up.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public List<RefSearchRow> ListRefSearches()
    {
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,created_utc,ref_path,category,match_count,status,roots FROM ref_searches ORDER BY id DESC LIMIT 200";
        using var r = cmd.ExecuteReader(); var l = new List<RefSearchRow>();
        while (r.Read()) l.Add(new RefSearchRow(r.GetInt64(0), new DateTime(r.GetInt64(1), DateTimeKind.Utc), r.GetString(2), ((FileCategory)r.GetInt32(3)).ToString(), r.GetInt32(4), r.GetString(5), r.GetString(6)));
        return l;
    }

    public ReferenceSearchResult? LoadRefSearch(long id)
    {
        using var c = OpenRead();
        string? path, sha, statsJson, warnJson, status; long size; int cat; long? saved;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT ref_path,ref_size,ref_sha256,category,stats,warnings,status,ref_mtime FROM ref_searches WHERE id=@i";
            cmd.Parameters.AddWithValue("@i", id);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            path = r.GetString(0); size = r.IsDBNull(1) ? 0 : r.GetInt64(1); sha = r.IsDBNull(2) ? null : r.GetString(2); cat = r.GetInt32(3);
            statsJson = r.IsDBNull(4) ? null : r.GetString(4); warnJson = r.IsDBNull(5) ? null : r.GetString(5); status = r.GetString(6);
            saved = r.IsDBNull(7) ? null : r.GetInt64(7);
        }
        var reference = new FileRecord { Path = path, Size = size, Sha256 = sha, Extension = System.IO.Path.GetExtension(path).ToLowerInvariant(), Category = (FileCategory)cat };
        try { var fi = new FileInfo(path); if (fi.Exists) { reference.CreatedUtc = fi.CreationTimeUtc; reference.ModifiedUtc = fi.LastWriteTimeUtc; reference.Attributes = fi.Attributes; } } catch { }
        if (saved is long then) reference.ModifiedUtc = new DateTime(then, DateTimeKind.Utc);     // a reference edited since is then no longer an intact copy
        var matches = new List<RefMatch>();
        using (var mc = c.CreateCommand())
        {
            mc.CommandText = @"SELECT f.id,f.path,f.size,f.ext,f.ctime,f.mtime,f.attrs,f.category,f.vol,f.fidx,f.quick,f.sha256,f.width,f.height,f.dur_ms,f.format,f.info,
                                      m.class,m.relation,m.method,m.score,m.score_note,m.status,m.size,m.mtime,m.sha256
                               FROM ref_matches m JOIN files f ON f.id=m.file_id WHERE m.search_id=@i ORDER BY m.class, COALESCE(m.score,0) DESC, f.path";
            mc.Parameters.AddWithValue("@i", id);
            using var r = mc.ExecuteReader();
            while (r.Read())
            {
                var f = new FileRecord
                {
                    Id = r.GetInt64(0), Path = r.GetString(1), Size = r.GetInt64(2), Extension = r.GetString(3),
                    CreatedUtc = new DateTime(r.IsDBNull(4) ? 0 : r.GetInt64(4), DateTimeKind.Utc), ModifiedUtc = new DateTime(r.IsDBNull(5) ? 0 : r.GetInt64(5), DateTimeKind.Utc),
                    Attributes = (FileAttributes)(r.IsDBNull(6) ? 0 : r.GetInt32(6)), Category = (FileCategory)r.GetInt32(7),
                    VolumeSerial = r.IsDBNull(8) ? 0 : (ulong)r.GetInt64(8), FileIndex = r.IsDBNull(9) ? 0 : (ulong)r.GetInt64(9),
                    QuickHash = r.IsDBNull(10) ? null : r.GetString(10), Sha256 = r.IsDBNull(11) ? null : r.GetString(11), Meta = ReadMeta(r, 12)
                };
                AsSaved(f, r, 23);
                matches.Add(new RefMatch(f, (MatchClass)r.GetInt32(17), r.IsDBNull(18) ? "" : r.GetString(18), r.IsDBNull(19) ? "" : r.GetString(19),
                    r.IsDBNull(20) ? null : r.GetDouble(20), r.IsDBNull(21) ? "" : r.GetString(21), r.IsDBNull(22) ? "" : r.GetString(22)));
            }
        }
        var stats = statsJson != null ? JsonSerializer.Deserialize<RefSearchStats>(statsJson) ?? new RefSearchStats(0, 0, 0, 0, 0, 0, TimeSpan.Zero, 0) : new RefSearchStats(0, 0, 0, 0, 0, 0, TimeSpan.Zero, 0);
        var warnings = warnJson != null ? JsonSerializer.Deserialize<List<string>>(warnJson) ?? new() : new List<string>();
        return new ReferenceSearchResult(id, reference, (FileCategory)cat, matches, stats, status == "Cancelled", warnings);
    }
}
