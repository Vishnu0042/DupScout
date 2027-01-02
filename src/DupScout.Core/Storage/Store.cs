using System.Text.Json;
using DupScout.Core.Models;
using Microsoft.Data.Sqlite;

namespace DupScout.Core.Storage;

public sealed record FeatureStamp(int Version, long Size, long MtimeTicks, string? Quick, long ChangeTime);
public enum GroupSort { Reclaimable, MemberCount, Name, MaxSize, Score }

public sealed class GroupQuery
{
    public long ScanId { get; set; }
    public List<GroupKind>? Kinds { get; set; }
    public bool? NeedsReview { get; set; }
    public string? Search { get; set; }                 // substring of any member path
    public GroupSort Sort { get; set; } = GroupSort.Reclaimable;
    public bool Descending { get; set; } = true;
    public int Skip { get; set; }
    public int Take { get; set; } = 500;
}

public sealed record GroupSummary(long Id, GroupKind Kind, FileCategory Category, string Summary, bool NeedsReview,
    long ReclaimableBytes, int MemberCount, long MaxSize, double? BestScore, string Title);

public sealed record ScanRow(long Id, DateTime StartedUtc, DateTime? FinishedUtc, string Status, string Roots,
    long Files, long Bytes, int ExactGroups, int SimilarGroups, long Reclaimable, long Errors);

public sealed record DashboardStats(long TotalFiles, long TotalBytes, int ExactGroups, int SimilarGroups, long ReclaimableBytes,
    ScanRow? LastScan, IReadOnlyDictionary<FileCategory, (long Files, long Bytes)> ByCategory);

/// <summary>All SQL lives here. One serialized write connection + pooled read connections (WAL).</summary>
public sealed partial class Store : IDisposable
{
    private readonly Database _db;
    private readonly SqliteConnection _w;
    private readonly object _wLock = new();

    public Store(Database db) { _db = db; _w = db.Open(); }
    public Database Database => _db;
    public SqliteConnection OpenRead() => _db.Open();
    public void Dispose() => _w.Dispose();

    // ---------- scans ----------
    public long BeginScan(ScanOptions o)
    {
        lock (_wLock)
        {
            using var c = _w.CreateCommand();
            c.CommandText = "INSERT INTO scans(started_utc,status,roots,options) VALUES(@t,'Running',@r,@o); SELECT last_insert_rowid();";
            c.Parameters.AddWithValue("@t", DateTime.UtcNow.Ticks);
            c.Parameters.AddWithValue("@r", string.Join("|", o.Roots));
            c.Parameters.AddWithValue("@o", JsonSerializer.Serialize(o));
            return (long)c.ExecuteScalar()!;
        }
    }

    public void FinishScan(long id, string status, ScanSummary s)
    {
        lock (_wLock)
        {
            using var c = _w.CreateCommand();
            c.CommandText = "UPDATE scans SET finished_utc=@t,status=@st,files_indexed=@f,bytes_indexed=@b,exact_groups=@eg,similar_groups=@sg,reclaimable=@r,errors=@e,report=@rep WHERE id=@id";
            c.Parameters.AddWithValue("@t", DateTime.UtcNow.Ticks); c.Parameters.AddWithValue("@st", status);
            c.Parameters.AddWithValue("@f", s.FilesIndexed); c.Parameters.AddWithValue("@b", s.BytesIndexed);
            c.Parameters.AddWithValue("@eg", s.ExactGroups); c.Parameters.AddWithValue("@sg", s.SimilarGroups);
            c.Parameters.AddWithValue("@r", s.ReclaimableBytes); c.Parameters.AddWithValue("@e", s.Errors);
            c.Parameters.AddWithValue("@rep", s.Report == null ? DBNull.Value : JsonSerializer.Serialize(s.Report));
            c.Parameters.AddWithValue("@id", id);
            c.ExecuteNonQuery();
        }
    }

    public ScanReport? GetScanReport(long scanId)
    {
        using var c = OpenRead();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT report FROM scans WHERE id=@i";
        cmd.Parameters.AddWithValue("@i", scanId);
        return cmd.ExecuteScalar() is string j && j.Length > 0 ? JsonSerializer.Deserialize<ScanReport>(j) : null;
    }

    public List<ScanRow> ListScans()
    {
        using var c = OpenRead();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,started_utc,finished_utc,status,roots,files_indexed,bytes_indexed,exact_groups,similar_groups,reclaimable,errors FROM scans ORDER BY id DESC";
        using var r = cmd.ExecuteReader();
        var list = new List<ScanRow>();
        while (r.Read()) list.Add(ReadScan(r));
        return list;
    }

    private static ScanRow ReadScan(SqliteDataReader r) => new(r.GetInt64(0), new DateTime(r.GetInt64(1), DateTimeKind.Utc),
        r.IsDBNull(2) ? null : new DateTime(r.GetInt64(2), DateTimeKind.Utc), r.GetString(3), r.GetString(4),
        r.GetInt64(5), r.GetInt64(6), r.GetInt32(7), r.GetInt32(8), r.GetInt64(9), r.GetInt64(10));

    public ScanOptions? LoadScanOptions(long scanId)
    {
        using var c = OpenRead();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT options FROM scans WHERE id=@i";
        cmd.Parameters.AddWithValue("@i", scanId);
        return cmd.ExecuteScalar() is string s ? JsonSerializer.Deserialize<ScanOptions>(s) : null;
    }

    public void DeleteScan(long id)
    {
        lock (_wLock) { using var c = _w.CreateCommand(); c.CommandText = "DELETE FROM scans WHERE id=@i"; c.Parameters.AddWithValue("@i", id); c.ExecuteNonQuery(); }
    }

    /// <summary>
    /// Drops the whole index/cache/results, and the older database copies that still hold them. Quarantine journal is kept.
    /// False when the index was cleared but some of the removed data could not be wiped from disk (the database is in use, disk full, a copy cannot be deleted).
    /// </summary>
    public bool ClearIndex()
    {
        bool wiped;
        lock (_wLock) wiped = DeleteAndWipe(() => Database.Exec(_w, "DELETE FROM ref_matches; DELETE FROM ref_searches; DELETE FROM group_members; DELETE FROM groups; DELETE FROM features; DELETE FROM files; DELETE FROM scans;"));
        return _db.DeleteOldCopies() && wiped;
    }

    /// <summary>
    /// Runs a delete so that the removed rows do not stay readable in the file: freed cells are zeroed, the database is rewritten and the write-ahead log is emptied AFTER the rewrite
    /// (VACUUM writes through the log, so a checkpoint before it left the old pages in the main file). Call with the write lock held. False when SQLite could not finish the wipe.
    /// </summary>
    private bool DeleteAndWipe(Action delete)
    {
        var before = Convert.ToInt64(Database.Scalar(_w, "PRAGMA secure_delete") ?? 0L);
        Database.Exec(_w, "PRAGMA secure_delete=ON");
        try
        {
            delete();
            bool rewritten = true;
            try { Database.Exec(_w, "VACUUM"); } catch (SqliteException) { rewritten = false; }
            try { return Convert.ToInt64(Database.Scalar(_w, "PRAGMA wal_checkpoint(TRUNCATE)")) == 0 && rewritten; }      // first column: 1 = another connection kept it from finishing
            catch (SqliteException) { return false; }
        }
        finally { Database.Exec(_w, "PRAGMA secure_delete=" + before); }
    }

    // ---------- files ----------
    private const string UpsertSql = @"
INSERT INTO files(path,size,ext,ctime,mtime,attrs,category,last_scan) VALUES(@p,@s,@e,@c,@m,@a,@cat,@scan)
ON CONFLICT(path) DO UPDATE SET
  quick  = CASE WHEN size=excluded.size AND mtime=excluded.mtime THEN quick  ELSE NULL END,
  sha256 = CASE WHEN size=excluded.size AND mtime=excluded.mtime THEN sha256 ELSE NULL END,
  vol    = CASE WHEN size=excluded.size AND mtime=excluded.mtime THEN vol    ELSE NULL END,
  fidx   = CASE WHEN size=excluded.size AND mtime=excluded.mtime THEN fidx   ELSE NULL END,
  width  = CASE WHEN size=excluded.size AND mtime=excluded.mtime THEN width  ELSE NULL END,
  height = CASE WHEN size=excluded.size AND mtime=excluded.mtime THEN height ELSE NULL END,
  dur_ms = CASE WHEN size=excluded.size AND mtime=excluded.mtime THEN dur_ms ELSE NULL END,
  format = CASE WHEN size=excluded.size AND mtime=excluded.mtime THEN format ELSE NULL END,
  info   = CASE WHEN size=excluded.size AND mtime=excluded.mtime THEN info   ELSE NULL END,
  chg    = CASE WHEN size=excluded.size AND mtime=excluded.mtime THEN chg    ELSE NULL END,
  size=excluded.size, ext=excluded.ext, ctime=excluded.ctime, mtime=excluded.mtime, attrs=excluded.attrs,
  category=excluded.category, last_scan=excluded.last_scan
RETURNING id, quick, sha256, vol, fidx, width, height, dur_ms, format, info, chg";

    /// <summary>Upserts a batch in one transaction; fills Id and any still-valid cached hashes/meta (reset when size or mtime changed).</summary>
    public void UpsertFiles(IReadOnlyList<FileRecord> batch, long scanId, bool touchScan = true)
    {
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using var c = _w.CreateCommand();
            c.Transaction = tx;
            // reference searches (touchScan=false) must not re-label rows as belonging to the latest library scan
            c.CommandText = touchScan ? UpsertSql : UpsertSql.Replace("category=excluded.category, last_scan=excluded.last_scan", "category=excluded.category");
            var p = new SqliteParameter[8];
            string[] names = { "@p", "@s", "@e", "@c", "@m", "@a", "@cat", "@scan" };
            for (int i = 0; i < names.Length; i++) { p[i] = c.CreateParameter(); p[i].ParameterName = names[i]; c.Parameters.Add(p[i]); }
            c.Prepare();
            foreach (var f in batch)
            {
                p[0].Value = f.Path; p[1].Value = f.Size; p[2].Value = f.Extension; p[3].Value = f.CreatedUtc.Ticks;
                p[4].Value = f.ModifiedUtc.Ticks; p[5].Value = (int)f.Attributes; p[6].Value = (int)f.Category; p[7].Value = touchScan ? (object)scanId : DBNull.Value;
                using var r = c.ExecuteReader();
                if (!r.Read()) continue;
                f.Id = r.GetInt64(0);
                f.QuickHash = r.IsDBNull(1) ? null : r.GetString(1);
                f.Sha256 = r.IsDBNull(2) ? null : r.GetString(2);
                f.VolumeSerial = r.IsDBNull(3) ? 0 : (ulong)r.GetInt64(3);
                f.FileIndex = r.IsDBNull(4) ? 0 : (ulong)r.GetInt64(4);
                f.Meta = ReadMeta(r, 5);
                f.ChangeTime = r.IsDBNull(10) ? 0 : r.GetInt64(10);
            }
            tx.Commit();
        }
    }

    private static FileMeta? ReadMeta(SqliteDataReader r, int o)
    {
        int? w = r.IsDBNull(o) ? null : r.GetInt32(o), h = r.IsDBNull(o + 1) ? null : r.GetInt32(o + 1);
        long? d = r.IsDBNull(o + 2) ? null : r.GetInt64(o + 2);
        string? fmt = r.IsDBNull(o + 3) ? null : r.GetString(o + 3), info = r.IsDBNull(o + 4) ? null : r.GetString(o + 4);
        return w == null && h == null && d == null && fmt == null && info == null ? null : new FileMeta(w, h, d, fmt, info);
    }

    /// <summary>Removes index rows under the given roots that were not seen by this scan (deleted/moved files).</summary>
    public int PruneUnseen(long scanId, IEnumerable<string> roots)
    {
        int n = 0;
        lock (_wLock)
        {
            foreach (var root in roots)
            {
                var prefix = root.TrimEnd('\\') + "\\";
                using var c = _w.CreateCommand();
                c.CommandText = "DELETE FROM files WHERE last_scan IS NOT @s AND substr(path,1,@len)=@pre COLLATE NOCASE";
                c.Parameters.AddWithValue("@s", scanId); c.Parameters.AddWithValue("@len", prefix.Length); c.Parameters.AddWithValue("@pre", prefix);
                n += c.ExecuteNonQuery();
            }
        }
        return n;
    }

    public void SaveHashes(IEnumerable<FileRecord> files)
    {
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using var c = _w.CreateCommand();
            c.Transaction = tx;
            c.CommandText = "UPDATE files SET quick=@q, sha256=@h, vol=@v, fidx=@x, chg=@g WHERE id=@id";
            foreach (var f in files)
            {
                c.Parameters.Clear();
                c.Parameters.AddWithValue("@q", (object?)f.QuickHash ?? DBNull.Value);
                c.Parameters.AddWithValue("@h", (object?)f.Sha256 ?? DBNull.Value);
                c.Parameters.AddWithValue("@v", (long)f.VolumeSerial); c.Parameters.AddWithValue("@x", (long)f.FileIndex);
                c.Parameters.AddWithValue("@g", f.ChangeTime != 0 ? f.ChangeTime : DBNull.Value);
                c.Parameters.AddWithValue("@id", f.Id);
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void SaveMeta(long fileId, FileMeta? m)
    {
        lock (_wLock)
        {
            using var c = _w.CreateCommand();
            c.CommandText = "UPDATE files SET width=@w,height=@h,dur_ms=@d,format=@f,info=@i WHERE id=@id";
            c.Parameters.AddWithValue("@w", (object?)m?.Width ?? DBNull.Value); c.Parameters.AddWithValue("@h", (object?)m?.Height ?? DBNull.Value);
            c.Parameters.AddWithValue("@d", (object?)m?.DurationMs ?? DBNull.Value); c.Parameters.AddWithValue("@f", (object?)m?.Format ?? DBNull.Value);
            c.Parameters.AddWithValue("@i", (object?)m?.Info ?? DBNull.Value); c.Parameters.AddWithValue("@id", fileId);
            c.ExecuteNonQuery();
        }
    }

    /// <summary>Saves descriptive metadata for many files in one transaction.</summary>
    public void SaveMetaMany(IReadOnlyList<(long FileId, FileMeta Meta)> rows)
    {
        if (rows.Count == 0) return;
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using var c = _w.CreateCommand(); c.Transaction = tx;
            c.CommandText = "UPDATE files SET width=@w,height=@h,dur_ms=@d,format=@f,info=@i WHERE id=@id";
            foreach (var (id, m) in rows)
            {
                c.Parameters.Clear();
                c.Parameters.AddWithValue("@w", (object?)m.Width ?? DBNull.Value); c.Parameters.AddWithValue("@h", (object?)m.Height ?? DBNull.Value);
                c.Parameters.AddWithValue("@d", (object?)m.DurationMs ?? DBNull.Value); c.Parameters.AddWithValue("@f", (object?)m.Format ?? DBNull.Value);
                c.Parameters.AddWithValue("@i", (object?)m.Info ?? DBNull.Value); c.Parameters.AddWithValue("@id", id);
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    // ---------- features ----------
    public Dictionary<long, FeatureStamp> LoadFeatureStamps(string kind)
    {
        using var c = OpenRead();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT file_id,version,size,mtime,quick,chg FROM features WHERE +kind=@k";
        cmd.Parameters.AddWithValue("@k", kind);
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<long, FeatureStamp>();
        while (r.Read()) d[r.GetInt64(0)] = new FeatureStamp(r.GetInt32(1), r.GetInt64(2), r.GetInt64(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? 0 : r.GetInt64(5));
        return d;
    }

    /// <summary>Records the NTFS change time the analysed content had, so a later edit is noticed even when size and modified time are put back.</summary>
    public void SetFeatureChangeTimes(string kind, IReadOnlyList<(long FileId, long ChangeTime)> rows)
    {
        if (rows.Count == 0) return;
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using var c = _w.CreateCommand();
            c.Transaction = tx;
            c.CommandText = "UPDATE features SET chg=@g WHERE file_id=@f AND kind=@k";
            var g = c.Parameters.Add("@g", SqliteType.Integer); var f = c.Parameters.Add("@f", SqliteType.Integer);
            c.Parameters.AddWithValue("@k", kind);
            foreach (var x in rows) { f.Value = x.FileId; g.Value = x.ChangeTime; c.ExecuteNonQuery(); }
            tx.Commit();
        }
    }

    /// <summary>Drops the remembered comparison results of files whose content changed: size, time and the quick fingerprint can all be unchanged, so their own check would not notice.</summary>
    public void ForgetPairVerdicts(IReadOnlyList<long> fileIds)
    {
        if (fileIds.Count == 0) return;
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using var c = _w.CreateCommand();
            c.Transaction = tx;
            c.CommandText = "DELETE FROM pair_verdicts WHERE a=@f OR b=@f";
            var f = c.Parameters.Add("@f", SqliteType.Integer);
            foreach (var id in fileIds) { f.Value = id; c.ExecuteNonQuery(); }
            tx.Commit();
        }
    }

    public void PutFeatures(IEnumerable<(long FileId, string Kind, int Version, long Size, long MtimeTicks, string? Quick, byte[] Data, FileMeta? Meta)> rows)
    {
        EnsurePeopleSchema();
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            bool people = false;           // face data of the People page changed: an undo offered earlier must not put old decisions back over rewritten faces
            using var c = _w.CreateCommand();
            c.Transaction = tx;
            c.CommandText = "INSERT OR REPLACE INTO features(file_id,kind,version,size,mtime,quick,data) VALUES(@f,@k,@v,@s,@m,@q,@d)";
            using var m = _w.CreateCommand();
            m.Transaction = tx;
            m.CommandText = "UPDATE files SET width=@w,height=@h,dur_ms=@d,format=@f,info=@i WHERE id=@id";
            foreach (var x in rows)
            {
                c.Parameters.Clear();
                c.Parameters.AddWithValue("@f", x.FileId); c.Parameters.AddWithValue("@k", x.Kind); c.Parameters.AddWithValue("@v", x.Version);
                c.Parameters.AddWithValue("@s", x.Size); c.Parameters.AddWithValue("@m", x.MtimeTicks);
                c.Parameters.AddWithValue("@q", (object?)x.Quick ?? DBNull.Value); c.Parameters.AddWithValue("@d", x.Data);
                c.ExecuteNonQuery(); if (x.Kind == "photo-people") people = true;
                if (x.Meta != null)
                {
                    m.Parameters.Clear();
                    m.Parameters.AddWithValue("@w", (object?)x.Meta.Width ?? DBNull.Value); m.Parameters.AddWithValue("@h", (object?)x.Meta.Height ?? DBNull.Value);
                    m.Parameters.AddWithValue("@d", (object?)x.Meta.DurationMs ?? DBNull.Value); m.Parameters.AddWithValue("@f", (object?)x.Meta.Format ?? DBNull.Value);
                    m.Parameters.AddWithValue("@i", (object?)x.Meta.Info ?? DBNull.Value); m.Parameters.AddWithValue("@id", x.FileId);
                    m.ExecuteNonQuery();
                }
            }
            if (people) BumpDecisions(tx);
            tx.Commit();
        }
    }

    /// <summary>Streams feature blobs of one kind for the given files (by id).</summary>
    public Dictionary<long, byte[]> LoadFeatureData(string kind, HashSet<long> fileIds)
    {
        using var c = OpenRead();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT file_id,data FROM features WHERE +kind=@k";
        cmd.Parameters.AddWithValue("@k", kind);
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<long, byte[]>();
        while (r.Read()) { long id = r.GetInt64(0); if (fileIds.Contains(id)) d[id] = (byte[])r[1]; }
        return d;
    }

    /// <summary>Length in bytes of every stored feature blob of one kind (0 = the "tried and failed" marker). Reads only the record headers, not the blobs.</summary>
    public Dictionary<long, int> LoadFeatureLengths(string kind)
    {
        using var c = OpenRead();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT file_id,length(data) FROM features WHERE +kind=@k";
        cmd.Parameters.AddWithValue("@k", kind);
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<long, int>();
        while (r.Read()) d[r.GetInt64(0)] = r.GetInt32(1);
        return d;
    }

    /// <summary>Point reader for the blobs of one kind (primary-key lookups on one read connection). Thread-safe; dispose when the consumer is done.</summary>
    public FeatureBlobReader OpenFeatureBlobReader(string kind) => new(OpenRead(), kind);

    public sealed class FeatureBlobReader : IDisposable
    {
        private readonly SqliteConnection _c; private readonly SqliteCommand _cmd; private readonly SqliteParameter _id; private readonly object _gate = new();
        internal FeatureBlobReader(SqliteConnection c, string kind)
        {
            _c = c; _cmd = c.CreateCommand();
            _cmd.CommandText = "SELECT data FROM features WHERE file_id=@f AND kind=@k";
            _id = _cmd.Parameters.Add("@f", SqliteType.Integer); _cmd.Parameters.AddWithValue("@k", kind);
            _cmd.Prepare();
        }
        /// <summary>The stored blob, or an empty array when the row is gone (the caller then treats the picture as having no features).</summary>
        public byte[] Get(long fileId)
        {
            lock (_gate)
            {
                _id.Value = fileId;
                using var r = _cmd.ExecuteReader();
                return r.Read() ? (byte[])r[0] : Array.Empty<byte>();
            }
        }
        public void Dispose() { lock (_gate) { _cmd.Dispose(); _c.Dispose(); } }
    }

    // ---------- groups ----------
    public void SaveGroups(long scanId, IReadOnlyList<DuplicateGroup> groups)
    {
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using (var del = _w.CreateCommand()) { del.Transaction = tx; del.CommandText = "DELETE FROM groups WHERE scan_id=@s"; del.Parameters.AddWithValue("@s", scanId); del.ExecuteNonQuery(); }
            using var g = _w.CreateCommand();
            g.Transaction = tx;
            g.CommandText = "INSERT INTO groups(scan_id,kind,category,summary,needs_review,reclaimable,member_count,sort_name,max_size,best_score) VALUES(@s,@k,@c,@sum,@nr,@rec,@n,@name,@max,@best); SELECT last_insert_rowid();";
            using var m = _w.CreateCommand();
            m.Transaction = tx;
            m.CommandText = "INSERT OR IGNORE INTO group_members(group_id,file_id,score,relation,method,keeper,reason,size,mtime,sha256) VALUES(@g,@f,@sc,@rel,@me,@kp,@rs,@sz,@mt,@sha)";
            foreach (var grp in groups)
            {
                g.Parameters.Clear();
                var keeper = grp.Members.FirstOrDefault(x => x.IsSuggestedKeeper) ?? grp.Members.FirstOrDefault();
                g.Parameters.AddWithValue("@s", scanId); g.Parameters.AddWithValue("@k", (int)grp.Kind); g.Parameters.AddWithValue("@c", (int)grp.Category);
                g.Parameters.AddWithValue("@sum", grp.Summary); g.Parameters.AddWithValue("@nr", grp.NeedsReview ? 1 : 0);
                g.Parameters.AddWithValue("@rec", grp.ReclaimableBytes); g.Parameters.AddWithValue("@n", grp.Members.Count);
                g.Parameters.AddWithValue("@name", keeper?.File.Name ?? ""); g.Parameters.AddWithValue("@max", grp.Members.Count == 0 ? 0 : grp.Members.Max(x => x.File.Size));
                var best = grp.Members.Where(x => x.Score != null).Select(x => x.Score!.Value).DefaultIfEmpty(double.NaN).Max();
                g.Parameters.AddWithValue("@best", double.IsNaN(best) ? DBNull.Value : best);
                grp.Id = (long)g.ExecuteScalar()!;
                foreach (var mem in grp.Members)
                {
                    m.Parameters.Clear();
                    m.Parameters.AddWithValue("@g", grp.Id); m.Parameters.AddWithValue("@f", mem.File.Id);
                    m.Parameters.AddWithValue("@sz", mem.File.Size); m.Parameters.AddWithValue("@mt", mem.File.ModifiedUtc.Ticks); m.Parameters.AddWithValue("@sha", (object?)mem.File.Sha256 ?? DBNull.Value);
                    m.Parameters.AddWithValue("@sc", (object?)mem.Score ?? DBNull.Value); m.Parameters.AddWithValue("@rel", mem.Relation);
                    m.Parameters.AddWithValue("@me", mem.Method); m.Parameters.AddWithValue("@kp", mem.IsSuggestedKeeper ? 1 : 0);
                    m.Parameters.AddWithValue("@rs", (object?)mem.KeeperReason ?? DBNull.Value);
                    m.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
    }

    private static (string where, List<SqliteParameter> ps) BuildWhere(GroupQuery q)
    {
        var w = new List<string> { "g.scan_id=@scan" };
        var ps = new List<SqliteParameter> { new("@scan", q.ScanId) };
        if (q.Kinds is { Count: > 0 }) w.Add($"g.kind IN ({string.Join(",", q.Kinds.Select(k => (int)k))})");
        if (q.NeedsReview is bool nr) w.Add(nr ? "g.needs_review=1" : "g.needs_review=0");
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            w.Add("EXISTS(SELECT 1 FROM group_members gm JOIN files f ON f.id=gm.file_id WHERE gm.group_id=g.id AND f.path LIKE @search ESCAPE '\\')");
            ps.Add(new SqliteParameter("@search", "%" + q.Search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%"));
        }
        return (string.Join(" AND ", w), ps);
    }

    public List<GroupSummary> QueryGroups(GroupQuery q)
    {
        var (where, ps) = BuildWhere(q);
        string order = q.Sort switch
        {
            GroupSort.MemberCount => "g.member_count", GroupSort.Name => "g.sort_name COLLATE NOCASE", GroupSort.MaxSize => "g.max_size",
            GroupSort.Score => "COALESCE(g.best_score,0)", _ => "g.reclaimable"
        };
        using var c = OpenRead();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT g.id,g.kind,g.category,g.summary,g.needs_review,g.reclaimable,g.member_count,g.max_size,g.best_score,g.sort_name FROM groups g WHERE {where} ORDER BY {order} {(q.Descending ? "DESC" : "ASC")}, g.id LIMIT @take OFFSET @skip";
        foreach (var p in ps) cmd.Parameters.Add(p);
        cmd.Parameters.AddWithValue("@take", q.Take); cmd.Parameters.AddWithValue("@skip", q.Skip);
        using var r = cmd.ExecuteReader();
        var list = new List<GroupSummary>();
        while (r.Read())
            list.Add(new GroupSummary(r.GetInt64(0), (GroupKind)r.GetInt32(1), (FileCategory)r.GetInt32(2), r.GetString(3), r.GetInt32(4) == 1,
                r.GetInt64(5), r.GetInt32(6), r.GetInt64(7), r.IsDBNull(8) ? null : r.GetDouble(8), r.IsDBNull(9) ? "" : r.GetString(9)));
        return list;
    }

    public int CountGroups(GroupQuery q)
    {
        var (where, ps) = BuildWhere(q);
        using var c = OpenRead();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM groups g WHERE {where}";
        foreach (var p in ps) cmd.Parameters.Add(p);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public DuplicateGroup? LoadGroup(long groupId)
    {
        using var c = OpenRead();
        DuplicateGroup? g = null;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id,kind,category,summary,needs_review,reclaimable FROM groups WHERE id=@i";
            cmd.Parameters.AddWithValue("@i", groupId);
            using var r = cmd.ExecuteReader();
            if (r.Read()) g = new DuplicateGroup { Id = r.GetInt64(0), Kind = (GroupKind)r.GetInt32(1), Category = (FileCategory)r.GetInt32(2), Summary = r.GetString(3), NeedsReview = r.GetInt32(4) == 1, ReclaimableBytes = r.GetInt64(5) };
        }
        if (g == null) return null;
        using var mc = c.CreateCommand();
        mc.CommandText = @"SELECT f.id,f.path,f.size,f.ext,f.ctime,f.mtime,f.attrs,f.category,f.vol,f.fidx,f.quick,f.sha256,f.width,f.height,f.dur_ms,f.format,f.info,
                                  gm.score,gm.relation,gm.method,gm.keeper,gm.reason,gm.size,gm.mtime,gm.sha256
                           FROM group_members gm JOIN files f ON f.id=gm.file_id WHERE gm.group_id=@g ORDER BY gm.keeper DESC, f.path";
        mc.Parameters.AddWithValue("@g", groupId);
        using var mr = mc.ExecuteReader();
        while (mr.Read())
        {
            var f = new FileRecord
            {
                Id = mr.GetInt64(0), Path = mr.GetString(1), Size = mr.GetInt64(2), Extension = mr.GetString(3),
                CreatedUtc = new DateTime(mr.IsDBNull(4) ? 0 : mr.GetInt64(4), DateTimeKind.Utc), ModifiedUtc = new DateTime(mr.IsDBNull(5) ? 0 : mr.GetInt64(5), DateTimeKind.Utc),
                Attributes = (FileAttributes)(mr.IsDBNull(6) ? 0 : mr.GetInt32(6)), Category = (FileCategory)mr.GetInt32(7),
                VolumeSerial = mr.IsDBNull(8) ? 0 : (ulong)mr.GetInt64(8), FileIndex = mr.IsDBNull(9) ? 0 : (ulong)mr.GetInt64(9),
                QuickHash = mr.IsDBNull(10) ? null : mr.GetString(10), Sha256 = mr.IsDBNull(11) ? null : mr.GetString(11), Meta = ReadMeta(mr, 12)
            };
            AsSaved(f, mr, 22);
            g.Members.Add(new GroupMember
            {
                File = f, Score = mr.IsDBNull(17) ? null : mr.GetDouble(17), Relation = mr.IsDBNull(18) ? "" : mr.GetString(18),
                Method = mr.IsDBNull(19) ? "" : mr.GetString(19), IsSuggestedKeeper = mr.GetInt32(20) == 1, KeeperReason = mr.IsDBNull(21) ? null : mr.GetString(21)
            });
        }
        return g;
    }

    /// <summary>Puts back what the saved result saw (size, time, SHA-256; a missing SHA-256 stays missing). Rows saved before 5.3.2 have no copy and keep the current values.</summary>
    private static void AsSaved(FileRecord f, SqliteDataReader r, int o)
    {
        if (r.IsDBNull(o)) return;
        f.Size = r.GetInt64(o);
        f.ModifiedUtc = new DateTime(r.IsDBNull(o + 1) ? 0 : r.GetInt64(o + 1), DateTimeKind.Utc);
        f.Sha256 = r.IsDBNull(o + 2) ? null : r.GetString(o + 2);
    }

    // ---------- dashboard ----------
    public DashboardStats GetDashboard()
    {
        using var c = OpenRead();
        ScanRow? last = null;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id,started_utc,finished_utc,status,roots,files_indexed,bytes_indexed,exact_groups,similar_groups,reclaimable,errors FROM scans ORDER BY id DESC LIMIT 1";
            using var r = cmd.ExecuteReader();
            if (r.Read()) last = ReadScan(r);
        }
        var by = new Dictionary<FileCategory, (long, long)>();
        if (last != null)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT category,COUNT(*),COALESCE(SUM(size),0) FROM files WHERE last_scan=@s GROUP BY category";
            cmd.Parameters.AddWithValue("@s", last.Id);
            using var r = cmd.ExecuteReader();
            while (r.Read()) by[(FileCategory)r.GetInt32(0)] = (r.GetInt64(1), r.GetInt64(2));
        }
        return new DashboardStats(last?.Files ?? 0, last?.Bytes ?? 0, last?.ExactGroups ?? 0, last?.SimilarGroups ?? 0, last?.Reclaimable ?? 0, last, by);
    }

    /// <summary>Files whose index row is stale relative to disk is not tracked here; see ScanEngine for validation.</summary>
    public (long id, string path, long size, long mtime)[] SnapshotFiles(long scanId)
    {
        using var c = OpenRead();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,path,size,mtime FROM files WHERE last_scan=@s";
        cmd.Parameters.AddWithValue("@s", scanId);
        using var r = cmd.ExecuteReader();
        var l = new List<(long, string, long, long)>();
        while (r.Read()) l.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3)));
        return l.ToArray();
    }

    /// <summary>Compare two scans by path: added, removed, and changed (size or mtime) files.</summary>
    public (List<string> Added, List<string> Removed, List<string> Changed) CompareScans(long oldScan, long newScan)
    {
        // Rows are upserted in place, so per-scan membership is only reliable for the latest scan;
        // history comparison therefore uses the group tables' member paths.
        using var c = OpenRead();
        List<string> Paths(long s)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT f.path FROM group_members gm JOIN groups g ON g.id=gm.group_id JOIN files f ON f.id=gm.file_id WHERE g.scan_id=@s";
            cmd.Parameters.AddWithValue("@s", s);
            using var r = cmd.ExecuteReader();
            var l = new List<string>();
            while (r.Read()) l.Add(r.GetString(0));
            return l;
        }
        var a = new HashSet<string>(Paths(oldScan), StringComparer.OrdinalIgnoreCase);
        var b = new HashSet<string>(Paths(newScan), StringComparer.OrdinalIgnoreCase);
        return (b.Except(a, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList(), a.Except(b, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList(), new List<string>());
    }
}
