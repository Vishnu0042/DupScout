using System.Text.Json;
using DupScout.Core;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.Accuracy;

/// <summary>
/// Library-scan judgement on a Photo3 split (see <see cref="Photo3Gen"/>): production ScanEngine over the folder, groups judged against the manifest.
/// --split tune|test  --no-geo (ablation: pixel verifier only)  --no-verify  --max-hamming N  --embeddings (use installed models)
/// Calibrate on tune, report on test; never the other way round.
/// </summary>
public static class Photo3EvalCommand
{
    public static int Run(string[] a)
    {
        var root = Cli.Root(a); string split = Cli.Opt(a, "--split") ?? "test";
        var dir = Path.Combine(root.Root, "photo3" + (Cli.Opt(a, "--suffix") ?? ""), split);
        var entries = JsonSerializer.Deserialize<List<Photo3Gen.Entry>>(File.ReadAllText(Path.Combine(dir, "manifest.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var info = entries.ToDictionary(e => Path.GetFullPath(Path.Combine(dir, e.File)), StringComparer.OrdinalIgnoreCase);
        var tmp = Path.Combine(Path.GetTempPath(), "dupscout-p3eval-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
        try
        {
            using var svc = new AppServices(tmp);
            var o = new ScanOptions { Roots = { dir }, AnalyzeVideos = false, AnalyzeAudio = false, AnalyzeDocuments = false, AnalyzeArchives = false };
            if (Cli.Opt(a, "--max-hamming") is { } mh) o.Similarity.ImageMaxHamming = int.Parse(mh);
            if (Cli.Flag(a, "--no-verify")) o.Similarity.VerifyImages = false;
            if (Cli.Flag(a, "--no-geo")) o.Similarity.GeometricVerification = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long mem0 = GC.GetTotalMemory(false);
            var sum = svc.Engine.RunAsync(o).GetAwaiter().GetResult();
            Console.WriteLine($"[{split}] {sum.FilesIndexed} files scanned in {sw.Elapsed.TotalSeconds:0.0}s, peak working set {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MB");
            Console.WriteLine("   " + DupScout.Core.Analysis.Images.ImageAnalyzer.LastMatchStats);
            var groups = svc.Store.QueryGroups(new GroupQuery { ScanId = sum.ScanId, Take = 100000 }).Where(g => g.Kind == GroupKind.SimilarImage).Select(g => svc.Store.LoadGroup(g.Id)!).ToList();

            var confirmed = groups.Where(g => g.Members.All(m => m.Relation != "Similar")).ToList();
            var possible = groups.Where(g => g.Members.Any(m => m.Relation == "Similar")).ToList();
            string Set(string p) => info.TryGetValue(Path.GetFullPath(p), out var e) ? e.Set : "?" + p;
            long tp = 0, fp = 0, fpShots = 0; var fpEx = new List<string>();
            var together = new HashSet<(string, string)>();          // (set-file, set-file) pairs seen in a confirmed group
            foreach (var g in confirmed)
            {
                var ms = g.Members;
                for (int i = 0; i < ms.Count; i++) for (int j = i + 1; j < ms.Count; j++)
                {
                    var pi = Path.GetFullPath(ms[i].File.Path); var pj = Path.GetFullPath(ms[j].File.Path);
                    together.Add((pi, pj)); together.Add((pj, pi));
                    if (Set(pi) == Set(pj)) tp++;
                    else { fp++; bool shot = info.GetValueOrDefault(pi)?.Subject == "screenshot" && info.GetValueOrDefault(pj)?.Subject == "screenshot"; if (shot) fpShots++; else if (fpEx.Count < 12) fpEx.Add($"   FP: {Path.GetFileName(pi)} [{info.GetValueOrDefault(pi)?.Subject}] ~ {Path.GetFileName(pj)} [{info.GetValueOrDefault(pj)?.Subject}] ({ms[j].Relation}; {ms[j].Method})"); }
                }
            }
            long posPairs = 0; // supported (original, variant) pairs
            var rows = new SortedDictionary<string, int[]>();
            var possibleTogether = new HashSet<(string, string)>();
            foreach (var g in possible) for (int i = 0; i < g.Members.Count; i++) for (int j = i + 1; j < g.Members.Count; j++) { var pi = Path.GetFullPath(g.Members[i].File.Path); var pj = Path.GetFullPath(g.Members[j].File.Path); possibleTogether.Add((pi, pj)); possibleTogether.Add((pj, pi)); }
            foreach (var set in entries.GroupBy(e => e.Set))
            {
                var orig = set.FirstOrDefault(e => e.Transform == "original"); if (orig == null) continue;
                string po = Path.GetFullPath(Path.Combine(dir, orig.File));
                foreach (var v in set.Where(e => e.Transform != "original"))
                {
                    string pv = Path.GetFullPath(Path.Combine(dir, v.File));
                    var r = rows.TryGetValue(v.Transform + (v.Supported ? "" : " (best effort)"), out var arr) ? arr : rows[v.Transform + (v.Supported ? "" : " (best effort)")] = new int[3];
                    if (together.Contains((po, pv))) { r[0]++; if (v.Supported) posPairs++; }
                    else if (possibleTogether.Contains((po, pv))) r[1]++;
                    else r[2]++;
                    if (v.Supported && !together.Contains((po, pv))) { /* missed supported pair */ }
                }
            }
            long supportedTotal = entries.Count(e => e.Supported && e.Transform != "original");
            Console.WriteLine($"confirmed groups {confirmed.Count}  (members {confirmed.Sum(g => g.Members.Count)})  possible groups {possible.Count}");
            Console.WriteLine($"false pairs in confirmed groups: {fp}   true pairs: {tp}   pair precision {(tp + fp == 0 ? 100.0 : 100.0 * tp / (tp + fp)):0.00}%");
            Console.WriteLine($"recall of (original, copy) for claimed transforms: {100.0 * posPairs / Math.Max(1, supportedTotal):0.0}% ({posPairs}/{supportedTotal})");
            Console.WriteLine($"   of which synthetic-screenshot pairs: {fpShots}; photo pairs: {fp - fpShots}");
            foreach (var e in fpEx) Console.WriteLine(e);
            Console.WriteLine("transform                          confirmed  possible  missed");
            foreach (var (t, r) in rows) Console.WriteLine($"{t,-34} {r[0],9} {r[1],9} {r[2],7}");
            return 0;
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }
}

/// <summary>Raw geometric-verification metrics for true pairs (original, copy) versus hard negatives, for choosing thresholds on the TUNE split.</summary>
public static class Photo3PairsCommand
{
    public static int Run(string[] a)
    {
        var root = Cli.Root(a); string split = Cli.Opt(a, "--split") ?? "tune"; int randomNeg = int.Parse(Cli.Opt(a, "--random-neg") ?? "1500");
        var dir = Path.Combine(root.Root, "photo3" + (Cli.Opt(a, "--suffix") ?? ""), split);
        var entries = JsonSerializer.Deserialize<List<Photo3Gen.Entry>>(File.ReadAllText(Path.Combine(dir, "manifest.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        if (Cli.Opt(a, "--detector") is { } det) DupScout.Core.Analysis.Images.GeometricVerifier.Detector = det;
        var sw0 = System.Diagnostics.Stopwatch.StartNew();
        var origs = entries.Where(e => e.Transform == "original").ToList();
        var pairs = new List<(string A, string B, bool Pos, string Kind)>();
        foreach (var e in entries.Where(e => e.Transform != "original"))
            pairs.Add((origs.First(o => o.Set == e.Set).File, e.File, true, e.Transform));
        var rnd = new Random(1);
        for (int i = 0; i < origs.Count; i++) for (int j = i + 1; j < origs.Count; j++)
        {
            bool shots = origs[i].Subject == "screenshot" && origs[j].Subject == "screenshot", same = origs[i].Subject == origs[j].Subject;
            if (shots || same) pairs.Add((origs[i].File, origs[j].File, false, shots ? "screenshots" : "same-subject"));
            else if (randomNeg-- > 0 && rnd.Next(4) == 0) pairs.Add((origs[i].File, origs[j].File, false, "random"));
            if (same && !shots)     // variants of two different pictures of the same subject: the pairs that slipped through in full scans
            {
                var vi = entries.Where(e => e.Set == origs[i].Set && e.Transform != "original").ToList(); var vj = entries.Where(e => e.Set == origs[j].Set && e.Transform != "original").ToList();
                for (int r = 0; r < 12; r++) pairs.Add((vi[rnd.Next(vi.Count)].File, vj[rnd.Next(vj.Count)].File, false, "same-subject variants"));
            }
        }
        var cache = new System.Collections.Concurrent.ConcurrentDictionary<string, DupScout.Core.Analysis.Images.GeometricVerifier.Features?>();
        var rows = new System.Collections.Concurrent.ConcurrentBag<(bool Pos, string Kind, DupScout.Core.Analysis.Images.GeoResult R)>();
        Parallel.ForEach(pairs, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, p =>
        {
            var fa = cache.GetOrAdd(p.A, f => DupScout.Core.Analysis.Images.GeometricVerifier.Extract(Path.Combine(dir, f)));
            var fb = cache.GetOrAdd(p.B, f => DupScout.Core.Analysis.Images.GeometricVerifier.Extract(Path.Combine(dir, f)));
            if (fa == null || fb == null) { rows.Add((p.Pos, p.Kind, default)); return; }
            lock (fa) lock (fb) rows.Add((p.Pos, p.Kind, DupScout.Core.Analysis.Images.GeometricVerifier.Compare(fa, fb)));
        });
        Console.WriteLine($"detector {DupScout.Core.Analysis.Images.GeometricVerifier.Detector}: {pairs.Count} pairs in {sw0.Elapsed.TotalSeconds:0.0}s ({pairs.Count / sw0.Elapsed.TotalSeconds:0} pairs/s on {Environment.ProcessorCount} threads)");
        void Dump(string title, IEnumerable<(bool Pos, string Kind, DupScout.Core.Analysis.Images.GeoResult R)> q)
        {
            var l = q.ToList(); if (l.Count == 0) return;
            double P(Func<DupScout.Core.Analysis.Images.GeoResult, double> f, double pct) { var v = l.Select(x => f(x.R)).OrderBy(x => x).ToList(); return v[Math.Min(v.Count - 1, (int)(pct * v.Count))]; }
            Console.WriteLine($"{title,-34} n={l.Count,5} verified={100.0 * l.Count(x => x.R.Verified) / l.Count,5:0.0}%  inliers p10/p50/p90 {P(r => r.Inliers, .1):0}/{P(r => r.Inliers, .5):0}/{P(r => r.Inliers, .9):0}  agree p10/p50/p90 {P(r => r.Agreement, .1):0.00}/{P(r => r.Agreement, .5):0.00}/{P(r => r.Agreement, .9):0.00}  struct p50/p90 {P(r => r.Structure, .5):0.00}/{P(r => r.Structure, .9):0.00}  blocks p10/p50 {P(r => r.Blocks, .1):0}/{P(r => r.Blocks, .5):0}  maxAgree {l.Max(x => x.R.Agreement):0.00}");
        }
        foreach (var g in rows.Where(r => r.Pos).GroupBy(r => r.Kind).OrderBy(g => g.Key)) Dump("TP " + g.Key, g);
        foreach (var g in rows.Where(r => !r.Pos).GroupBy(r => r.Kind)) Dump("TN " + g.Key, g);
        Console.WriteLine("worst negatives (verified or highest agreement):");
        foreach (var r in rows.Where(r => !r.Pos).OrderByDescending(r => r.R.Verified).ThenByDescending(r => r.R.Agreement).Take(14)) Console.WriteLine($"   {r.Kind}: {r.R.Describe()} verified={r.R.Verified}");
        return 0;
    }
}

/// <summary>Vote statistics of the ORB-LSH candidate retrieval: same-picture pairs versus different-picture pairs (for choosing tables / bits / vote threshold on TUNE).</summary>
public static class Photo3LshCommand
{
    public static int Run(string[] a)
    {
        var root = Cli.Root(a); string split = Cli.Opt(a, "--split") ?? "tune";
        var dir = Path.Combine(root.Root, "photo3" + (Cli.Opt(a, "--suffix") ?? ""), split);
        var entries = JsonSerializer.Deserialize<List<Photo3Gen.Entry>>(File.ReadAllText(Path.Combine(dir, "manifest.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var sigs = new byte[]?[entries.Count];
        Parallel.For(0, entries.Count, i => { var s = DupScout.Core.Analysis.Images.GeometricVerifier.Signature(Path.Combine(dir, entries[i].File)); sigs[i] = s.Length >= 12 * 32 ? s : null; });
        var origIdx = entries.Select((e, i) => (e, i)).Where(x => x.e.Transform == "original").ToDictionary(x => x.e.Set, x => x.i);
        foreach (var (tables, bits, bucket) in new[] { (16, 24, 64), (16, 28, 64), (24, 32, 32), (32, 32, 32) })
        {
            DupScout.Core.Analysis.Images.OrbLsh.Tables = tables; DupScout.Core.Analysis.Images.OrbLsh.Bits = bits; DupScout.Core.Analysis.Images.OrbLsh.MaxBucket = bucket;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var lsh = new DupScout.Core.Analysis.Images.OrbLsh(sigs);
            long build = sw.ElapsedMilliseconds;
            var votes = new Dictionary<(int, int), int>();
            var sc = new DupScout.Core.Analysis.Images.OrbLsh.Scratch(entries.Count);
            for (int k = 0; k < entries.Count; k++)
            {
                if (sigs[k] == null) continue;
                foreach (var (j, v) in lsh.RawVotes(k, sc)) { var key = k < j ? (k, j) : (j, k); votes[key] = Math.Max(votes.GetValueOrDefault(key), v); }
            }
            var line = new System.Text.StringBuilder($"tables {tables,2} bits {bits,2} bucket {bucket,2}: build {build} ms{Environment.NewLine}");
            foreach (int thr in new[] { 4, 6, 8, 12 })
            {
                int fp = votes.Count(kv => kv.Value >= thr && entries[kv.Key.Item1].Set != entries[kv.Key.Item2].Set);
                line.Append($"   votes>={thr,2}: different-picture candidate pairs {fp,6} ({(double)fp / entries.Count:0.0} per image);  found (original,copy) by transform: ");
                var byT = entries.Where(e => e.Transform != "original" && e.Transform != "crop-30-partial" && e.Transform != "perspective-strong").GroupBy(e => e.Transform).OrderBy(g => g.Key);
                var parts = new List<string>();
                foreach (var g in byT)
                {
                    if (!(g.Key.StartsWith("rotate") || g.Key.StartsWith("crop") || g.Key.StartsWith("combo") || g.Key.StartsWith("perspective") || g.Key.StartsWith("watermark"))) continue;
                    int n = 0, ok = 0;
                    foreach (var e in g) { int i = entries.IndexOf(e), o = origIdx[e.Set]; n++; var key = i < o ? (i, o) : (o, i); if (votes.GetValueOrDefault(key) >= thr) ok++; }
                    parts.Add($"{g.Key} {100.0 * ok / n:0}%");
                }
                line.AppendLine(string.Join(", ", parts));
            }
            Console.Write(line.ToString());
        }
        return 0;
    }
}
