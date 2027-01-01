using System.Diagnostics;
using System.Text.Json;
using DupScout.Core.Ai.Faces;

namespace DupScout.Accuracy;

/// <summary>
/// Face recognition evaluation on LFW (Labeled Faces in the Wild; research use, not redistributed, kept outside the repo). Identities are split deterministically into TUNE and TEST
/// (disjoint people): thresholds are chosen on TUNE only and TEST is read once per engine version. Reports detection, pair verification (TAR at fixed FAR) and clustering quality (pairwise precision/recall, false merges).
///   faceeval --lfw DIR --models DIR --split tune|test [--swaprb 0|1] [--sweep] [--link x] [--penalty y] [--attach x]
/// </summary>
public static class FaceEvalCommand
{
    sealed record Img(string Path, string Person);

    static string Arg(string[] a, string n, string d) { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; }

    public static int Run(string[] a)
    {
        var lfw = Arg(a, "--lfw", @"C:\dev\dupscout-v5\faces\lfw"); var models = Arg(a, "--models", @"C:\dev\dupscout-v5\models");
        var split = Arg(a, "--split", "tune"); bool sweep = a.Contains("--sweep");
        FaceEngine.SwapRb = Arg(a, "--swaprb", "1") == "1"; FaceBlob.Encrypt = false;
        var det = Directory.GetFiles(models, "face_detection_yunet*.onnx", SearchOption.AllDirectories).First();
        var rec = Directory.GetFiles(models, "face_recognition_sface*.onnx", SearchOption.AllDirectories).First();
        var imgs = Select(lfw, split);
        Console.WriteLine($"split {split}: {imgs.Count} photos, {imgs.Select(i => i.Person).Distinct().Count()} people (swapRB={FaceEngine.SwapRb})");

        // 1. detect + describe (cached per split / channel order)
        var cache = Path.Combine(Path.GetDirectoryName(lfw.TrimEnd('\\', '/'))!, $"cache-{split}-{(FaceEngine.SwapRb ? "rgb" : "bgr")}.json");
        var store = File.Exists(cache) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(cache)) ?? new() : new();
        var faces = new Dictionary<string, List<FaceRecord>>(); var sw = Stopwatch.StartNew(); int fresh = 0;
        using var eng = new FaceEngine(det, rec);
        var res = new (string, List<FaceRecord>?)[imgs.Count];
        Parallel.For(0, imgs.Count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var p = imgs[i].Path;
            if (store.TryGetValue(p, out var b64) && FaceBlob.Read(Convert.FromBase64String(b64)) is { } c) { res[i] = (p, c); return; }
            res[i] = (p, eng.Analyse(p)); Interlocked.Increment(ref fresh);
        });
        foreach (var (p, l) in res) if (l != null) { faces[p] = l; store[p] = Convert.ToBase64String(FaceBlob.Write(l)); }
        File.WriteAllText(cache, JsonSerializer.Serialize(store));
        Console.WriteLine($"analysed {fresh} photos in {sw.Elapsed.TotalSeconds:0.0}s ({(fresh > 0 ? sw.Elapsed.TotalMilliseconds / fresh : 0):0} ms each, 8 threads); {imgs.Count - faces.Count} unreadable; peak memory {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MB");

        // 2. detection: one primary face per photo = the face nearest the centre (LFW is centred on its subject)
        int none = 0, multi = 0; var prim = new List<(Img Img, FaceRecord Face)>();
        foreach (var im in imgs)
        {
            if (!faces.TryGetValue(im.Path, out var l) || l.Count == 0) { none++; continue; }
            if (l.Count > 1) multi++;
            var f = l.OrderBy(x => Math.Abs(x.CenterX - 0.5f) + Math.Abs(x.CenterY - 0.5f)).First();
            prim.Add((im, f));
        }
        Console.WriteLine($"detection: face found in {imgs.Count - none}/{imgs.Count} photos ({100.0 * (imgs.Count - none) / imgs.Count:0.0}%); {multi} photos had more than one face");
        var grades = prim.GroupBy(x => FaceQuality.Grade(x.Face)).ToDictionary(g => g.Key, g => g.Count());
        Console.WriteLine($"quality: good {grades.GetValueOrDefault(FaceGrade.Good)}, weak {grades.GetValueOrDefault(FaceGrade.Weak)}, no template {grades.GetValueOrDefault(FaceGrade.Unusable)}");
        var emb = prim.Where(x => x.Face.Embedding != null).ToList();

        // 3. pair verification
        var rng = new Random(7); var gen = new List<float>(); var imp = new List<float>();
        var byP = emb.GroupBy(x => x.Img.Person).Where(g => g.Count() > 1).ToList();
        foreach (var g in byP) { var l = g.ToList(); for (int i = 0; i < l.Count; i++) for (int j = i + 1; j < l.Count; j++) gen.Add(FaceClustering.Dot(l[i].Face.Embedding!, l[j].Face.Embedding!)); }
        for (int t = 0; t < 400_000; t++) { var x = emb[rng.Next(emb.Count)]; var y = emb[rng.Next(emb.Count)]; if (x.Img.Person != y.Img.Person) imp.Add(FaceClustering.Dot(x.Face.Embedding!, y.Face.Embedding!)); }
        imp.Sort(); gen.Sort();
        float ImpQ(double far) => imp[(int)Math.Min(imp.Count - 1, (1 - far) * imp.Count)];
        Console.WriteLine($"verification: {gen.Count} same-person pairs (mean cos {gen.Average():0.000}), {imp.Count} different-person pairs (mean {imp.Average():0.000}, 99.9th pct {ImpQ(0.001):0.000})");
        foreach (var far in new[] { 0.01, 0.001, 0.0001 }) { var th = ImpQ(far); Console.WriteLine($"  at {far:P2} false accepts (threshold {th:0.000}): {100.0 * gen.Count(g => g > th) / gen.Count:0.0}% of same-person pairs accepted"); }

        // 4. clustering
        var good = emb.Where(x => FaceQuality.Grade(x.Face) == FaceGrade.Good).ToList(); var weak = emb.Where(x => FaceQuality.Grade(x.Face) == FaceGrade.Weak).ToList();
        void Eval(ClusterParams p, bool verbose)
        {
            var nodes = good.Select((x, i) => new FaceNode(i, x.Face.Embedding!)).ToList();
            var o = FaceClustering.Cluster(nodes, p);
            var lab = o.Label.ToList(); var who = good.Select(x => x.Img.Person).ToList();
            var cn = FaceClustering.Centroids(nodes, o); int attached = 0, wrongAttach = 0; var wl = new List<int>(); var ww = new List<string>();
            foreach (var wk in weak)
            {
                int g = FaceClustering.Attach(new FaceNode(-1 - wl.Count, wk.Face.Embedding!), cn, o.Size, o.LockedOfLabel, _ => false, p);
                if (g >= 0) { attached++; var members = Enumerable.Range(0, good.Count).Where(i => lab[i] == g).Select(i => who[i]).GroupBy(x => x).OrderByDescending(x => x.Count()).First().Key; if (members != wk.Img.Person) wrongAttach++; }
            }
            long tp = 0, fp = 0, fn = 0; var byLab = Enumerable.Range(0, good.Count).GroupBy(i => lab[i]).ToList();
            int clusters2 = byLab.Count(g => g.Count() > 1), impure = 0; long pairsSame = 0;
            foreach (var g in byLab) { var l = g.ToList(); int n = l.Count; if (n < 2) continue; var gp = l.GroupBy(i => who[i]).ToList(); if (gp.Count > 1) { impure++; if (verbose) Console.WriteLine("  mixed group: " + string.Join(", ", gp.OrderByDescending(q => q.Count()).Select(q => $"{q.Key} x{q.Count()}"))); } long all = (long)n * (n - 1) / 2, same = gp.Sum(q => (long)q.Count() * (q.Count() - 1) / 2); tp += same; fp += all - same; }
            foreach (var g in Enumerable.Range(0, good.Count).GroupBy(i => who[i])) { long n = g.Count(); pairsSame += n * (n - 1) / 2; }
            fn = pairsSame - tp;
            double prec = tp + fp == 0 ? 1 : (double)tp / (tp + fp), rcl = pairsSame == 0 ? 1 : (double)tp / pairsSame;
            int single = byLab.Count(g => g.Count() == 1);
            Console.WriteLine($"link {p.Link:0.00} penalty {p.SmallPenalty:0.00}: pair precision {100 * prec:0.00}% recall {100 * rcl:0.0}%  wrong pairs {fp}  mixed groups {impure}/{clusters2}  groups(>1) {clusters2}  singletons {single}  | weak faces attached {attached}/{weak.Count} (wrong {wrongAttach})");
        }
        Console.WriteLine($"\nclustering {good.Count} good faces of {good.Select(x => x.Img.Person).Distinct().Count()} people ({weak.Count} weak faces for the attach step):");
        if (sweep) foreach (var pen in new[] { 0.0, 0.14 }) foreach (var link in new[] { 0.28, 0.32, 0.36, 0.40, 0.44, 0.48, 0.52 }) Eval(new ClusterParams { Link = link, SmallPenalty = pen }, false);
        else Eval(new ClusterParams { Link = double.Parse(Arg(a, "--link", "0.36")), SmallPenalty = double.Parse(Arg(a, "--penalty", "0.14")), Attach = double.Parse(Arg(a, "--attach", "0.46")) }, true);
        return 0;
    }

    /// <summary>facescan --folder DIR: faces found per sub-folder at several detector scores, and timing; the sub-folder name is the only ground truth (a landscape folder should have none).</summary>
    public static int Scan(string[] a)
    {
        var folder = Arg(a, "--folder", ""); var models = Arg(a, "--models", @"C:\dev\dupscout-v5\models"); FaceBlob.Encrypt = false;
        var det = Directory.GetFiles(models, "face_detection_yunet*.onnx", SearchOption.AllDirectories).First(); var rec = Directory.GetFiles(models, "face_recognition_sface*.onnx", SearchOption.AllDirectories).First();
        using var eng = new FaceEngine(det, rec);
        var files = Directory.GetFiles(folder, "*.*", SearchOption.AllDirectories).Where(f => new[] { ".jpg", ".jpeg", ".png" }.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
        var res = new (string Dir, List<FaceRecord>? Faces)[files.Count]; var sw = Stopwatch.StartNew();
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => res[i] = (Path.GetFileName(Path.GetDirectoryName(files[i]))!, eng.Analyse(files[i])));
        Console.WriteLine($"{files.Count} photos in {sw.Elapsed.TotalSeconds:0.0}s ({sw.Elapsed.TotalMilliseconds / Math.Max(1, files.Count):0} ms each, 8 threads)");
        Console.WriteLine("folder            photos  with face >=0.70 / >=0.85 / >=0.95    faces >=0.70 / >=0.85 / >=0.95   good-quality faces / with template (>=28 px)");
        foreach (var g in res.GroupBy(r => r.Dir).OrderBy(g => g.Key))
        {
            int n = g.Count(); int W(float t) => g.Count(r => r.Faces != null && r.Faces.Any(f => f.Score >= t)); int F(float t) => g.Sum(r => r.Faces?.Count(f => f.Score >= t) ?? 0);
            Console.WriteLine($"{g.Key,-16} {n,6}  {W(.7f),6} / {W(.85f),4} / {W(.95f),4}              {F(.7f),6} / {F(.85f),4} / {F(.95f),4}      {g.Sum(r => r.Faces?.Count(f => FaceQuality.Grade(f) == FaceGrade.Good) ?? 0)} / {g.Sum(r => r.Faces?.Count(f => f.Embedding != null) ?? 0)}");
        }
        return 0;
    }

    /// <summary>facebench --n 20000: clustering time and memory for n synthetic templates (people of 5-60 photos, realistic spread).</summary>
    public static int Bench(string[] a)
    {
        int n = int.Parse(Arg(a, "--n", "20000")); var r = new Random(5); var nodes = new List<FaceNode>(); long photo = 0; int people = 0;
        float[] U() { var v = new float[128]; for (int i = 0; i < 128; i++) v[i] = (float)(r.NextDouble() * 2 - 1); double s = v.Sum(x => (double)x * x); return v.Select(x => x / (float)Math.Sqrt(s)).ToArray(); }
        while (nodes.Count < n) { var c = U(); int k = r.Next(1, 60); people++; for (int i = 0; i < k && nodes.Count < n; i++) { var v = c.Select(x => x + (float)((r.NextDouble() * 2 - 1) * 0.1)).ToArray(); double s = v.Sum(x => (double)x * x); nodes.Add(new FaceNode(photo++, v.Select(x => x / (float)Math.Sqrt(s)).ToArray())); } }
        var sw = Stopwatch.StartNew(); var o = FaceClustering.Cluster(nodes, new ClusterParams());
        Console.WriteLine($"{n} faces of {people} synthetic people -> {o.Size.Length} groups in {sw.Elapsed.TotalSeconds:0.0}s; peak memory {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MB");
        return 0;
    }

    static List<Img> Select(string lfw, string split)
    {
        var res = new List<Img>(); int want = split == "tune" ? 0 : 1;
        foreach (var dir in Directory.GetDirectories(lfw).OrderBy(d => d, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir); uint h = 2166136261; foreach (var ch in name) h = (h ^ ch) * 16777619;
            if ((int)(h % 2) != want) continue;
            var files = Directory.GetFiles(dir, "*.jpg").OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (files.Count >= 5) res.AddRange(files.Take(15).Select(f => new Img(f, name)));
            else if (files.Count >= 1 && (h / 2) % 4 == 0) res.AddRange(files.Select(f => new Img(f, name)));   // a quarter of the small identities as extra people / distractors
        }
        return res;
    }
}
