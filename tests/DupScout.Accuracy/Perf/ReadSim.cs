using DupScout.Core.Analysis.Images;
using Microsoft.Data.Sqlite;

namespace DupScout.Accuracy;

/// <summary>
/// readsim --db FILE [--threads N]
/// Replays the picture-verification step of a finished cold scan from its stored pair verdicts (pair order, which pairs needed the pixel check and which the
/// geometric check) and counts how many times pictures would be read from disk under the current caches (a 3,000-entry thumbnail map cleared when full, and a
/// 24-entry LRU of ORB feature sets per worker thread) and under alternatives. A simulation of reads, not a measurement of time.
/// </summary>
public static class ReadSim
{
    public static int Run(string[] a)
    {
        var dbPath = Cli.Opt(a, "--db") ?? throw new ArgumentException("--db");
        int threads = int.Parse(Cli.Opt(a, "--threads") ?? Math.Max(1, Environment.ProcessorCount - 1).ToString());
        using var c = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"); c.Open();
        var size = new Dictionary<long, long>(); var px = new Dictionary<long, long>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, size, width, height FROM files";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                size[r.GetInt64(0)] = r.GetInt64(1);
                if (!r.IsDBNull(2) && !r.IsDBNull(3)) { double w = r.GetInt64(2), h = r.GetInt64(3), k = Math.Min(1.0, 640.0 / Math.Max(w, h)); px[r.GetInt64(0)] = (long)(w * k) * (long)(h * k); }
            }
        }
        var pairs = new List<(long A, long B, bool Pixel, bool Geo)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT a, b, payload FROM pair_verdicts WHERE kind='image' ORDER BY a, b";
            using var r = cmd.ExecuteReader();
            while (r.Read()) { var v = ImageVerdict.Parse((byte[])r[2]); if (v != null) pairs.Add((r.GetInt64(0), r.GetInt64(1), v.Kind < 3, v.Geo != null || v.GeoUnavailable)); }
        }
        var files = pairs.SelectMany(p => new[] { p.A, p.B }).Distinct().ToList();
        long uniqueBytes = files.Sum(f => size.GetValueOrDefault(f));
        Console.WriteLine($"pairs {pairs.Count:N0} (pixel check {pairs.Count(p => p.Pixel):N0}, geometric check {pairs.Count(p => p.Geo):N0}); pictures involved {files.Count:N0}, {uniqueBytes / 1048576.0:N0} MB; threads {threads}");
        void Report(string name, (long Reads, long Bytes) x) =>
            Console.WriteLine($"| {name} | {x.Reads:N0} | {x.Reads / (double)Math.Max(1, files.Count):F2} | {x.Bytes / 1048576.0:N0} | {x.Bytes / (double)Math.Max(1, uniqueBytes):F2} |");
        Console.WriteLine("| policy | picture reads | reads per picture | MB read | x the pictures' bytes |\n|---|---|---|---|---|");
        Report("current (thumb map 3,000 cleared when full; 24 ORB sets per thread)", Simulate(pairs, size, px, threads, 3000, false, 24, 0));
        Report("thumb map as LRU 3,000", Simulate(pairs, size, px, threads, 3000, true, 24, 0));
        foreach (int mb in new[] { 128, 256, 512, 1024 })
            Report($"+ shared cache of decoded 640-px pictures, {mb} MB", Simulate(pairs, size, px, threads, 3000, true, 24, (long)mb << 20));
        Report("lower bound: every picture read once per step", (files.Count * 2L, uniqueBytes * 2));
        return 0;
    }

    /// <summary>Workers take chunks of 16 pairs in turn (Partitioner.Create(0, n, 16) with dynamic assignment approximated as round-robin).</summary>
    static (long Reads, long Bytes) Simulate(List<(long A, long B, bool Pixel, bool Geo)> pairs, Dictionary<long, long> size, Dictionary<long, long> px, int threads, int thumbCap, bool thumbLru, int featCap, long sharedBudget)
    {
        long reads = 0, bytes = 0;
        void Read(long f) { reads++; bytes += size.GetValueOrDefault(f); }
        var thumbs = new Lru(thumbCap); var thumbSet = new HashSet<long>();
        var feat = Enumerable.Range(0, threads).Select(_ => new Lru(featCap)).ToArray();
        var shared = new ByteLru(sharedBudget);
        for (int chunk = 0; chunk * 16 < pairs.Count; chunk++)
        {
            var fc = feat[chunk % threads];
            for (int i = chunk * 16; i < Math.Min(pairs.Count, chunk * 16 + 16); i++)
            {
                var p = pairs[i];
                if (p.Pixel)
                    foreach (var f in new[] { p.A, p.B })
                    {
                        if (thumbLru) { if (!thumbs.Touch(f)) Read(f); }
                        else { if (!thumbSet.Contains(f)) { Read(f); if (thumbSet.Count >= thumbCap) thumbSet.Clear(); thumbSet.Add(f); } }
                    }
                if (p.Geo)
                    foreach (var f in new[] { p.A, p.B })
                        if (!fc.Touch(f)) { if (sharedBudget == 0 || !shared.Touch(f, px.GetValueOrDefault(f, 640 * 480))) Read(f); }
            }
        }
        return (reads, bytes);
    }

    sealed class Lru(int cap)
    {
        readonly LinkedList<long> _l = new(); readonly Dictionary<long, LinkedListNode<long>> _m = new();
        public bool Touch(long k)
        {
            if (_m.TryGetValue(k, out var n)) { _l.Remove(n); _l.AddFirst(n); return true; }
            _m[k] = _l.AddFirst(k); if (_m.Count > cap) { _m.Remove(_l.Last!.Value); _l.RemoveLast(); }
            return false;
        }
    }

    sealed class ByteLru(long budget)
    {
        readonly LinkedList<(long K, long B)> _l = new(); readonly Dictionary<long, LinkedListNode<(long K, long B)>> _m = new(); long _used;
        public bool Touch(long k, long b)
        {
            if (_m.TryGetValue(k, out var n)) { _l.Remove(n); _l.AddFirst(n); return true; }
            _m[k] = _l.AddFirst((k, b)); _used += b;
            while (_used > budget && _l.Last != null) { var x = _l.Last.Value; _used -= x.B; _m.Remove(x.K); _l.RemoveLast(); }
            return false;
        }
    }
}
