using System.Text;

namespace DupScout.Accuracy;

public static class GenerateCommand
{
    public static readonly string[] AllCategories = { "images", "videos", "audio", "documents", "other", "fixtures" };

    public static int Run(string[] a)
    {
        var root = Cli.Root(a);
        double maxGb = double.TryParse(Cli.Opt(a, "--max-gb"), out var g) ? g : 4.5;
        int seed = int.TryParse(Cli.Opt(a, "--seed"), out var s) ? s : 20260401;
        int refs = int.TryParse(Cli.Opt(a, "--refs"), out var rn) ? rn : ImageGen.DefaultRefs;
        int largeMb = int.TryParse(Cli.Opt(a, "--large-mb"), out var lm) ? lm : 1024;   // shrinks automatically to what the budget allows
        bool manifestsOnly = Cli.Flag(a, "--manifests-only");
        var catArg = (Cli.Opt(a, "--category") ?? "all").ToLowerInvariant();
        var selected = catArg == "all" ? AllCategories.ToList() : catArg.Split(',').ToList();
        foreach (var c in selected) if (!AllCategories.Contains(c)) return Cli.Fail("unknown category " + c);

        foreach (var d in new[] { root.Variants, root.Generated, root.Manifests, root.Haystacks, root.Reports, root.Db }) Directory.CreateDirectory(d);
        var budget = new Budget(root, maxGb);
        var ctx = new GenContext(root, budget, seed);
        Console.WriteLine($"root={root.Root} seed={seed} budget: owned={budget.OwnedBytes / 1e9:F2} GB of {maxGb:F1} GB, tree total={budget.TotalBytes / 1e9:F2} GB");
        Console.WriteLine($"tools: ffmpeg={(ctx.Tools.Ffmpeg ?? "MISSING")} 7z={(ctx.Tools.SevenZip ?? "missing")} dotnet={(ctx.Tools.Dotnet ?? "missing")}");

        var catalog = SourceCatalog.Load(root);
        foreach (var n in catalog.Notes) Console.WriteLine("note: " + n);
        foreach (var c in DataRoot.Categories) Console.WriteLine($"sources[{c}] = {catalog.Of(c).Count()} files");

        // plans are always built for every category so the mixed haystack and manifests see the full picture
        var plans = new Dictionary<string, CategoryPlan>();
        plans["images"] = ImageGen.Plan(ctx, catalog, refs);
        plans["videos"] = VideoGen.Plan(ctx, catalog);
        plans["audio"] = AudioGen.Plan(ctx, catalog);
        plans["documents"] = DocumentGen.Plan(ctx, catalog);
        plans["other"] = OtherGen.Plan(ctx, catalog);
        foreach (var (pc, pp) in plans)
        {
            var gd = Path.Combine(root.Generated, pc);
            if (!Directory.Exists(gd) || !selected.Contains(pc)) continue;
            var keep = new HashSet<string>(pp.Refs.Select(r => Path.GetFullPath(r.ReferencePath)), StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.GetFiles(gd)) if (!keep.Contains(Path.GetFullPath(f))) { try { File.Delete(f); } catch { } }   // stale reference excerpts of earlier plans
        }
        var fixtures = new FixtureGen(ctx, largeMb, int.TryParse(Cli.Opt(a, "--many"), out var mn) ? mn : 50_000);

        var entries = new Dictionary<string, List<Entry>>();
        foreach (var cat in new[] { "images", "videos", "audio", "documents", "other" })
        {
            var plan = plans[cat];
            if (selected.Contains(cat) && !manifestsOnly)
            {
                Console.WriteLine($"== {cat}: {plan.Refs.Count} references, {plan.Refs.Sum(r => r.Variants.Count)} planned variants, {plan.Extras.Count} extra negatives");
                int pruned = Materializer.Prune(root.Haystack(plan.Haystack), Materializer.PlannedRels(plan));   // stale leftovers go first so their space is available
                if (pruned > 0) { Console.WriteLine($"   pruned {pruned} stale haystack files"); budget.Refresh(); }
                entries[cat] = Materializer.Generate(ctx, plan, Console.WriteLine);
            }
            else entries[cat] = Materializer.Existing(root, plan);
            if (selected.Contains(cat))
            {
                var ms = ManifestBuilder.Build(root, plan, entries[cat], plan.Haystack, e => e.Rel);
                ManifestBuilder.Write(root, ms);
                Console.WriteLine($"   {cat}: {entries[cat].Count} haystack files, {ms.Count} manifests");
            }
            budget.Refresh();
        }

var fixtureManifests = new List<ReferenceManifest>();
        // mixed haystack: a representative subset of every category copied into one folder
        if (catArg == "all" && !manifestsOnly) MixedHaystack.Build(ctx, plans, entries);
        else if (catArg == "all") { /* manifests-only: leave mixed as is */ }

        if (selected.Contains("fixtures"))
        {
            fixtureManifests = manifestsOnly ? fixtures.LoadExisting() : fixtures.Generate();
            ManifestBuilder.Write(root, fixtureManifests);
            Console.WriteLine($"   fixtures: {fixtureManifests.Count} manifests");
        }

        // index + MANIFEST.md
        budget.Refresh();
        ManifestIndexWriter.Write(ctx, plans, entries, fixtureManifests);
        Console.WriteLine();
        Console.WriteLine($"created={ctx.Counters.GetValueOrDefault("created")} existing={ctx.Counters.GetValueOrDefault("skipped-existing")} failed={ctx.Counters.GetValueOrDefault("failed")} budgetRefusals={budget.Refused}");
        if (!ctx.Shortfalls.IsEmpty) { Console.WriteLine($"shortfalls ({ctx.Shortfalls.Count}):"); foreach (var sf in ctx.Shortfalls.Take(40)) Console.WriteLine("  " + sf); }
        Console.WriteLine(budget.Report());
        return 0;
    }
}
