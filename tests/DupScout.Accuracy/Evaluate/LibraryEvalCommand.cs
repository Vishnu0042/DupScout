using System.Text.Json;
using DupScout.Core;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.Accuracy;

/// <summary>
/// Library-scan ground truth for images: scans the whole generated haystack (all files mixed, as a real library) with the production
/// ScanEngine and judges the *groups*, not single searches. Truth: files listed as expected for one reference form one set (same picture);
/// every other haystack file (decoys: other photos of the same landmark, etc.) is its own set. A group containing two sets is a false positive.
/// Options: --root dir, --max-hamming N, --no-verify (2.0 behaviour for comparison), --only-supported (ignore transforms the product does not claim).
/// </summary>
public static class LibraryEvalCommand
{
    public static int Run(string[] a)
    {
        var root = Cli.Root(a); var dir = Path.Combine(root.Root, "haystacks", "images");
        var manifests = Directory.GetFiles(Path.Combine(root.Root, "manifests"), "img-*.json");
        var setOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); var transformOf = new Dictionary<string, (string T, string Support)>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in manifests)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(m));
            string id = doc.RootElement.GetProperty("referenceId").GetString()!;
            foreach (var e in doc.RootElement.GetProperty("expected").EnumerateArray())
            {
                var p = Path.GetFullPath(Path.Combine(dir, e.GetProperty("relPath").GetString()!.Replace('/', Path.DirectorySeparatorChar)));
                setOf[p] = id; transformOf[p] = (e.GetProperty("transform").GetString()!, e.GetProperty("support").GetString()!);
            }
        }
        bool onlySupported = Cli.Flag(a, "--only-supported");
        var tmp = Path.Combine(Path.GetTempPath(), "dupscout-libeval-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
        try
        {
            using var svc = new AppServices(tmp);
            var o = new ScanOptions { Roots = { dir }, AnalyzeVideos = false, AnalyzeAudio = false, AnalyzeDocuments = false, AnalyzeArchives = false };
            if (Cli.Opt(a, "--max-hamming") is { } mh) o.Similarity.ImageMaxHamming = int.Parse(mh);
            if (Cli.Flag(a, "--no-verify")) o.Similarity.VerifyImages = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var sum = svc.Engine.RunAsync(o).GetAwaiter().GetResult();
            Console.WriteLine($"scan: {sum.FilesIndexed} files, exact groups {sum.ExactGroups}, similar groups {sum.SimilarGroups}, {sw.Elapsed.TotalSeconds:0.0}s");
            string SetFor(string path) => setOf.TryGetValue(Path.GetFullPath(path), out var s) ? s : "decoy:" + path;
            var groups = svc.Store.QueryGroups(new GroupQuery { ScanId = sum.ScanId, Take = 100000 }).Where(g => g.Kind == GroupKind.SimilarImage).Select(g => svc.Store.LoadGroup(g.Id)!).ToList();
            // positives: all same-set pairs among scanned files (exact copies are found by SHA, so they are excluded from the similar-image recall)
            var bySet = setOf.Keys.GroupBy(p => setOf[p]).ToDictionary(g => g.Key, g => g.ToList());
            long posPairs = 0; foreach (var l in bySet.Values) for (int i = 0; i < l.Count; i++) for (int j = i + 1; j < l.Count; j++)
                if (!onlySupported || (transformOf[l[i]].Support != "unsupported-expected-miss" && transformOf[l[j]].Support != "unsupported-expected-miss")) posPairs++;
            foreach (var kind in new[] { "confirmed", "possible" })
            {
                var gs = groups.Where(g => (g.Members.Any(m => m.Relation == "Similar")) == (kind == "possible")).ToList();
                long tp = 0, fp = 0; int impure = 0; var fpRel = new Dictionary<string, int>(); var examples = new List<string>();
                foreach (var g in gs)
                {
                    var ms = g.Members;
                    bool bad = false;
                    for (int i = 0; i < ms.Count; i++) for (int j = i + 1; j < ms.Count; j++)
                    {
                        string si = SetFor(ms[i].File.Path), sj = SetFor(ms[j].File.Path);
                        if (si == sj) { if (!onlySupported || (transformOf.TryGetValue(Path.GetFullPath(ms[i].File.Path), out var ti) && transformOf.TryGetValue(Path.GetFullPath(ms[j].File.Path), out var tj) && ti.Support != "unsupported-expected-miss" && tj.Support != "unsupported-expected-miss")) tp++; }
                        else { fp++; bad = true; fpRel[ms[i].Relation] = fpRel.GetValueOrDefault(ms[i].Relation) + 1; }
                    }
                    if (bad) { impure++; if (examples.Count < 6) examples.Add($"   group {g.Id}: " + string.Join(" | ", ms.Take(4).Select(m => Path.GetFileName(m.File.Path) + " [" + SetFor(m.File.Path) + "] " + m.Relation))); }
                }
                Console.WriteLine($"{kind,9}: groups {gs.Count}, members {gs.Sum(g => g.Members.Count)}, impure groups {impure}, true pairs {tp}, false pairs {fp}");
                if (kind == "confirmed") Console.WriteLine($"           pair precision {(tp + fp == 0 ? 1.0 : (double)tp / (tp + fp)) * 100:0.00}%  pair recall {(double)tp / Math.Max(1, posPairs) * 100:0.0}% of {posPairs} same-picture pairs");
                foreach (var e in examples) Console.WriteLine(e);
            }
            // per transform: how often is the variant in the same group as the set's exact-copy file?
            var grp = new Dictionary<string, List<(long Id, bool Possible)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in groups) foreach (var m in g.Members) { var k = Path.GetFullPath(m.File.Path); if (!grp.TryGetValue(k, out var lst)) grp[k] = lst = new(); lst.Add((g.Id, g.Members.Any(x => x.Relation == "Similar"))); }
            var rows = new Dictionary<string, int[]>();
            foreach (var l in bySet.Values)
            {
                var baseFile = l.FirstOrDefault(p => transformOf[p].T == "exact-copy"); if (baseFile == null) continue;
                foreach (var f in l.Where(p => transformOf[p].T != "exact-copy" && transformOf[p].T != "renamed-copy"))
                {
                    var r = rows.TryGetValue(transformOf[f].T, out var arr) ? arr : rows[transformOf[f].T] = new int[3];
                    grp.TryGetValue(f, out var gf); grp.TryGetValue(baseFile, out var gb);
                    if (gf != null && gb != null && gf.Any(x => !x.Possible && gb.Any(y => y.Id == x.Id))) r[0]++;
                    else if (gf != null && gb != null && gf.Any(x => gb.Any(y => y.Id == x.Id))) r[1]++;
                    else r[2]++;
                }
            }
            foreach (var g in groups.Where(g => g.Members.Any(m => m.Relation == "Similar")).Take(6)) foreach (var m in g.Members.Take(3)) Console.WriteLine($"  POSSIBLE g{g.Id} {Path.GetFileName(m.File.Path)} {transformOf.GetValueOrDefault(Path.GetFullPath(m.File.Path)).T} :: {m.Method}");
            Console.WriteLine("transform                    confirmed  possible  missed");
            foreach (var (t, r) in rows.OrderBy(x => x.Key)) Console.WriteLine($"{t,-28} {r[0],9} {r[1],9} {r[2],7}");
            return 0;
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }
}
