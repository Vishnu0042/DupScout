using System.Diagnostics;
using System.Text;
using DupScout.Core;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;
using Microsoft.Data.Sqlite;

namespace DupScout.Accuracy;

/// <summary>
/// Memory and database diagnostics for the scan (5.1.1 large-library validation):
///   --phases memprofile  : the real scan with forced-GC snapshots of the LIVE managed set at every step change and every 10 % of verification
///                          (live = what a full blocking collection keeps; the peak numbers of the normal meter include garbage and GC slack);
///   --phases memstruct   : per-structure accounting from an existing scratch database (feature blobs, parsed features, Hamming indexes, ORB LSH tables, per-thread scratch);
///   --phases dbstat      : table / index sizes of a scratch database (SQLite dbstat), plus bytes per row.
/// </summary>
public static partial class ScaleBench
{
    static Action<ScanProgress>? SnapHook;

    sealed class Snapper
    {
        readonly Stopwatch _sw = Stopwatch.StartNew(); string _lastTitle = "x"; double _nextFrac = 0.1; long _busy; double _lastAt = -1000; readonly Process _p = Process.GetCurrentProcess();
        public readonly List<string> Lines = new();
        public void Hook(ScanProgress p)
        {
            bool verifying = p.PhaseTitle.StartsWith("Verifying");
            bool want = p.PhaseTitle != _lastTitle || (verifying && p.PhaseFraction >= _nextFrac) || _sw.Elapsed.TotalSeconds - _lastAt > 120;
            if (!want || Interlocked.Exchange(ref _busy, 1) == 1) return;
            try
            {
                if (p.PhaseTitle != _lastTitle) _nextFrac = 0.1;
                if (verifying && p.PhaseFraction >= _nextFrac) _nextFrac = Math.Floor(p.PhaseFraction * 10) / 10 + 0.1;
                _lastTitle = p.PhaseTitle; _lastAt = _sw.Elapsed.TotalSeconds;
                long before = GC.GetTotalMemory(false);
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long live = GC.GetTotalMemory(true);
                var gi = GC.GetGCMemoryInfo(); long loh = gi.GenerationInfo.Length > 3 ? gi.GenerationInfo[3].SizeAfterBytes : -1;
                _p.Refresh();
                var line = $"SNAP t={_sw.Elapsed.TotalSeconds,7:0.0}s  {p.PhaseTitle,-30} {p.PhaseFraction * 100,5:0}%  live managed {live >> 20,5} MB (LOH {loh >> 20} MB)  heap before collect {before >> 20,5} MB  committed {gi.TotalCommittedBytes >> 20} MB  WS {_p.WorkingSet64 >> 20} MB  private {_p.PrivateMemorySize64 >> 20} MB  free RAM {FreeRamMb():0} MB";
                Lines.Add(line); Console.WriteLine(line);
            }
            finally { Volatile.Write(ref _busy, 0); }
        }
    }

    static void MemProfile(AppServices svc, string folder, PerformanceSettings perf, string dbPath)
    {
        var sn = new Snapper(); SnapHook = sn.Hook;
        try { Scan(svc, folder, perf, dbPath, "scan (cold, memprofile)"); }
        finally { SnapHook = null; }
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        Console.WriteLine($"SNAP end of scan, live managed {GC.GetTotalMemory(true) >> 20} MB");
    }

    // ---------------- per-structure accounting ----------------
    static long Live() { GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers(); GC.Collect(2, GCCollectionMode.Forced, true, true); return GC.GetTotalMemory(true); }

    static void MemStruct(AppServices svc, string folder)
    {
        var roots = new[] { folder }; var geoSettings = new SimilaritySettings();
        long b0 = Live(); var sw = Stopwatch.StartNew();
        var files = svc.Store.ListImages(roots); long b1 = Live();
        var ids = files.Select(f => f.Id).ToHashSet(); long b2 = Live();
        var data = svc.Store.LoadFeatureData("image", ids); long b3 = Live(); long blobBytes = data.Values.Sum(v => (long)v.Length);
        int n0 = data.Count;
        var items = files.Where(f => data.ContainsKey(f.Id)).OrderBy(f => f.Id).Select(f => new FeatureItem(f.Id, f, data[f.Id])).ToList(); long b4 = Live();
        var feats = new List<ImageFeatures>(items.Count); var recs = new List<FeatureItem>(items.Count);
        foreach (var it in items) { var f = ImageFeatures.Parse(it.Data); if (f == null || f.Flat) continue; feats.Add(f); recs.Add(it); }
        long b5 = Live(); int n = feats.Count; long orbBytes = feats.Sum(f => (long)f.Orb.Length), flipBytes = feats.Sum(f => (long)f.OrbFlip.Length);
        int Rw = Math.Max(geoSettings.ImageMaxHamming, 16); int Rcw = Math.Max(Math.Min(geoSettings.ImageMaxHamming + 2, 32), 14);
        var index = new HammingIndex(feats.Select(f => f.P[0]).ToArray(), Rw); long b6 = Live();
        var wh = new List<ulong>(); var ow = new List<int>(); var sl = new List<int>();
        for (int i = 0; i < n; i++) for (int w = 0; w < ImageFeatures.WindowCount; w++) if (feats[i].WindowValid(w)) { wh.Add(feats[i].WinP[w]); ow.Add(i); sl.Add(w); }
        var wOwner = ow.ToArray(); var wSlot = sl.ToArray(); var wharr = wh.ToArray(); wh = null; ow = null; sl = null;
        var widx = new HammingIndex(wharr, Rcw); long b7 = Live();
        var lsh = new OrbLsh(feats.Select(f => f.OrbCount >= 12 ? f.Orb : null).ToArray()); long b8 = Live();
        int thr = Math.Max(1, Environment.ProcessorCount - 1);
        var scratch = Enumerable.Range(0, thr).Select(_ => new OrbLsh.Scratch(n)).ToArray(); long b9 = Live();
        data = null; items = null; ids = null; long b10 = Live();    // raw blobs and ids dropped: what a "free the raw blobs after parsing" change would keep
        double mb(long x) => x / 1048576.0; double kbp(long x) => x / 1024.0 / Math.Max(1, n);
        Console.WriteLine($"MEMSTRUCT images in index {files.Count}, with features {n0}, non-flat {n}; baseline managed {mb(b0):0.0} MB");
        void L(string what, long delta, string note = "") => Console.WriteLine($"MEMSTRUCT {what,-52} {mb(delta),9:0.0} MB  {kbp(delta),7:0.00} KB/picture {note}");
        L("file records (ListImages)", b1 - b0, $"({files.Count} records)");
        L("id HashSet", b2 - b1);
        L("raw feature blobs Dictionary<long,byte[]>", b3 - b2, $"(blob payload {mb(blobBytes):0.0} MB = {blobBytes / 1024.0 / Math.Max(1, n0):0.00} KB each; ORB {orbBytes / 1024.0 / n:0.00} KB + flip {flipBytes / 1024.0 / n:0.00} KB per parsed picture)");
        L("FeatureItem list", b4 - b3);
        L("parsed ImageFeatures objects", b5 - b4, $"(P/D/WinP/WinD/Color/Orb/OrbFlip arrays)");
        L($"HammingIndex over pHash (radius {Rw})", b6 - b5);
        L($"window array + owner/slot + HammingIndex ({wharr.Length} windows, radius {Rcw})", b7 - b6, $"(= {wharr.Length / (double)n:0.0} windows/picture)");
        L("OrbLsh (16 tables x 2^20 buckets + keys/imgs)", b8 - b7, $"(fixed part 16 x 4 MB = 64 MB)");
        L($"per-thread Scratch x {thr}", b9 - b8);
        L("after dropping raw blobs + items + ids (saving)", b10 - b9);
        long total = b9 - b0; L("TOTAL live before candidates", total);
        L("variable part (without the fixed 64 MB of the LSH bucket tables)", total - 64L * 1048576);
        Console.WriteLine($"MEMSTRUCT elapsed {sw.Elapsed.TotalSeconds:0.0}s; sizeof(Cand) = 48 B (2 x long + 7 x int); candidate list: List<Cand> + sorted list + `uniq` + `ver` ((Verification?, bool) = 56 B) + `geoRes` (8 B ref + GeoResult object) per pair");
        GC.KeepAlive(index); GC.KeepAlive(widx); GC.KeepAlive(lsh); GC.KeepAlive(scratch); GC.KeepAlive(feats); GC.KeepAlive(recs); GC.KeepAlive(files); GC.KeepAlive(wOwner); GC.KeepAlive(wSlot);
    }

    // ---------------- database size ----------------
    // This SQLite build has no dbstat virtual table: the b-trees are walked page by page (file format 3: interior / leaf pages, overflow chains), after a full WAL checkpoint.
    sealed record TreeSize(string Name, string Kind, long Pages, long Leaf, long Interior, long Overflow, long Cells, long Payload);

    static List<TreeSize> WalkTrees(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        var roots = new List<(string Type, string Name, int Root)>();
        using (var c = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            c.Open();
            using (var k = c.CreateCommand()) { k.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)"; k.ExecuteNonQuery(); }
            using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT type,name,rootpage FROM sqlite_master WHERE rootpage>0";
            using var r = cmd.ExecuteReader(); while (r.Read()) roots.Add((r.GetString(0), r.GetString(1), r.GetInt32(2)));
        }
        using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var head = new byte[100]; fs.ReadExactly(head, 0, 100);
        int U = (head[16] << 8) | head[17]; if (U == 1) U = 65536;
        var buf = new byte[U];
        void Read(int pg) { fs.Seek((long)(pg - 1) * U, SeekOrigin.Begin); fs.ReadExactly(buf, 0, U); }
        int B16(int o) => (buf[o] << 8) | buf[o + 1];
        int B32(int o) => (buf[o] << 24) | (buf[o + 1] << 16) | (buf[o + 2] << 8) | buf[o + 3];
        long Var(ref int o) { long v = 0; for (int i = 0; i < 9; i++) { byte b = buf[o++]; if (i == 8) { v = (v << 8) | b; break; } v = (v << 7) | (uint)(b & 0x7f); if ((b & 0x80) == 0) break; } return v; }
        var result = new List<TreeSize>();
        foreach (var (type, name, root) in roots)
        {
            long leaf = 0, interior = 0, ovf = 0, cells = 0, payload = 0; var st = new Stack<int>(); st.Push(root);
            while (st.Count > 0)
            {
                int pg = st.Pop(); Read(pg); int h = pg == 1 ? 100 : 0; int t = buf[h]; int n = B16(h + 3);
                bool isIndex = t is 2 or 10; bool isInterior = t is 2 or 5;
                if (isInterior) { interior++; st.Push(B32(h + 8)); } else leaf++;
                int ptr0 = h + (isInterior ? 12 : 8);
                var chainStarts = new List<(long Remaining, int First)>();
                for (int ci = 0; ci < n; ci++)
                {
                    int o = B16(ptr0 + 2 * ci);
                    if (isInterior) { st.Push(B32(o)); o += 4; if (t == 5) continue; }   // table interior cells carry no payload
                    long pl; if (t == 13) { pl = Var(ref o); Var(ref o); } else pl = Var(ref o);
                    if (!isInterior) { cells++; payload += pl; }
                    long X = t == 13 ? U - 35 : ((long)(U - 12) * 64 / 255) - 23, M = ((long)(U - 12) * 32 / 255) - 23, local;
                    if (pl <= X) local = pl; else { long K = M + ((pl - M) % (U - 4)); local = K <= X ? K : M; chainStarts.Add((pl - local, B32(o + (int)local))); }
                }
                foreach (var (rem, first) in chainStarts)
                {
                    long left = rem; int cur = first; var save = (byte[])buf.Clone();
                    while (left > 0 && cur != 0) { ovf++; Read(cur); cur = B32(0); left -= U - 4; }
                    Array.Copy(save, buf, U);
                }
            }
            result.Add(new TreeSize(name, type, leaf + interior + ovf, leaf, interior, ovf, cells, payload));
        }
        return result;
    }

    static void DbStat(string dbPath)
    {
        using (var c0 = new SqliteConnection($"Data Source={dbPath};Pooling=False")) { c0.Open(); using var k = c0.CreateCommand(); k.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)"; k.ExecuteNonQuery(); }
        using var c = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        c.Open();
        long Scalar(string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); }
        long pageSize = Scalar("PRAGMA page_size"), pages = Scalar("PRAGMA page_count"), free = Scalar("PRAGMA freelist_count");
        Console.WriteLine($"DBSTAT file {new FileInfo(dbPath).Length / 1048576.0:0.0} MB, page size {pageSize}, pages {pages}, free pages {free} ({free * pageSize / 1048576.0:0.0} MB)");
        long counted = 0;
        foreach (var t in WalkTrees(dbPath).OrderByDescending(t => t.Pages))
        {
            counted += t.Pages;
            Console.WriteLine($"DBSTAT {t.Name,-34} {t.Kind,-6} {t.Pages * pageSize / 1048576.0,8:0.0} MB  pages {t.Pages,7} (leaf {t.Leaf}, interior {t.Interior}, overflow {t.Overflow})  rows {t.Cells,8}  payload {t.Payload / 1048576.0,8:0.0} MB  = {(t.Cells > 0 ? t.Pages * pageSize / (double)t.Cells : 0),7:0} B/row on disk, {(t.Cells > 0 ? t.Payload / (double)t.Cells : 0),7:0} B payload/row");
        }
        Console.WriteLine($"DBSTAT pages accounted for in b-trees {counted} of {pages} (+{free} free, + header page and pointer-map pages)");
        foreach (var kind in new[] { "image", "photo-faces", "photo-people" })
        {
            try { long k = Scalar($"SELECT count(*) FROM features WHERE kind='{kind}'"); if (k == 0) continue; long bytes = Scalar($"SELECT SUM(length(data)) FROM features WHERE kind='{kind}'"); Console.WriteLine($"DBSTAT features kind {kind}: {k} rows, {bytes / 1048576.0:0.0} MB blob payload, {bytes / (double)k:0} B per row"); } catch { }
        }
        try { long k = Scalar("SELECT count(*) FROM pair_verdicts"); if (k > 0) { long pay = Scalar("SELECT SUM(length(payload)) FROM pair_verdicts"); long qk = Scalar("SELECT SUM(COALESCE(length(a_quick),0)+COALESCE(length(b_quick),0)) FROM pair_verdicts"); Console.WriteLine($"DBSTAT pair_verdicts: {k} rows, payload {pay / (double)k:0.0} B, quick strings {qk / (double)k:0.0} B per row"); } } catch (Exception ex) { Console.WriteLine("DBSTAT pair_verdicts: " + ex.Message); }
        // compressibility of the image feature blobs (would Deflate / Brotli of the blob be worth a format change?): sample of 2,000 rows
        try
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT data FROM features WHERE kind='image' AND length(data)>0 ORDER BY file_id LIMIT 2000"; using var r = cmd.ExecuteReader();
            long raw = 0, def = 0, bro = 0; int n = 0;
            while (r.Read())
            {
                var d = (byte[])r[0]; raw += d.Length; n++;
                using (var ms = new MemoryStream()) { using (var z = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, true)) z.Write(d); def += ms.Length; }
                using (var ms = new MemoryStream()) { using (var z = new System.IO.Compression.BrotliStream(ms, System.IO.Compression.CompressionLevel.Optimal, true)) z.Write(d); bro += ms.Length; }
            }
            if (n > 0) Console.WriteLine($"DBSTAT image feature blob compressibility ({n} rows): raw {raw / n} B, Deflate {def / n} B ({100.0 * def / raw:0.0} %), Brotli {bro / n} B ({100.0 * bro / raw:0.0} %)");
        }
        catch (Exception ex) { Console.WriteLine("DBSTAT compressibility: " + ex.Message); }
    }

    // ---------------- page size experiment ----------------
    /// <summary>
    /// --phases repage: copies the scratch database for every page size (VACUUM after PRAGMA page_size, journal mode DELETE), and times what the scan does with it:
    /// size per table, sequential read of all image blobs, 8,000 point reads, the verdict-table scan, and an insert of 5,000 blobs (write cost).
    /// </summary>
    static void RePage(string dbPath, string scratchDir)
    {
        Directory.CreateDirectory(scratchDir);
        using (var c0 = new SqliteConnection($"Data Source={dbPath};Pooling=False")) { c0.Open(); using var k = c0.CreateCommand(); k.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)"; k.ExecuteNonQuery(); }
        foreach (int ps in new[] { 512, 1024, 2048, 4096, 8192 })
        {
            string copy = Path.Combine(scratchDir, $"repage-{ps}.db"); foreach (var f in new[] { copy, copy + "-wal", copy + "-shm" }) if (File.Exists(f)) File.Delete(f);
            File.Copy(dbPath, copy);
            var sw = Stopwatch.StartNew();
            using (var c = new SqliteConnection($"Data Source={copy};Pooling=False"))
            {
                c.Open();
                void X(string sql) { using var k = c.CreateCommand(); k.CommandText = sql; k.CommandTimeout = 600; k.ExecuteNonQuery(); }
                X("PRAGMA journal_mode=DELETE"); X($"PRAGMA page_size={ps}"); X("VACUUM"); X("PRAGMA journal_mode=WAL");
            }
            double vac = sw.Elapsed.TotalSeconds;
            SqliteConnection.ClearAllPools();
            long size = new FileInfo(copy).Length;
            using var cn = new SqliteConnection($"Data Source={copy};Pooling=False"); cn.Open();
            object? Q(string sql) { using var k = cn.CreateCommand(); k.CommandText = sql; return k.ExecuteScalar(); }
            long actualPs = Convert.ToInt64(Q("PRAGMA page_size"));
            var trees = WalkTrees(copy);
            long feat = trees.First(t => t.Name == "features").Pages * actualPs, ver = trees.Where(t => t.Name.StartsWith("pair_verdicts")).Sum(t => t.Pages) * actualPs;
            sw.Restart(); long n = 0, bytes = 0;
            using (var k = cn.CreateCommand()) { k.CommandText = "SELECT file_id,data FROM features WHERE +kind='image'"; using var r = k.ExecuteReader(); while (r.Read()) { n++; bytes += ((byte[])r[1]).Length; } }
            double seq = sw.Elapsed.TotalMilliseconds;
            var ids = new List<long>(); using (var k = cn.CreateCommand()) { k.CommandText = "SELECT file_id FROM features WHERE kind='image'"; using var r = k.ExecuteReader(); while (r.Read()) ids.Add(r.GetInt64(0)); }
            var rnd = new Random(3); sw.Restart(); long got = 0;
            using (var k = cn.CreateCommand()) { k.CommandText = "SELECT data FROM features WHERE file_id=@f AND kind='image'"; var p = k.Parameters.Add("@f", SqliteType.Integer); for (int i = 0; i < 8000 && ids.Count > 0; i++) { p.Value = ids[rnd.Next(ids.Count)]; using var r = k.ExecuteReader(); if (r.Read()) got += ((byte[])r[0]).Length; } }
            double pt = sw.Elapsed.TotalMilliseconds;
            sw.Restart(); long vrows = 0;
            using (var k = cn.CreateCommand()) { k.CommandText = "SELECT a,b,a_size,a_mtime,a_quick,b_size,b_mtime,b_quick,payload FROM pair_verdicts"; using var r = k.ExecuteReader(); while (r.Read()) { vrows++; _ = (byte[])r[8]; } }
            double vs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            using (var tx = cn.BeginTransaction()) using (var k = cn.CreateCommand())
            {
                k.Transaction = tx; k.CommandText = "CREATE TABLE IF NOT EXISTS feat_probe(file_id INTEGER NOT NULL, kind TEXT NOT NULL, version INTEGER, size INTEGER, mtime INTEGER, quick TEXT, data BLOB NOT NULL, PRIMARY KEY(file_id, kind)) WITHOUT ROWID"; k.ExecuteNonQuery();
                k.CommandText = "INSERT OR REPLACE INTO feat_probe VALUES(@f,'image',3,1,1,'q',@d)"; var pf = k.Parameters.Add("@f", SqliteType.Integer); var pd = k.Parameters.Add("@d", SqliteType.Blob); var blob = new byte[5555]; rnd.NextBytes(blob);
                for (int i = 0; i < 5000; i++) { pf.Value = (long)i; pd.Value = blob; k.ExecuteNonQuery(); }
                tx.Commit();
            }
            double ins = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine($"REPAGE page {ps,5}: file {size / 1048576.0,7:0.0} MB (features {feat / 1048576.0:0.0} MB = {feat / (double)Math.Max(1, trees.First(t => t.Name == "features").Cells):0} B/row, verdicts+index {ver / 1048576.0:0.0} MB); VACUUM {vac:0.0}s; read {n} blobs ({bytes / 1048576.0:0} MB) {seq:0} ms; 8,000 point reads {pt:0} ms; verdict scan {vrows} rows {vs:0} ms; insert 5,000 x 5.5 KB blobs {ins:0} ms");
        }
    }
}
