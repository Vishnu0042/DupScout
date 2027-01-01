using DupScout.Core.Analysis;
using Microsoft.Data.Sqlite;

namespace DupScout.Core.Storage;

/// <summary>
/// Pair-verdict cache (schema v5). Bounded three ways: rows die with either file (ON DELETE CASCADE, which PruneUnseen / ClearIndex trigger),
/// <see cref="Maintain"/> drops rows of other engine numbers and rows whose file changed, and the least recently used rows beyond the cap.
/// Every write batch is its own short transaction (at most <see cref="ChunkRows"/> rows), so the single writer lock is never held for long.
/// </summary>
public sealed partial class Store : IPairVerdictStore
{
    private const int ChunkRows = 10_000;
    private const int PointLookupMax = 50_000;     // up to this many wanted pairs, a small share of a big table is read by key instead of scanning it

    private static bool Same(SqliteDataReader r, int o, FileStamp s) =>
        r.GetInt64(o) == s.Size && r.GetInt64(o + 1) == s.MtimeTicks && (r.IsDBNull(o + 2) ? s.Quick == null : s.Quick != null && r.GetString(o + 2) == s.Quick);

    public Dictionary<(long A, long B), byte[]> Load(string kind, long engine, IReadOnlyDictionary<(long A, long B), (FileStamp A, FileStamp B)> wanted)
    {
        var d = new Dictionary<(long A, long B), byte[]>();
        if (wanted.Count == 0) return d;
        using var c = OpenRead();
        bool byKey = false;
        if (wanted.Count <= PointLookupMax)
        {
            using var n = c.CreateCommand();
            n.CommandText = "SELECT count(*) FROM pair_verdicts WHERE kind=@k AND engine=@e";
            n.Parameters.AddWithValue("@k", kind); n.Parameters.AddWithValue("@e", engine);
            byKey = (long)wanted.Count * 8 < Convert.ToInt64(n.ExecuteScalar());
        }
        using var cmd = c.CreateCommand();
        if (byKey)
        {
            using var tx = c.BeginTransaction();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT a_size,a_mtime,a_quick,b_size,b_mtime,b_quick,payload FROM pair_verdicts WHERE a=@a AND b=@b AND kind=@k AND engine=@e";
            var pa = cmd.Parameters.Add("@a", SqliteType.Integer); var pb = cmd.Parameters.Add("@b", SqliteType.Integer);
            cmd.Parameters.AddWithValue("@k", kind); cmd.Parameters.AddWithValue("@e", engine);
            cmd.Prepare();
            foreach (var (key, st) in wanted)
            {
                pa.Value = key.A; pb.Value = key.B;
                using var r = cmd.ExecuteReader();
                if (r.Read() && Same(r, 0, st.A) && Same(r, 3, st.B)) d[key] = (byte[])r[6];
            }
            return d;
        }
        cmd.CommandText = "SELECT a,b,a_size,a_mtime,a_quick,b_size,b_mtime,b_quick,payload FROM pair_verdicts WHERE kind=@k AND engine=@e";
        cmd.Parameters.AddWithValue("@k", kind); cmd.Parameters.AddWithValue("@e", engine);
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            var key = (rd.GetInt64(0), rd.GetInt64(1));
            if (!wanted.TryGetValue(key, out var st) || !Same(rd, 2, st.A) || !Same(rd, 5, st.B)) continue;   // the payload of unwanted and stale rows is never read
            d[key] = (byte[])rd[8];
        }
        return d;
    }

    public void Put(string kind, long engine, IReadOnlyList<PairVerdictRow> rows)
    {
        long now = DateTime.UtcNow.Ticks;
        for (int from = 0; from < rows.Count; from += ChunkRows)
            lock (_wLock)
            {
                using var tx = _w.BeginTransaction();
                using var c = _w.CreateCommand();
                c.Transaction = tx;
                c.CommandText = @"INSERT OR REPLACE INTO pair_verdicts(kind,a,b,engine,a_size,a_mtime,a_quick,b_size,b_mtime,b_quick,seen,payload)
SELECT @k,@a,@b,@e,@as,@am,@aq,@bs,@bm,@bq,@s,@p WHERE EXISTS(SELECT 1 FROM files WHERE id=@a) AND EXISTS(SELECT 1 FROM files WHERE id=@b)";
                string[] names = { "@k", "@a", "@b", "@e", "@as", "@am", "@aq", "@bs", "@bm", "@bq", "@s", "@p" };
                var p = names.Select(n => { var x = c.CreateParameter(); x.ParameterName = n; c.Parameters.Add(x); return x; }).ToArray();
                c.Prepare();
                for (int i = from; i < Math.Min(rows.Count, from + ChunkRows); i++)
                {
                    var x = rows[i];
                    p[0].Value = kind; p[1].Value = x.A; p[2].Value = x.B; p[3].Value = engine;
                    p[4].Value = x.StampA.Size; p[5].Value = x.StampA.MtimeTicks; p[6].Value = (object?)x.StampA.Quick ?? DBNull.Value;
                    p[7].Value = x.StampB.Size; p[8].Value = x.StampB.MtimeTicks; p[9].Value = (object?)x.StampB.Quick ?? DBNull.Value;
                    p[10].Value = now; p[11].Value = x.Payload;
                    c.ExecuteNonQuery();
                }
                tx.Commit();
            }
    }

    public void Maintain(string kind, long engine, IReadOnlyCollection<(long A, long B)> used, int maxRows)
    {
        long now = DateTime.UtcNow.Ticks, stale = now - TimeSpan.TicksPerDay;
        // 1. reused rows count as recently used, but a row touched within the last day is left alone (a rescan must not rewrite the whole table)
        var usedList = used as IList<(long A, long B)> ?? used.ToList();
        for (int from = 0; from < usedList.Count; from += ChunkRows)
            lock (_wLock)
            {
                using var tx = _w.BeginTransaction();
                using var c = _w.CreateCommand();
                c.Transaction = tx;
                c.CommandText = "UPDATE pair_verdicts SET seen=@s WHERE kind=@k AND a=@a AND b=@b AND seen<@old";
                c.Parameters.AddWithValue("@s", now); c.Parameters.AddWithValue("@k", kind); c.Parameters.AddWithValue("@old", stale);
                var a = c.Parameters.Add("@a", SqliteType.Integer); var b = c.Parameters.Add("@b", SqliteType.Integer);
                c.Prepare();
                for (int i = from; i < Math.Min(usedList.Count, from + ChunkRows); i++) { a.Value = usedList[i].A; b.Value = usedList[i].B; c.ExecuteNonQuery(); }
                tx.Commit();
            }

        // 2. other engine numbers and rows whose file changed (found on a read connection, removed in chunks)
        var doomed = new List<(long, long)>();
        using (var rc = OpenRead())
        using (var q = rc.CreateCommand())
        {
            q.CommandText = @"SELECT a,b FROM pair_verdicts p WHERE kind=@k AND (engine<>@e
  OR EXISTS(SELECT 1 FROM files f WHERE f.id=p.a AND (f.size<>p.a_size OR f.mtime<>p.a_mtime OR (f.quick IS NOT NULL AND p.a_quick IS NOT f.quick)))
  OR EXISTS(SELECT 1 FROM files f WHERE f.id=p.b AND (f.size<>p.b_size OR f.mtime<>p.b_mtime OR (f.quick IS NOT NULL AND p.b_quick IS NOT f.quick))))";
            q.Parameters.AddWithValue("@k", kind); q.Parameters.AddWithValue("@e", engine);
            using var r = q.ExecuteReader();
            while (r.Read()) doomed.Add((r.GetInt64(0), r.GetInt64(1)));
        }
        DeleteKeys(kind, doomed);

        // 3. cap: least recently used first
        using (var rc = OpenRead())
        using (var q = rc.CreateCommand())
        {
            q.CommandText = "SELECT count(*) FROM pair_verdicts WHERE kind=@k"; q.Parameters.AddWithValue("@k", kind);
            long n = Convert.ToInt64(q.ExecuteScalar());
            if (n <= maxRows) return;
            q.Parameters.Clear();
            q.CommandText = "SELECT a,b FROM pair_verdicts WHERE kind=@k ORDER BY seen ASC LIMIT @n";
            q.Parameters.AddWithValue("@k", kind); q.Parameters.AddWithValue("@n", n - maxRows);
            var oldest = new List<(long, long)>();
            using (var r = q.ExecuteReader()) while (r.Read()) oldest.Add((r.GetInt64(0), r.GetInt64(1)));
            DeleteKeys(kind, oldest);
        }
    }

    private void DeleteKeys(string kind, List<(long A, long B)> keys)
    {
        for (int from = 0; from < keys.Count; from += ChunkRows)
            lock (_wLock)
            {
                using var tx = _w.BeginTransaction();
                using var c = _w.CreateCommand();
                c.Transaction = tx;
                c.CommandText = "DELETE FROM pair_verdicts WHERE kind=@k AND a=@a AND b=@b";
                c.Parameters.AddWithValue("@k", kind);
                var a = c.Parameters.Add("@a", SqliteType.Integer); var b = c.Parameters.Add("@b", SqliteType.Integer);
                c.Prepare();
                for (int i = from; i < Math.Min(keys.Count, from + ChunkRows); i++) { a.Value = keys[i].A; b.Value = keys[i].B; c.ExecuteNonQuery(); }
                tx.Commit();
            }
    }

    /// <summary>Number of cached verdicts of a kind (diagnostics, tests).</summary>
    public long CountPairVerdicts(string kind)
    {
        using var c = OpenRead();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM pair_verdicts WHERE kind=@k"; cmd.Parameters.AddWithValue("@k", kind);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
