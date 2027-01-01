using System.Text;

namespace DupScout.Accuracy;

public static class MixedHaystack
{
    // per category: (references wanted, byte cap). A reference is taken whole (all its variants) or not at all.
    static readonly Dictionary<string, (int refs, long cap)> Plan = new()
    {
        ["images"] = (8, 70L << 20), ["videos"] = (2, 70L << 20), ["audio"] = (3, 40L << 20), ["documents"] = (4, 25L << 20), ["other"] = (6, 40L << 20),
    };

    /// <summary>All categories in one folder: a spread-out subset of references with all their variants, plus some extras of every category.</summary>
    public static void Build(GenContext ctx, Dictionary<string, CategoryPlan> plans, Dictionary<string, List<Entry>> entries)
    {
        foreach (var old in Directory.EnumerateFiles(ctx.Root.Manifests, "mixed-*.json")) { try { File.Delete(old); } catch { } }
        var chosen = new Dictionary<string, List<RefPlan>>();
        var mixed = new List<Entry>(); var mixedRel = new Dictionary<Entry, string>();
        string hay = ctx.Root.Haystack("mixed"); Directory.CreateDirectory(hay);
        long bytes = 0; int copied = 0;
        string Src(string cat, Entry e) => Path.Combine(ctx.Root.Haystack(plans[cat].Haystack), e.Rel.Replace('/', Path.DirectorySeparatorChar));
        bool Add(string cat, Entry e)
        {
            string from = Src(cat, e);
            string rel = DataRoot.HashedRelPath($"mixed|{cat}|{e.Rel}", Path.GetExtension(e.Rel));
            string to = Path.Combine(hay, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(to))
            {
                if (!ctx.Budget.TryReserve(new FileInfo(from).Length)) { ctx.Shortfalls.Add("mixed: budget reached"); return false; }
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(from, to, true); copied++;
            }
            mixed.Add(e); mixedRel[e] = rel; return true;
        }
        foreach (var (cat, (k, cap)) in Plan)
        {
            if (!plans.TryGetValue(cat, out var plan) || !entries.TryGetValue(cat, out var ents)) continue;
            var refs = plan.Refs.Where(r => ents.Any(e => e.OwnerId == r.Id)).ToList();
            if (refs.Count == 0) continue;
            long Size(RefPlan r) => ents.Where(e => e.OwnerId == r.Id).Sum(e => File.Exists(Src(cat, e)) ? new FileInfo(Src(cat, e)).Length : 0);
            // candidates in a spread-out order (every n-th reference first), taken while they fit the category cap
            var order = new List<RefPlan>(); int step = Math.Max(1, refs.Count / Math.Max(1, k));
            for (int off = 0; off < step; off++) for (int i = off; i < refs.Count; i += step) order.Add(refs[i]);
            var sel = new List<RefPlan>(); long used = 0;
            foreach (var r in order)
            {
                if (sel.Count >= k) break;
                long sz = Size(r);
                if (used + sz > cap) continue;
                sel.Add(r); used += sz;
            }
            if (sel.Count == 0) { ctx.Shortfalls.Add($"mixed: no {cat} reference fits the {cap >> 20} MB cap"); continue; }
            chosen[cat] = sel;
            var ids = sel.Select(r => r.Id).ToHashSet();
            foreach (var e in ents.Where(e => e.OwnerId != null && ids.Contains(e.OwnerId)).ToList()) { if (File.Exists(Src(cat, e)) && Add(cat, e)) bytes += new FileInfo(Src(cat, e)).Length; }
            long extraBytes = 0, extraCap = Math.Max(4L << 20, cap / 5);
            foreach (var e in ents.Where(e => e.OwnerId == null))
            {
                if (!File.Exists(Src(cat, e))) continue;
                long len = new FileInfo(Src(cat, e)).Length;
                if (extraBytes + len > extraCap) continue;
                if (Add(cat, e)) { extraBytes += len; bytes += len; }
            }
        }
        int pr = Materializer.Prune(hay, mixedRel.Values); if (pr > 0) Console.WriteLine($"   mixed: pruned {pr} stale files");
        foreach (var (cat, sel) in chosen)
        {
            var sub = new CategoryPlan { Category = cat };
            sub.Refs.AddRange(sel);
            var ms = ManifestBuilder.Build(ctx.Root, sub, mixed, "mixed", e => mixedRel[e]);
            ManifestBuilder.Write(ctx.Root, ms);
        }
        Console.WriteLine($"== mixed: {mixed.Count} files ({bytes / 1e6:F0} MB), {copied} newly copied, references: {string.Join(", ", chosen.Select(c => c.Key + "=" + c.Value.Count))}");
    }
}

public static class ManifestIndexWriter
{
    public static void Write(GenContext ctx, Dictionary<string, CategoryPlan> plans, Dictionary<string, List<Entry>> entries, List<ReferenceManifest> fixtures)
    {
        var root = ctx.Root;
        var all = new List<ReferenceManifest>();
        foreach (var f in Directory.EnumerateFiles(root.Manifests, "*.json").OrderBy(x => x, StringComparer.Ordinal))
        {
            if (Path.GetFileName(f).StartsWith("_")) continue;
            try { all.Add(ReferenceManifest.Load(f)); } catch { }
        }
        var idx = new ManifestIndex { GeneratedUtc = DateTime.UtcNow, Seed = ctx.Seed };
        foreach (var m in all)
            idx.References.Add(new IndexEntry { ReferenceId = m.ReferenceId, Category = m.Category, Haystack = m.Haystack, Manifest = "manifests/" + m.ReferenceId + ".json", ReferencePath = m.ReferencePath, Expected = m.Expected.Count, Negatives = m.Negatives.Count });
        foreach (var d in Directory.Exists(root.Haystacks) ? Directory.GetDirectories(root.Haystacks) : Array.Empty<string>())
            idx.HaystackFiles[Path.GetFileName(d)] = Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Count();
        idx.Shortfalls.AddRange(ctx.Shortfalls.Distinct().OrderBy(x => x, StringComparer.Ordinal));
        idx.Save(Path.Combine(root.Manifests, "_index.json"));

        var sb = new StringBuilder();
        sb.AppendLine("# DupScout reference-search ground truth");
        sb.AppendLine();
        sb.AppendLine($"Generated {idx.GeneratedUtc:yyyy-MM-dd HH:mm} UTC by `DupScout.Accuracy generate` (seed {ctx.Seed}). Deterministic and resumable; transformation parameters are recorded per reference in `variants\\<category>\\<referenceId>.json`.");
        sb.AppendLine();
        sb.AppendLine("Each `manifests\\<referenceId>.json` lists the reference, its haystack, the files that MUST be found (`expected`, with transform, weakest acceptable class `expectedMinClass` = 1..5 or `any`, and `support` = fully | best-effort | unsupported-expected-miss) and every other haystack file as a negative with its kind. Haystack files have hash names in nested folders; only manifests know their roles.");
        sb.AppendLine();
        sb.AppendLine("## Haystacks");
        sb.AppendLine();
        sb.AppendLine("| Haystack | Files | References | Expected | Negatives (summed over references) |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var (h, count) in idx.HaystackFiles.OrderBy(x => x.Key))
        {
            var refs = all.Where(m => m.Haystack == h).ToList();
            sb.AppendLine($"| {h} | {count} | {refs.Count} | {refs.Sum(r => r.Expected.Count)} | {refs.Sum(r => r.Negatives.Count)} |");
        }
        sb.AppendLine();
        sb.AppendLine("## Expected matches per category and transform");
        foreach (var grp in all.Where(m => m.Haystack != "mixed").GroupBy(m => m.Category).OrderBy(g => g.Key))
        {
            sb.AppendLine();
            sb.AppendLine($"### {grp.Key} ({grp.Count()} references)");
            sb.AppendLine();
            sb.AppendLine("| Transform | Cases | Weakest class | Label |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var t in grp.SelectMany(m => m.Expected).GroupBy(e => e.Transform).OrderBy(g => g.Key, StringComparer.Ordinal))
                sb.AppendLine($"| {t.Key} | {t.Count()} | {string.Join("/", t.Select(e => e.ExpectedMinClass).Distinct().OrderBy(x => x))} | {string.Join("/", t.Select(e => e.Support).Distinct())} |");
            sb.AppendLine();
            var kinds = grp.SelectMany(m => m.Negatives).GroupBy(n => n.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key}: {g.Count()}");
            sb.AppendLine("Negative judgments by kind (summed over references): " + string.Join(", ", kinds) + ".");
        }
        if (all.Any(m => m.Haystack == "mixed"))
        {
            sb.AppendLine();
            sb.AppendLine("### mixed haystack");
            sb.AppendLine();
            sb.AppendLine("Manifests named `mixed-<id>.json` score the same references against the all-categories folder (cross-category files are negatives of kind `other-category`).");
        }
        sb.AppendLine();
        sb.AppendLine("## Not generated / shortfalls");
        sb.AppendLine();
        if (idx.Shortfalls.Count == 0) sb.AppendLine("None.");
        foreach (var s in idx.Shortfalls) sb.AppendLine("- " + s);
        sb.AppendLine();
        sb.AppendLine("## Storage");
        sb.AppendLine();
        sb.AppendLine("```");
        sb.AppendLine(ctx.Budget.Report());
        sb.AppendLine("```");
        File.WriteAllText(Path.Combine(root.Manifests, "MANIFEST.md"), sb.ToString());
    }
}
