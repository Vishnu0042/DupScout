using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DupScout.Accuracy;

// ================= plan model =================

/// <summary>One file derived from (or planted next to) a reference. Expected=false makes it a decoy negative owned by the reference.</summary>
public sealed class VariantSpec
{
    public string Transform { get; init; } = "";
    public string Ext { get; init; } = "";                 // with dot
    public string Support { get; init; } = Accuracy.Support.Fully;
    public string MinClass { get; init; } = "any";
    public bool Expected { get; init; } = true;
    public string? NegKind { get; init; }
    public string Params { get; init; } = "";
    /// <summary>Writes the file at the given path. Must throw or return false on failure.</summary>
    public Func<string, bool>? Make { get; init; }
}

public sealed class RefPlan
{
    public string Id { get; init; } = "";
    public string Category { get; init; } = "";
    public string ReferencePath { get; init; } = "";
    public string? Subject { get; init; }                  // same-subject group (landmark, author, film, artist...)
    public List<VariantSpec> Variants { get; } = new();
}

/// <summary>A haystack file not derived from a reference (other photos, other books ...): negative for every reference.</summary>
public sealed class ExtraNeg
{
    public string Key { get; init; } = "";
    public string Ext { get; init; } = "";
    public string? Subject { get; init; }
    public string Kind { get; init; } = NegKind.Unrelated;
    public Func<string, bool> Make { get; init; } = _ => false;
}

public sealed class CategoryPlan
{
    public string Category { get; init; } = "";
    public string Haystack => Category;
    public List<RefPlan> Refs { get; } = new();
    public List<ExtraNeg> Extras { get; } = new();
}

/// <summary>A planned file that exists on disk in a haystack.</summary>
public sealed class Entry
{
    public string Category { get; init; } = "";
    public string Rel { get; init; } = "";                 // forward slashes
    public string? OwnerId { get; init; }                  // null for extras
    public string Transform { get; init; } = "";
    public bool Expected { get; init; }
    public string Support { get; init; } = Accuracy.Support.Fully;
    public string MinClass { get; init; } = "any";
    public string? OwnerNegKind { get; init; }             // kind of this file for its owner when not Expected
    public string? Subject { get; init; }
    public string Kind { get; init; } = NegKind.Unrelated; // kind for everybody else
}

// ================= context & tools =================

public sealed class GenContext
{
    public DataRoot Root { get; }
    public Budget Budget { get; }
    public int Seed { get; }
    public Tools Tools { get; }
    public ConcurrentBag<string> Shortfalls { get; } = new();
    public ConcurrentDictionary<string, int> Counters { get; } = new();
    public int Parallelism { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
    public Action<string> Log { get; set; } = Console.WriteLine;

    public GenContext(DataRoot root, Budget budget, int seed = 20260401) { Root = root; Budget = budget; Seed = seed; Tools = Tools.Discover(); }
    public void Count(string key) => Counters.AddOrUpdate(key, 1, (_, v) => v + 1);
    public string TempFile(string ext) { var d = Path.Combine(Root.Generated, "tmp"); Directory.CreateDirectory(d); return Path.Combine(d, Guid.NewGuid().ToString("N") + ext); }
}

public sealed class Tools
{
    public string? Ffmpeg { get; init; }
    public string? Ffprobe { get; init; }
    public string? SevenZip { get; init; }
    public string? Dotnet { get; init; }
    public HashSet<string> Encoders { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public static Tools Discover()
    {
        string? Find(string exe)
        {
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            { try { var p = Path.Combine(d.Trim().Trim('"'), exe); if (File.Exists(p)) return p; } catch { } }
            return null;
        }
        var ff = Find("ffmpeg.exe");
        var enc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ff != null)
        {
            var (code, o) = Proc.Run(ff, new[] { "-hide_banner", "-encoders" }, 30_000);
            foreach (var line in o.Split('\n')) { var t = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries); if (t.Length >= 2 && t[0].Length == 6 && (t[0][0] == 'V' || t[0][0] == 'A')) enc.Add(t[1]); }
        }
        var sz = @"C:\Program Files\7-Zip\7z.exe";
        string? dotnet = null;
        var cands = new List<string>();
        var dn = Environment.GetEnvironmentVariable("DOTNET_ROOT"); if (!string.IsNullOrEmpty(dn)) cands.Add(Path.Combine(dn, "dotnet.exe"));
        cands.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet-sdk", "dotnet.exe"));
        var onPath = Find("dotnet.exe"); if (onPath != null) cands.Add(onPath);
        foreach (var c in cands)
        {
            if (!File.Exists(c)) continue;
            try { var (code, o) = Proc.Run(c, new[] { "--list-sdks" }, 30_000); if (code == 0 && o.Trim().Length > 0) { dotnet = c; break; } } catch { }
        }
        return new Tools { Ffmpeg = ff, Ffprobe = Find("ffprobe.exe"), SevenZip = File.Exists(sz) ? sz : null, Dotnet = dotnet, Encoders = enc };
    }

    public bool Has(string encoder) => Encoders.Contains(encoder);

    /// <summary>Runs ffmpeg quietly; throws with the stderr tail on failure.</summary>
    public void RunFfmpeg(params string[] args)
    {
        if (Ffmpeg == null) throw new InvalidOperationException("ffmpeg not found");
        var all = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostdin" };
        all.AddRange(args);
        var (code, o) = Proc.Run(Ffmpeg, all, 600_000);
        if (code != 0) throw new InvalidOperationException("ffmpeg failed (" + code + "): " + (o.Length > 400 ? o[^400..] : o));
    }

    public double? ProbeDuration(string path)
    {
        if (Ffprobe == null) return null;
        var (code, o) = Proc.Run(Ffprobe, new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", path }, 60_000);
        return code == 0 && double.TryParse(o.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
    }
}

public static class Proc
{
    public static (int code, string output) Run(string exe, IEnumerable<string> args, int timeoutMs, string? workDir = null)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        if (workDir != null) psi.WorkingDirectory = workDir;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var sb = new StringBuilder(); var gate = new object();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (gate) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (gate) sb.AppendLine(e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (-1, sb + "\n(timeout)"); }
        p.WaitForExit();
        return (p.ExitCode, sb.ToString());
    }
}

// ================= source catalogue =================

public sealed class SourceFile
{
    public string Path { get; init; } = "";
    public string Rel { get; init; } = "";        // relative to the test-data root, forward slashes
    public string Category { get; init; } = "";
    public string Ext { get; init; } = "";
    public long Size { get; init; }
    public string Sha256 { get; set; } = "";
    public string? Set { get; set; }
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
}

public sealed class SourceCatalog
{
    public List<SourceFile> Files { get; } = new();
    public List<string> Notes { get; } = new();

    public IEnumerable<SourceFile> Of(string category) => Files.Where(f => f.Category == category);

    public static SourceCatalog Load(DataRoot root, string[]? categories = null)
    {
        var cat = new SourceCatalog();
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);    // rel -> sha256 from SOURCES.json
        var sj = new[] { System.IO.Path.Combine(root.Root, "SOURCES.json"), System.IO.Path.Combine(root.Sources, "SOURCES.json") }.FirstOrDefault(File.Exists);
        if (sj != null) { try { CollectShas(JsonDocument.Parse(File.ReadAllText(sj)).RootElement, known); } catch (Exception e) { cat.Notes.Add("SOURCES.json unreadable: " + e.Message); } }
        foreach (var c in categories ?? DataRoot.Categories)
        {
            var dir = System.IO.Path.Combine(root.Sources, c);
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
            {
                var fi = new FileInfo(f);
                if (fi.Length == 0) continue;
                var rel = DataRoot.Norm(System.IO.Path.GetRelativePath(root.Root, f));
                cat.Files.Add(new SourceFile { Path = f, Rel = rel, Category = c, Ext = fi.Extension.ToLowerInvariant(), Size = fi.Length, Sha256 = known.GetValueOrDefault(rel) ?? "" });
            }
        }
        // sets: SIMILAR-SETS.json { groups: [ { groupId, category, kind, memberIds } ] } (testdata root or sources\)
        string? FindJson(string name) => new[] { System.IO.Path.Combine(root.Root, name), System.IO.Path.Combine(root.Sources, name) }.FirstOrDefault(File.Exists);
        var sets = FindJson("SIMILAR-SETS.json");
        if (sets != null)
        {
            try
            {
                var byRel = cat.Files.ToDictionary(f => f.Rel, f => f, StringComparer.OrdinalIgnoreCase);
                using var doc = JsonDocument.Parse(File.ReadAllText(sets));
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("groups", out var groups))
                {
                    var drop = new HashSet<SourceFile>();
                    foreach (var g in groups.EnumerateArray())
                    {
                        string id = g.TryGetProperty("groupId", out var gi) ? gi.GetString() ?? "" : "";
                        string kind = g.TryGetProperty("kind", out var gk) ? gk.GetString() ?? "" : "";
                        if (!g.TryGetProperty("memberIds", out var mids)) continue;
                        var members = mids.EnumerateArray().Select(m => m.GetString() ?? "").Where(byRel.ContainsKey).Select(m => byRel[m]).ToList();
                        if (members.Count < 2) continue;
                        if (kind.Contains("same-content") || kind.Contains("different-encode"))
                        {   // the same content in several renditions: only one is used, the others would make true matches look like false positives
                            foreach (var extra in members.OrderByDescending(m => m.Ext == ".txt" ? 1 : 0).ThenByDescending(m => m.Size).Skip(1)) drop.Add(extra);
                            cat.Notes.Add($"group {id}: kept 1 of {members.Count} equivalent renditions");
                        }
                        else foreach (var m in members) m.Set = (kind.StartsWith("visually-similar") ? "lookalike:" : "") + id;
                    }
                    cat.Files.RemoveAll(drop.Contains);
                }
                else { int n = 0; CollectSets(doc.RootElement, "set", byRel, cat.Files, ref n); }
            }
            catch (Exception e) { cat.Notes.Add("SIMILAR-SETS.json unreadable: " + e.Message); }
        }
        // fallback sets: sources/<category>/<dataset>/<subdir>/file => the subdir is one subject (a landmark, an audiobook ...); flat datasets stay unset
        foreach (var f in cat.Files.Where(f => f.Set == null))
        {
            var parts = f.Rel.Split('/');   // sources, category, dataset, subdir, file
            if (parts.Length >= 5 && !parts[2].Contains("mixed") && !parts[2].Contains("native")) f.Set = "dir:" + parts[2] + "/" + parts[3];   // mixed-topic / per-format folders are not one subject
        }
        // sha + dedupe (identical bytes must not appear as negatives of each other)
        Parallel.ForEach(cat.Files.Where(f => f.Sha256.Length != 64), new ParallelOptions { MaxDegreeOfParallelism = 4 }, f => { try { f.Sha256 = DataRoot.Sha256File(f.Path); } catch (IOException) { f.Sha256 = ""; } });
        int unreadable = cat.Files.RemoveAll(f => f.Sha256.Length != 64);
        if (unreadable > 0) cat.Notes.Add($"{unreadable} source file(s) could not be read (still being written?) and were skipped");
        var seen = new HashSet<string>();
        cat.Files.RemoveAll(f => !seen.Add(f.Sha256.ToLowerInvariant()));
        return cat;
    }

    static void CollectShas(JsonElement e, Dictionary<string, string> map)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String && e.TryGetProperty("sha256", out var h) && h.ValueKind == JsonValueKind.String)
                map[DataRoot.Norm(p.GetString()!).TrimStart('/')] = h.GetString()!.ToLowerInvariant();
            foreach (var pr in e.EnumerateObject()) CollectShas(pr.Value, map);
        }
        else if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) CollectShas(x, map);
    }

    /// <summary>Generic walk: any array whose elements resolve to >= 2 known source files is a same-subject set.</summary>
    static void CollectSets(JsonElement e, string name, Dictionary<string, SourceFile> byRel, List<SourceFile> all, ref int counter)
    {
        SourceFile? Resolve(string s)
        {
            s = DataRoot.Norm(s).TrimStart('/');
            if (byRel.TryGetValue(s, out var f)) return f;
            return all.FirstOrDefault(x => x.Rel.EndsWith("/" + s, StringComparison.OrdinalIgnoreCase) || s.EndsWith(x.Rel, StringComparison.OrdinalIgnoreCase));
        }
        if (e.ValueKind == JsonValueKind.Array)
        {
            var members = new List<SourceFile>();
            foreach (var x in e.EnumerateArray())
            {
                string? s = x.ValueKind == JsonValueKind.String ? x.GetString() : x.ValueKind == JsonValueKind.Object && x.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                var f = s == null ? null : Resolve(s);
                if (f != null) members.Add(f);
            }
            if (members.Count >= 2) { counter++; foreach (var m in members) m.Set ??= name + "#" + counter; return; }
            foreach (var x in e.EnumerateArray()) CollectSets(x, name, byRel, all, ref counter);
        }
        else if (e.ValueKind == JsonValueKind.Object)
        {
            string nm = name;
            foreach (var key in new[] { "id", "name", "setId", "subject" })
                if (e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String) { nm = v.GetString()!; break; }
            foreach (var pr in e.EnumerateObject())
                CollectSets(pr.Value, pr.Value.ValueKind == JsonValueKind.Array && !new[] { "files", "members", "paths", "items", "images" }.Contains(pr.Name) ? pr.Name : nm, byRel, all, ref counter);
        }
    }
}

// ================= materialisation =================

public static class Materializer
{
    public static string HaystackPath(DataRoot root, string haystack, string key, string ext) =>
        Path.Combine(root.Haystack(haystack), DataRoot.HashedRelPath(key, ext).Replace('/', Path.DirectorySeparatorChar));

    public static string VariantKey(string category, RefPlan rp, string transform)
    {
        long size = 0; try { size = new FileInfo(rp.ReferencePath).Length; } catch { }
        return $"{category}|{rp.Id}|{Path.GetFileName(rp.ReferencePath)}|{size}|{transform}";   // file name + size keep keys stable when ids shift between runs
    }

    /// <summary>Deletes files in a haystack that no plan entry claims (leftovers of earlier plans); everything there is harness-owned.</summary>
    public static int Prune(string haystackDir, IEnumerable<string> keepRel)
    {
        if (!Directory.Exists(haystackDir)) return 0;
        var keep = new HashSet<string>(keepRel.Select(DataRoot.Norm), StringComparer.OrdinalIgnoreCase); int n = 0;
        foreach (var f in Directory.EnumerateFiles(haystackDir, "*", SearchOption.AllDirectories).ToList())
            if (!keep.Contains(DataRoot.Norm(Path.GetRelativePath(haystackDir, f)))) { try { File.Delete(f); n++; } catch { } }
        return n;
    }

    public static IEnumerable<string> PlannedRels(CategoryPlan plan) =>
        plan.Refs.SelectMany(rp => rp.Variants.Select(v => DataRoot.HashedRelPath(VariantKey(plan.Category, rp, v.Transform), v.Ext)))
            .Concat(plan.Extras.Select(x => DataRoot.HashedRelPath(ExtraKey(plan.Category, x.Key), x.Ext)));
    public static string ExtraKey(string category, string key) => $"{category}|extra|{key}";

    /// <summary>Creates every missing file of the plan (resumable). Returns the entries that exist afterwards.</summary>
    public static List<Entry> Generate(GenContext ctx, CategoryPlan plan, Action<string>? progress = null)
    {
        int done = 0, total = plan.Refs.Count;
        Parallel.ForEach(plan.Refs, new ParallelOptions { MaxDegreeOfParallelism = ctx.Parallelism }, rp =>
        {
            var records = new List<object>();
            foreach (var v in rp.Variants)
            {
                var dest = HaystackPath(ctx.Root, plan.Haystack, VariantKey(plan.Category, rp, v.Transform), v.Ext);
                string status = MakeOne(ctx, dest, v.Make, $"{plan.Category}/{rp.Id}/{v.Transform}");
                if (v.Expected && v.MinClass != "1" && File.Exists(dest) && SameBytes(rp.ReferencePath, dest))
                {   // a "transformed" file that is byte-identical to the reference would be an exact copy mislabelled as something else
                    File.Delete(dest); status = "identical-to-reference";
                    ctx.Shortfalls.Add($"{plan.Category}/{rp.Id}/{v.Transform}: dropped, the transform produced a byte-identical copy of the reference");
                }
                records.Add(new { transform = v.Transform, ext = v.Ext, rel = DataRoot.Norm(Path.GetRelativePath(ctx.Root.Haystack(plan.Haystack), dest)), expected = v.Expected, support = v.Support, minClass = v.MinClass, negKind = v.NegKind, parameters = v.Params, status });
            }
            var dir = Path.Combine(ctx.Root.Variants, plan.Category); Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, rp.Id + ".json"), JsonSerializer.Serialize(new { referenceId = rp.Id, reference = rp.ReferencePath, subject = rp.Subject, seed = ctx.Seed, variants = records }, ReferenceManifest.Json));
            int d = Interlocked.Increment(ref done);
            progress?.Invoke($"{plan.Category}: {d}/{total} references");
        });
        foreach (var x in plan.Extras)
            MakeOne(ctx, HaystackPath(ctx.Root, plan.Haystack, ExtraKey(plan.Category, x.Key), x.Ext), x.Make, $"{plan.Category}/extra/{x.Key}");
        return Existing(ctx.Root, plan);
    }

    static bool SameBytes(string a, string b)
    {
        try
        {
            if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
            return DataRoot.Sha256File(a) == DataRoot.Sha256File(b);
        }
        catch { return false; }
    }

    static string MakeOne(GenContext ctx, string dest, Func<string, bool>? make, string label)
    {
        if (File.Exists(dest) && new FileInfo(dest).Length > 0) { ctx.Count("skipped-existing"); return "existing"; }
        if (make == null) { ctx.Shortfalls.Add(label + ": no generator"); return "no-generator"; }
        var tmp = ctx.TempFile(Path.GetExtension(dest));
        try
        {
            if (!make(tmp) || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) throw new InvalidOperationException("generator produced no output");
            long len = new FileInfo(tmp).Length;
            if (!ctx.Budget.TryReserve(len)) { File.Delete(tmp); ctx.Shortfalls.Add($"{label}: skipped, would exceed the disk budget"); return "budget"; }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Move(tmp, dest, true);
            ctx.Count("created");
            return "created";
        }
        catch (Exception e)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            ctx.Shortfalls.Add($"{label}: {e.GetType().Name}: {(e.Message.Length > 160 ? e.Message[..160] : e.Message)}");
            ctx.Count("failed");
            return "failed";
        }
    }

    /// <summary>Entries of the plan that exist on disk (no generation).</summary>
    public static List<Entry> Existing(DataRoot root, CategoryPlan plan)
    {
        var list = new List<Entry>();
        string hay = root.Haystack(plan.Haystack);
        foreach (var rp in plan.Refs)
            foreach (var v in rp.Variants)
            {
                var rel = DataRoot.HashedRelPath(VariantKey(plan.Category, rp, v.Transform), v.Ext);
                var p = Path.Combine(hay, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(p) || new FileInfo(p).Length == 0) continue;
                list.Add(new Entry { Category = plan.Category, Rel = rel, OwnerId = rp.Id, Transform = v.Transform, Expected = v.Expected, Support = v.Support, MinClass = v.MinClass, OwnerNegKind = v.NegKind, Subject = rp.Subject, Kind = rp.Subject != null && v.Expected ? (rp.Subject.StartsWith("lookalike:") ? NegKind.Lookalike : NegKind.SameSubject) : NegKind.Unrelated });
            }
        foreach (var x in plan.Extras)
        {
            var rel = DataRoot.HashedRelPath(ExtraKey(plan.Category, x.Key), x.Ext);
            var p = Path.Combine(hay, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(p) || new FileInfo(p).Length == 0) continue;
            list.Add(new Entry { Category = plan.Category, Rel = rel, OwnerId = null, Transform = "extra-negative", Expected = false, Subject = x.Subject, Kind = x.Kind, OwnerNegKind = x.Kind });
        }
        return list;
    }
}

// ================= manifests =================

public static class ManifestBuilder
{
    /// <summary>Manifests for every reference of a plan against a set of haystack entries (category haystack or mixed).</summary>
    public static List<ReferenceManifest> Build(DataRoot root, CategoryPlan plan, IReadOnlyList<Entry> haystackEntries, string haystackName, Func<Entry, string> relInHaystack, IEnumerable<string>? onlyRefs = null)
    {
        var result = new List<ReferenceManifest>();
        var only = onlyRefs?.ToHashSet();
        foreach (var rp in plan.Refs)
        {
            if (only != null && !only.Contains(rp.Id)) continue;
            var m = new ReferenceManifest { ReferenceId = (haystackName == plan.Haystack ? "" : haystackName + "-") + rp.Id, ReferencePath = rp.ReferencePath, Category = plan.Category, Haystack = haystackName };
            foreach (var e in haystackEntries)
            {
                var rel = DataRoot.Norm(relInHaystack(e));
                if (e.OwnerId == rp.Id && e.Category == rp.Category)
                {
                    if (e.Expected) m.Expected.Add(new ExpectedItem { RelPath = rel, Transform = e.Transform, ExpectedMinClass = e.MinClass, Support = e.Support });
                    else m.Negatives.Add(new NegativeItem { RelPath = rel, Kind = e.OwnerNegKind ?? NegKind.Unrelated });
                    continue;
                }
                string kind;
                if (e.Category != rp.Category) kind = NegKind.CrossCategory;
                else if (rp.Subject != null && e.Subject != null && e.Subject == rp.Subject) kind = rp.Subject.StartsWith("lookalike:") ? NegKind.Lookalike : NegKind.SameSubject;
                else kind = e.OwnerId == null ? e.Kind : NegKind.Unrelated;
                m.Negatives.Add(new NegativeItem { RelPath = rel, Kind = kind });
            }
            result.Add(m);
        }
        return result;
    }

    public static void Write(DataRoot root, IEnumerable<ReferenceManifest> manifests)
    {
        Directory.CreateDirectory(root.Manifests);
        foreach (var m in manifests) File.WriteAllText(root.ManifestPath(m.ReferenceId), m.ToJson());
    }
}
