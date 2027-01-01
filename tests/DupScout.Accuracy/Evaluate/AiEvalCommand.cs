using DupScout.Core;
using DupScout.Core.Ai;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Accuracy;

/// <summary>
/// Measures the optional AI features on the TEST-side collection (commons-mixed: animals, architecture, indoor, landscape, macro, people, street; the sub-folder is the ground truth).
/// Prompts and thresholds are the fixed ones in the product; nothing here is tuned. Output feeds PROJECT_STATUS.md.
/// </summary>
public static class AiEvalCommand
{
    public static int Run(string[] a)
    {
        var root = Cli.Root(a); var folder = Path.Combine(root.Sources, "images", "commons-mixed");
        var modelsDir = Path.Combine(root.Root, "models");
        var tmp = Path.Combine(Path.GetTempPath(), "dupscout-aieval-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
        try
        {
            using var svc = new AppServices(tmp);
            foreach (var m in ModelCatalog.All) svc.Models.Import(m.Id, Path.Combine(modelsDir, m.Id));
            svc.Photos.Device = AiDevice.Auto;
            var roots = new[] { folder };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var sum = svc.Photos.IndexAsync(roots, new IndexOptions(true, true, true, true), svc.Settings.LastScan.Performance, null, CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine($"indexed {sum.Photos} photos in {sw.Elapsed.TotalSeconds:0.0}s ({sum.NewlyAnalysed} analyses, {sum.Failed} failed); engines: {string.Join("; ", sum.Engines)}");
            string Cat(string p) => Path.GetFileName(Path.GetDirectoryName(p))!;
            var files = svc.Store.ListImages(roots);
            var byCat = files.GroupBy(f => Cat(f.Path)).ToDictionary(g => g.Key, g => g.Select(f => f.Path).ToList());
            Console.WriteLine("photos per folder: " + string.Join(", ", byCat.Select(k => $"{k.Key} {k.Value.Count}")));

            // 1. zero-shot categories (top-1 of the 10 fixed prompts) vs folder
            var map = new Dictionary<string, string[]> { ["animals"] = new[] { "Pets and animals" }, ["architecture"] = new[] { "Buildings" }, ["indoor"] = new[] { "Indoors" }, ["landscape"] = new[] { "Landscapes" },
                ["people"] = new[] { "People" }, ["street"] = new[] { "Buildings", "Vehicles" }, ["macro"] = new[] { "Pets and animals" } };
            var cls = svc.Photos.Classify(roots, minShare: 0f);
            var assigned = cls.SelectMany(k => k.Value.Select(h => (h.Path, Category: k.Key))).ToDictionary(x => x.Path, x => x.Category, StringComparer.OrdinalIgnoreCase);
            Console.WriteLine("\ncategory (zero-shot, top-1)      correct / photos   most common wrong answers");
            foreach (var (k, ps) in byCat.OrderBy(x => x.Key))
            {
                int ok = ps.Count(p => assigned.TryGetValue(p, out var c) && map.GetValueOrDefault(k, Array.Empty<string>()).Contains(c));
                var wrong = ps.Where(p => assigned.TryGetValue(p, out var c) && !map.GetValueOrDefault(k, Array.Empty<string>()).Contains(c)).GroupBy(p => assigned[p]).OrderByDescending(g => g.Count()).Take(2).Select(g => $"{g.Key} x{g.Count()}");
                Console.WriteLine($"{k,-30} {ok,4} / {ps.Count,-4} {100.0 * ok / ps.Count,5:0}%   {string.Join(", ", wrong)}");
            }

            // 2. text search precision@10
            var queries = new Dictionary<string, string> { ["animals"] = "an animal", ["architecture"] = "a building", ["indoor"] = "the inside of a room", ["landscape"] = "a landscape", ["people"] = "people", ["street"] = "a city street", ["macro"] = "a close-up of an insect" };
            Console.WriteLine("\ntext search precision@10 (query -> share of the 10 best from the right folder)");
            foreach (var (k, q) in queries) { var hits = svc.Photos.Search(q, roots, 10); Console.WriteLine($"  \"{q}\" ({k}): {hits.Count(h => Cat(h.Path) == k)}/10"); }

            // 3. objects and faces
            var people = svc.Photos.WithObjects(new[] { "person" }, roots).Select(h => h.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var faces = svc.Photos.PhotosWithFaces(roots).ToDictionary(x => x.File.Path, x => x.Faces.Count, StringComparer.OrdinalIgnoreCase);
            Console.WriteLine("\nperson detection / face detection per folder (photos with >=1)");
            foreach (var (k, ps) in byCat.OrderBy(x => x.Key)) Console.WriteLine($"  {k,-14} person {ps.Count(people.Contains),3}/{ps.Count,-3}   face {ps.Count(faces.ContainsKey),3}/{ps.Count,-3}");

            // 4. nearest-neighbour purity (does 'looks alike' stay inside the same kind of photo?)
            int tot = 0, same = 0;
            foreach (var p in files.Select(f => f.Path)) foreach (var h in svc.Photos.SimilarTo(p, roots, 5, 0f)) { tot++; if (Cat(h.Path) == Cat(p)) same++; }
            Console.WriteLine($"\nsimilar photos: {same}/{tot} of the 5 nearest neighbours of every photo are from the same folder ({100.0 * same / tot:0}%); chance level would be about {100.0 * byCat.Values.Sum(v => (double)v.Count * v.Count) / Math.Pow(files.Count, 2):0}%");
            return 0;
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }
}
