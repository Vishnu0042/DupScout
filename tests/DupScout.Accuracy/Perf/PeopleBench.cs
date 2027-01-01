using System.Diagnostics;
using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;

namespace DupScout.Accuracy;

/// <summary>
/// peoplebench gen --data DIR --photos N --people P [--root R] [--named 0.6] [--seed S]
///   Writes a SYNTHETIC people database (random unit vectors, no photos, nothing personal) into DIR\dupscout.db: N photos of one face each, P planted people (about 80% of the photos), the rest strangers,
///   groups them with PeopleService.Rebuild and names a share of the people. DIR must be a scratch folder (never the real data folder).
/// peoplebench run --data DIR [--root R] [--runs 9]
///   Times, on the calling thread, what the People panel used to do on the UI thread: the people list call behind "Move to..." / "Merge with..." (cold after a regrouping, after a decision, warm) and the
///   per-keystroke filter of the person picker (the old code, and the 5.1.1 PersonFilter). Prints a table.
/// </summary>
public static class PeopleBench
{
    static string Arg(string[] a, string n, string d) { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; }
    const string DefaultRoot = @"C:\pscale";
    static readonly string[] First = { "Anna", "Ben", "Carla", "David", "Elena", "Farid", "Greta", "Hugo", "Ines", "Jonas", "Kara", "Liam", "Mara", "Noah", "Olga", "Pavel", "Quinn", "Rosa", "Sven", "Tara" };
    static readonly string[] Last = { "Adams", "Berg", "Costa", "Dietrich", "Evans", "Fischer", "Garcia", "Haas", "Ivanov", "Jensen", "Keller", "Lopez", "Meyer", "Novak", "Olsen" };

    static float[] Norm(float[] v) { double s = 0; foreach (var x in v) s += (double)x * x; var k = (float)(1 / Math.Sqrt(s)); return v.Select(x => x * k).ToArray(); }
    static float[] Unit(Random r) { var v = new float[FaceBlob.Dim]; for (int i = 0; i < v.Length; i++) v[i] = (float)(r.NextDouble() * 2 - 1); return Norm(v); }
    static float[] Near(float[] c, Random r, double noise) => Norm(c.Select(x => x + (float)((r.NextDouble() * 2 - 1) * noise)).ToArray());
    static FaceRecord Face(float[] emb) => new(.95f, .4f, .4f, .2f, .2f, new float[] { .45f, .47f, .55f, .47f, .5f, .5f, .46f, .55f, .54f, .55f }, 80, 120, emb);

    public static int Run(string[] a)
    {
        if (a.Length == 0) { Console.WriteLine("usage: peoplebench gen|run --data DIR ..."); return 1; }
        var dir = Arg(a, "--data", ""); if (dir.Length == 0) return Cli.Fail("--data DIR is required");
        var full = Path.GetFullPath(dir);
        if (full.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + @"\DupScout", StringComparison.OrdinalIgnoreCase)) return Cli.Fail("refusing to touch the real data folder");
        var roots = new List<string> { Arg(a, "--root", DefaultRoot) };
        return a[0] == "gen" ? Gen(a, full, roots) : Bench(a, full, roots);
    }

    static int Gen(string[] a, string dir, List<string> roots)
    {
        int photos = int.Parse(Arg(a, "--photos", "25000")), people = int.Parse(Arg(a, "--people", "500")); double named = double.Parse(Arg(a, "--named", "0.6")); int seed = int.Parse(Arg(a, "--seed", "7"));
        Directory.CreateDirectory(dir);
        var db = new Database(Path.Combine(dir, "dupscout.db")); var store = new Store(db);
        var r = new Random(seed); var centres = Enumerable.Range(0, people).Select(_ => Unit(r)).ToArray();
        int planted = (int)(photos * 0.8); var sw = Stopwatch.StartNew();
        for (int start = 0; start < photos; start += 2000)
        {
            var batch = new List<FileRecord>();
            for (int i = start; i < Math.Min(photos, start + 2000); i++)
                batch.Add(new FileRecord { Path = Path.Combine(roots[0], $"{i / 100:0000}", $"IMG_{i:000000}.jpg"), Size = 1000 + i, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), CreatedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
            store.UpsertFiles(batch, 0, touchScan: false);
            store.PutFeatures(batch.Select((f, k) => { int i = start + k; var emb = i < planted ? Near(centres[i % people], new Random(i), .05) : Unit(new Random(1_000_000 + i)); return (f.Id, AiKinds.People, 1, f.Size, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(new[] { Face(emb) }), (FileMeta?)null); }).ToList());
        }
        Console.WriteLine($"wrote {photos:N0} photos in {sw.Elapsed.TotalSeconds:0.0}s");
        var svc = new PeopleService(store, NullLog.Instance); sw.Restart();
        var sum = svc.Rebuild(roots); Console.WriteLine($"grouped: {sum.People:N0} people, {sum.Unsorted:N0} unsorted faces, {sw.Elapsed.TotalSeconds:0.0}s");
        var found = svc.People(roots); int n = 0;
        foreach (var p in found) if (r.NextDouble() < named) { store.RenamePerson(p.Id, $"{First[n % First.Length]} {Last[(n / First.Length) % Last.Length]}{(n >= First.Length * Last.Length ? " " + n : "")}"); n++; }
        Console.WriteLine($"named {n:N0} of {found.Count:N0} people. Data folder: {dir}  (add PhotoFolders = {roots[0]} to settings.json)");
        return 0;
    }

    static double Ms(Stopwatch sw) => sw.Elapsed.TotalMilliseconds;
    static (double Median, double Max) Stat(List<double> v) { v.Sort(); return (v[v.Count / 2], v[^1]); }

    static int Bench(string[] a, string dir, List<string> roots)
    {
        int runs = int.Parse(Arg(a, "--runs", "9"));
        var db = new Database(Path.Combine(dir, "dupscout.db")); var store = new Store(db); var svc = new PeopleService(store, NullLog.Instance);
        var sw = Stopwatch.StartNew();
        var all = svc.People(roots, false); double first = Ms(sw);
        Console.WriteLine($"people: {all.Count:N0}  (faces in them: {all.Sum(p => p.Faces):N0}, named {all.Count(p => p.Name != null):N0})");
        Console.WriteLine($"{"what (calling thread)",-62} {"median ms",10} {"max ms",9}");
        Console.WriteLine($"{"People() first call after start (snapshot of faces + view)",-62} {first,10:0.0} {first,9:0.0}");
        var warm = new List<double>(); for (int i = 0; i < runs; i++) { sw.Restart(); svc.People(roots, false); warm.Add(Ms(sw)); }
        var w = Stat(warm); Console.WriteLine($"{"People() warm (what the picker did on the UI thread)",-62} {w.Median,10:0.0} {w.Max,9:0.0}");
        var afterDecision = new List<double>(); var one = svc.People(roots).First(p => p.Faces > 1); var f0 = svc.FacesOf(roots, one.Id)[0];
        for (int i = 0; i < Math.Min(runs, 5); i++) { svc.AssignMany(new[] { f0 }, one.Id); sw.Restart(); svc.People(roots, false); afterDecision.Add(Ms(sw)); }
        var d = Stat(afterDecision); Console.WriteLine($"{"People() right after a decision (view rebuilt)",-62} {d.Median,10:0.0} {d.Max,9:0.0}");
        sw.Restart(); svc.UnreadablePhotos(roots); svc.ReviewQueue(roots); svc.Unsorted(roots); svc.FacesOf(roots, one.Id); double rest = Ms(sw);
        Console.WriteLine($"{"Refresh() set (Unsorted + ReviewQueue + FacesOf), warm, off the UI thread",-62} {rest,10:0.0} {rest,9:0.0}");
        // the picker's per-keystroke work: the old Fill (filter + a view model per person, assigned to the list) and the 5.1.1 filter
        var typed = new[] { "a", "an", "ann", "anna", "anna a", "anna ad" };
        var oldT = new List<double>(); var newT = new List<double>();
        foreach (var q in typed)
            for (int i = 0; i < runs; i++)
            {
                sw.Restart(); var o = all.Where(p => q.Length == 0 || (p.Name?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false)).Select(p => new Vm(p)).ToList(); oldT.Add(Ms(sw)); GC.KeepAlive(o);
                sw.Restart(); var n = DupScout.App.Photos.Logic.PersonFilter.Apply(all, q); newT.Add(Ms(sw)); GC.KeepAlive(n);
            }
        var ot = Stat(oldT); var nt = Stat(newT);
        Console.WriteLine($"{"picker Fill() per keystroke, old (filter + view model per person)",-62} {ot.Median,10:0.0} {ot.Max,9:0.0}");
        Console.WriteLine($"{"picker filter per keystroke, 5.1.1 PersonFilter (no view models)",-62} {nt.Median,10:0.0} {nt.Max,9:0.0}");
        // the Photos page asks for the catalogue twice per load (first without, then with the broad kinds): what the second ask repeats when no kinds are added
        using var pi = new PhotoIntelligence(store, new ModelStore(Path.Combine(dir, "models")), NullLog.Instance, new ToolLocator());
        sw.Restart(); var c1 = pi.Catalog(roots, classify: false); double cat1 = Ms(sw);
        var catRuns = new List<double>(); for (int i = 0; i < 3; i++) { sw.Restart(); pi.Catalog(roots, classify: true); catRuns.Add(Ms(sw)); }
        var cs = Stat(catRuns);
        Console.WriteLine($"{"Photos Catalog(classify:false), first (" + c1.Count.ToString("N0") + " photos, off the UI thread)",-62} {cat1,10:0.0} {cat1,9:0.0}");
        Console.WriteLine($"{"Photos Catalog() asked again, warm (no CLIP data here: the repeat cost)",-62} {cs.Median,10:0.0} {cs.Max,9:0.0}");
        return 0;
    }
    sealed record Vm(PersonItem P);
}
