using DupScout.Accuracy;
using DupScout.Core.Models;
using DupScout.Core.Search;

namespace DupScout.Tests.AccuracyHarness;

public class ManifestTests
{
    [Fact]
    public void RoundTrip_AndFlexibleExpectedMinClass()
    {
        var m = new ReferenceManifest { ReferenceId = "x", ReferencePath = @"C:\r.png", Category = "images", Haystack = "images" };
        m.Expected.Add(new ExpectedItem { RelPath = "a/1.png", Transform = "t", ExpectedMinClass = "3" });
        m.Expected.Add(new ExpectedItem { RelPath = "a/2.png", Transform = "t", ExpectedMinClass = "any", Support = Support.ExpectedMiss });
        m.Negatives.Add(new NegativeItem { RelPath = "n.png", Kind = NegKind.SameSize });
        var json = m.ToJson();
        Assert.Contains("\"expectedMinClass\": 3", json);          // numbers stay numbers
        Assert.Contains("\"expectedMinClass\": \"any\"", json);
        var back = ReferenceManifest.Parse(json);
        Assert.Equal(3, back.Expected[0].MaxClass);
        Assert.Equal(5, back.Expected[1].MaxClass);
        Assert.Equal(Support.ExpectedMiss, back.Expected[1].Support);
        Assert.Equal(NegKind.SameSize, back.Negatives[0].Kind);
        Assert.Empty(back.Validate());
        // string form of a number is accepted as well
        var alt = ReferenceManifest.Parse("{\"referenceId\":\"y\",\"referencePath\":\"p\",\"haystack\":\"h\",\"expected\":[{\"relPath\":\"a\",\"transform\":\"t\",\"expectedMinClass\":\"2\",\"support\":\"fully\"}],\"negatives\":[]}");
        Assert.Equal(2, alt.Expected[0].MaxClass);
    }

    [Fact]
    public void Validate_FindsProblems()
    {
        var m = new ReferenceManifest { ReferenceId = "x", ReferencePath = "p", Haystack = "h" };
        m.Expected.Add(new ExpectedItem { RelPath = "a", Transform = "t", ExpectedMinClass = "9" });
        m.Expected.Add(new ExpectedItem { RelPath = "A", Transform = "t", Support = "bogus" });
        m.Negatives.Add(new NegativeItem { RelPath = "a\\" });
        var errs = m.Validate();
        Assert.Contains(errs, e => e.Contains("expectedMinClass"));
        Assert.Contains(errs, e => e.Contains("support"));
        Assert.Contains(errs, e => e.Contains("duplicate"));
    }
}

public class GenerationTests
{
    [Fact]
    public void HashedPaths_AreDeterministic_AndLeakNothing()
    {
        var a = DataRoot.HashedRelPath("images|img-001|crop-center-80", ".jpg");
        Assert.Equal(a, DataRoot.HashedRelPath("images|img-001|crop-center-80", ".jpg"));
        Assert.NotEqual(a, DataRoot.HashedRelPath("images|img-001|crop-center-70", ".jpg"));
        Assert.DoesNotContain("crop", a); Assert.DoesNotContain("img", a);
        Assert.Matches(@"^[0-9a-f]{2}/[0-9a-f]{2}/[0-9a-f]{20}\.jpg$", a);
    }

    [Fact]
    public void Decoys_HaveTheDocumentedShape()
    {
        var src = Rnd.Bytes(1, 300_000);
        var same = Decoys.SameSize(src, 5, false);
        Assert.Equal(src.Length, same.Length); Assert.False(same.AsSpan().SequenceEqual(src));
        Assert.True(same.AsSpan(0, 8).SequenceEqual(src.AsSpan(0, 8)));                     // magic bytes survive
        var ht = Decoys.SameHeadTail(src, 5, 65536);
        Assert.True(ht.AsSpan(0, 65536).SequenceEqual(src.AsSpan(0, 65536)));
        Assert.True(ht.AsSpan(src.Length - 65536).SequenceEqual(src.AsSpan(src.Length - 65536)));
        Assert.False(ht.AsSpan().SequenceEqual(src));
        var one = Decoys.OneByte(src, 0.37);
        Assert.Equal(1, Enumerable.Range(0, src.Length).Count(i => src[i] != one[i]));
        var text = System.Text.Encoding.UTF8.GetBytes(string.Join(" ", Enumerable.Range(0, 500).Select(i => "word" + i)));
        var td = Decoys.SameSize(text, 3, true);
        Assert.Equal(text.Length, td.Length); Assert.False(td.AsSpan().SequenceEqual(text));
        Assert.All(td, b => Assert.True(b == ' ' || b is >= (byte)'0' and <= (byte)'9' || b is >= (byte)'a' and <= (byte)'z'));
    }

    [Fact]
    public void Rnd_IsDeterministicAndSpread()
    {
        Assert.True(Rnd.Bytes(7, 1000).AsSpan().SequenceEqual(Rnd.Bytes(7, 1000)));
        Assert.False(Rnd.Bytes(7, 1000).AsSpan().SequenceEqual(Rnd.Bytes(8, 1000)));
        Assert.True(Rnd.Bytes(7, 100_000).Distinct().Count() > 250);
    }

    [Fact]
    public void Budget_RefusesWhatDoesNotFit()
    {
        using var t = new HarnessTemp();
        var root = new DataRoot(t.Path);
        Directory.CreateDirectory(root.Haystacks); File.WriteAllBytes(Path.Combine(root.Haystacks, "x.bin"), new byte[1000]);
        var b = new Budget(root, 3000 / 1073741824.0);          // 3000 bytes in total for the harness
        Assert.Equal(1000, b.OwnedBytes);
        Assert.True(b.TryReserve(1500));
        Assert.False(b.TryReserve(1000));
        Assert.Equal(1, b.Refused);
        Assert.True(b.CanAdd(500));
        b.Release(1500);
        Assert.True(b.TryReserve(1900));
    }

    static CategoryPlan TinyPlan(string subjectA = "s", string subjectB = "s")
    {
        var plan = new CategoryPlan { Category = "images" };
        var dir = Path.Combine(Path.GetTempPath(), "dupscout-acc-ref-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        foreach (var (id, subj, seed) in new[] { ("img-001", subjectA, 1), ("img-002", subjectB, 2) })
        {
            var refPath = Path.Combine(dir, id + ".png"); File.WriteAllBytes(refPath, Rnd.Bytes((ulong)seed, 500));
            var rp = new RefPlan { Id = id, Category = "images", ReferencePath = refPath, Subject = subj };
            rp.Variants.Add(new VariantSpec { Transform = "exact-copy", Ext = ".png", MinClass = "1", Make = d => { File.Copy(refPath, d, true); return true; } });
            rp.Variants.Add(new VariantSpec { Transform = "flip", Ext = ".png", MinClass = "3", Support = Support.BestEffort, Make = d => { File.WriteAllBytes(d, Rnd.Bytes((ulong)seed + 50, 400)); return true; } });
            rp.Variants.Add(new VariantSpec { Transform = "decoy", Ext = ".png", Expected = false, NegKind = NegKind.SameSize, Make = d => { File.WriteAllBytes(d, Rnd.Bytes((ulong)seed + 90, 500)); return true; } });
            rp.Variants.Add(new VariantSpec { Transform = "broken", Ext = ".png", Make = d => throw new InvalidOperationException("boom") });
            plan.Refs.Add(rp);
        }
        plan.Extras.Add(new ExtraNeg { Key = "other", Ext = ".png", Subject = "s", Kind = NegKind.SameSubject, Make = d => { File.WriteAllBytes(d, Rnd.Bytes(99, 300)); return true; } });
        return plan;
    }

    [Fact]
    public void Materializer_IsIdempotent_RecordsFailures_AndBuildsManifests()
    {
        using var t = new HarnessTemp();
        var root = new DataRoot(t.Path);
        var ctx = new GenContext(root, new Budget(root, 1.0)) { Log = _ => { } };
        var plan = TinyPlan();
        var entries = Materializer.Generate(ctx, plan);
        Assert.Equal(2 * 3 + 1, entries.Count);                                 // 'broken' variants failed
        Assert.Equal(7, ctx.Counters["created"]); Assert.Equal(2, ctx.Counters["failed"]);
        Assert.Contains(ctx.Shortfalls, s => s.Contains("boom"));
        // second run creates nothing
        var ctx2 = new GenContext(root, new Budget(root, 1.0)) { Log = _ => { } };
        var again = Materializer.Generate(ctx2, plan);
        Assert.Equal(entries.Count, again.Count);
        Assert.False(ctx2.Counters.ContainsKey("created") && ctx2.Counters["created"] > 0 && ctx2.Counters["created"] != 2);   // only the previously failed ones are retried
        Assert.Equal(7, ctx2.Counters["skipped-existing"]);
        // variant parameter record exists
        Assert.True(File.Exists(Path.Combine(root.Variants, "images", "img-001.json")));
        // no stale files
        Assert.Equal(0, Materializer.Prune(root.Haystack("images"), Materializer.PlannedRels(plan)));

        var ms = ManifestBuilder.Build(root, plan, entries, "images", e => e.Rel);
        var m1 = ms.Single(m => m.ReferenceId == "img-001");
        Assert.Equal(new[] { "exact-copy", "flip" }, m1.Expected.Select(e => e.Transform).OrderBy(x => x).ToArray());
        Assert.Equal("1", m1.Expected.First(e => e.Transform == "exact-copy").ExpectedMinClass);
        Assert.Equal(Support.BestEffort, m1.Expected.First(e => e.Transform == "flip").Support);
        Assert.Equal(1 + 3 + 1, m1.Negatives.Count);                            // own decoy + other reference's 3 files + extra
        Assert.Equal(NegKind.SameSize, m1.Negatives.Count(n => n.Kind == NegKind.SameSize) > 0 ? NegKind.SameSize : "");
        Assert.True(m1.Negatives.Count(n => n.Kind == NegKind.SameSubject) >= 3);   // both references share subject "s"
        Assert.Empty(m1.Validate());
        Assert.DoesNotContain(m1.Expected, e => m1.Negatives.Any(n => n.RelPath == e.RelPath));
        foreach (var e in m1.Expected) Assert.True(File.Exists(Path.Combine(root.Haystack("images"), e.RelPath)));
    }

    [Fact]
    public void Materializer_Prunes_StaleFiles_AndKeysSurviveIdShifts()
    {
        using var t = new HarnessTemp();
        var root = new DataRoot(t.Path);
        var ctx = new GenContext(root, new Budget(root, 1.0)) { Log = _ => { } };
        var plan = TinyPlan();
        Materializer.Generate(ctx, plan);
        var stale = Path.Combine(root.Haystack("images"), "zz", "zz", "stale.png"); Directory.CreateDirectory(Path.GetDirectoryName(stale)!); File.WriteAllBytes(stale, new byte[10]);
        Assert.Equal(1, Materializer.Prune(root.Haystack("images"), Materializer.PlannedRels(plan)));
        Assert.False(File.Exists(stale));
        var rp = plan.Refs[0];
        var k1 = Materializer.VariantKey("images", rp, "flip");
        var other = new RefPlan { Id = "img-099", Category = "images", ReferencePath = rp.ReferencePath };
        Assert.NotEqual(k1, Materializer.VariantKey("images", other, "flip"));      // id is part of the key ...
        Assert.Contains(Path.GetFileName(rp.ReferencePath), k1);                    // ... and so is the reference file name
    }

    [Fact]
    public void MixedKinds_CrossCategoryNegatives()
    {
        using var t = new HarnessTemp();
        var root = new DataRoot(t.Path);
        var plan = TinyPlan("a", "b");
        var entries = new List<Entry>
        {
            new() { Category = "images", Rel = "x/1.png", OwnerId = "img-001", Transform = "exact-copy", Expected = true, MinClass = "1" },
            new() { Category = "audio", Rel = "x/2.mp3", OwnerId = "aud-01", Transform = "exact-copy", Expected = true, MinClass = "1", Subject = "a" },
            new() { Category = "images", Rel = "x/3.png", OwnerId = "img-002", Transform = "exact-copy", Expected = true, MinClass = "1", Subject = "b", Kind = NegKind.SameSubject },
        };
        var ms = ManifestBuilder.Build(root, plan, entries, "mixed", e => "m/" + e.Rel, new[] { "img-001" });
        var m = Assert.Single(ms);
        Assert.Equal("mixed-img-001", m.ReferenceId);
        Assert.Equal("m/x/1.png", m.Expected.Single().RelPath);
        Assert.Contains(m.Negatives, n => n.RelPath == "m/x/2.mp3" && n.Kind == NegKind.CrossCategory);
        Assert.Contains(m.Negatives, n => n.RelPath == "m/x/3.png" && n.Kind == NegKind.Unrelated);   // different subject
    }
}

public class EvaluatorTests
{
    [Fact]
    public async Task Sha256StandIn_ProvesTheHarnessMath_EndToEnd()
    {
        using var t = new HarnessTemp();
        var root = new DataRoot(t.Path);
        Directory.CreateDirectory(root.Manifests);
        var hay = root.Haystack("images"); Directory.CreateDirectory(Path.Combine(hay, "a")); Directory.CreateDirectory(Path.Combine(hay, "b"));
        var refPath = t.Combine("ref.bin"); var bytes = Rnd.Bytes(1, 5000); File.WriteAllBytes(refPath, bytes);
        File.WriteAllBytes(Path.Combine(hay, "a", "copy1.bin"), bytes);
        File.WriteAllBytes(Path.Combine(hay, "a", "copy2.dat"), bytes);
        File.WriteAllBytes(Path.Combine(hay, "b", "decoy.bin"), Decoys.SameSize(bytes, 1, false));
        File.WriteAllBytes(Path.Combine(hay, "b", "oneByte.bin"), Decoys.OneByte(bytes, 0.5));
        File.WriteAllBytes(Path.Combine(hay, "b", "other.bin"), Rnd.Bytes(2, 777));
        var m = new ReferenceManifest { ReferenceId = "r1", ReferencePath = refPath, Category = "images", Haystack = "images" };
        m.Expected.Add(new ExpectedItem { RelPath = "a/copy1.bin", Transform = "exact-copy", ExpectedMinClass = "1" });
        m.Expected.Add(new ExpectedItem { RelPath = "a/copy2.dat", Transform = "renamed-copy", ExpectedMinClass = "1" });
        m.Expected.Add(new ExpectedItem { RelPath = "b/missing.bin", Transform = "jpeg-q90", ExpectedMinClass = "2" });     // brute force cannot find it -> FN
        m.Negatives.Add(new NegativeItem { RelPath = "b/decoy.bin", Kind = NegKind.SameSize });
        m.Negatives.Add(new NegativeItem { RelPath = "b/oneByte.bin", Kind = NegKind.OneByte });
        m.Negatives.Add(new NegativeItem { RelPath = "b/other.bin", Kind = NegKind.Unrelated });
        File.WriteAllText(root.ManifestPath("r1"), m.ToJson());

        var res = await new Evaluator(root, SearchFactories.Sha256Only()) { Log = _ => { } }.RunAsync(new EvaluateOptions { Category = "images" });
        var c = res.Aggregate.Cell("images", "*");
        Assert.Equal((2, 1, 0, 3), (c.Strict.Tp, c.Strict.Fn, c.Strict.Fp, c.Strict.Tn));
        Assert.Equal(1.0, c.Strict.Precision); Assert.Equal(2.0 / 3, c.Strict.Recall, 6);
        Assert.Equal(2, c.ExactCorrect); Assert.Equal(2, c.ExactExpected);
        Assert.Empty(res.Aggregate.Violations);
        Assert.Single(res.Aggregate.FalseNegatives);
        Assert.Equal("jpeg-q90", res.Aggregate.FalseNegatives[0].Transform);
        Assert.True(res.Aggregate.Rows[0].FilesExamined >= 5);

        var (json, md) = ReportWriter.Write(res, t.Combine("reports"), "test");
        var text = File.ReadAllText(md);
        Assert.Contains("## images", text); Assert.Contains("jpeg-q90", text); Assert.Contains("Worst false negatives", text);
        Assert.Contains("\"categories\"", File.ReadAllText(json));
        Assert.True(File.Exists(t.Combine("reports", "accuracy-latest-docs.md")));
        Assert.DoesNotContain("Worst false positives", File.ReadAllText(t.Combine("reports", "accuracy-latest-docs.md")));
    }

    [Fact]
    public async Task Evaluator_MapsServiceResults_ToRelativePaths_AndReportsServiceErrors()
    {
        using var t = new HarnessTemp();
        var root = new DataRoot(t.Path);
        Directory.CreateDirectory(root.Manifests);
        var hay = root.Haystack("audio"); Directory.CreateDirectory(Path.Combine(hay, "q"));
        var refPath = t.Combine("ref.wav"); File.WriteAllBytes(refPath, new byte[10]);
        var f1 = Path.Combine(hay, "q", "e.mp3"); var f2 = Path.Combine(hay, "q", "n.mp3");
        File.WriteAllBytes(f1, new byte[3]); File.WriteAllBytes(f2, new byte[4]);
        var m = new ReferenceManifest { ReferenceId = "aud-01", ReferencePath = refPath, Category = "audio", Haystack = "audio" };
        m.Expected.Add(new ExpectedItem { RelPath = "q/e.mp3", Transform = "mp3-128", ExpectedMinClass = "2" });
        m.Negatives.Add(new NegativeItem { RelPath = "q/n.mp3", Kind = NegKind.SameSubject });
        File.WriteAllText(root.ManifestPath("aud-01"), m.ToJson());
        ReferenceSearchOptions? seen = null;
        SearchFunc fake = (o, p, ct) =>
        {
            seen = o;
            var rec = (string path) => new FileRecord { Path = path, Size = 1, Extension = ".mp3", Category = FileCategory.Audio };
            var matches = new List<RefMatch>
            {
                new(rec(f1), MatchClass.ContentEquivalent, "Re-encoded", "audio fingerprint", 0.93, "bit agreement", "Analysed"),
                new(rec(f2), MatchClass.NeedsVerification, "Weak", "audio fingerprint", 0.6, "bit agreement", "Analysed"),
            };
            return Task.FromResult(new ReferenceSearchResult(1, rec(refPath), FileCategory.Audio, matches, new RefSearchStats(2, 0, 2, 2, 0, 0, TimeSpan.FromSeconds(1), 1), false, new[] { "ffmpeg missing" }));
        };
        var res = await new Evaluator(root, fake) { Log = _ => { } }.RunAsync(new EvaluateOptions { Category = "audio" });
        Assert.Equal(SearchMode.ExactAndSimilar, seen!.Mode);
        Assert.Equal(new[] { hay }, seen.Roots);
        var c = res.Aggregate.Cell("audio", "*");
        Assert.Equal((1, 0, 0, 1), (c.Strict.Tp, c.Strict.Fn, c.Strict.Fp, c.Strict.Tn));        // negative came back as class 5: loose FP only
        Assert.Equal((1, 0, 1, 0), (c.Loose.Tp, c.Loose.Fn, c.Loose.Fp, c.Loose.Tn));
        Assert.Contains(res.Notes, n => n.Contains("ffmpeg missing"));
        Assert.Equal("q/n.mp3", res.Aggregate.FalsePositives.Single().RelPath);

        SearchFunc broken = (o, p, ct) => throw new InvalidOperationException("kaboom");
        var res2 = await new Evaluator(root, broken) { Log = _ => { } }.RunAsync(new EvaluateOptions { Category = "audio" });
        Assert.Equal("InvalidOperationException: kaboom", res2.Aggregate.Rows[0].Error);
        Assert.Equal(0, res2.Aggregate.Cell("audio", "*").Strict.Tp);                              // an error is a miss, never a silent pass
    }

    [Fact]
    public async Task Evaluator_Checkpoints_each_reference_and_resume_does_not_search_again_but_never_checkpoints_errors()
    {
        using var t = new HarnessTemp();
        var root = new DataRoot(t.Path); Directory.CreateDirectory(root.Manifests);
        var hay = root.Haystack("audio"); Directory.CreateDirectory(hay);
        var refPath = t.Combine("ref.wav"); File.WriteAllBytes(refPath, new byte[10]);
        var f1 = Path.Combine(hay, "e.mp3"); File.WriteAllBytes(f1, new byte[3]);
        var m = new ReferenceManifest { ReferenceId = "aud-01", ReferencePath = refPath, Category = "audio", Haystack = "audio" };
        m.Expected.Add(new ExpectedItem { RelPath = "e.mp3", Transform = "mp3-128", ExpectedMinClass = "2" });
        File.WriteAllText(root.ManifestPath("aud-01"), m.ToJson());
        int calls = 0;
        SearchFunc fake = (o, p, ct) =>
        {
            calls++;
            var rec = (string path) => new FileRecord { Path = path, Size = 1, Extension = ".mp3", Category = FileCategory.Audio };
            var matches = new List<RefMatch> { new(rec(f1), MatchClass.ContentEquivalent, "Re-encoded", "audio fingerprint", 0.93, "n", "Analysed") };
            return Task.FromResult(new ReferenceSearchResult(1, rec(refPath), FileCategory.Audio, matches, new RefSearchStats(1, 0, 1, 1, 0, 0, TimeSpan.FromSeconds(1), 1), false, new List<string>()));
        };
        var ck = t.Combine("ck");
        var opt = new EvaluateOptions { Category = "audio", CheckpointDir = ck, Resume = true, MinFreeMemoryMb = 0 };
        var r1 = await new Evaluator(root, fake) { Log = _ => { } }.RunAsync(opt);
        Assert.Equal(1, calls); Assert.True(File.Exists(Path.Combine(ck, "aud-01.json")));
        var r2 = await new Evaluator(root, fake) { Log = _ => { } }.RunAsync(opt);
        Assert.Equal(1, calls);                                                   // resumed, not searched again
        Assert.Equal(r1.Aggregate.Cell("audio", "*").Strict.Tp, r2.Aggregate.Cell("audio", "*").Strict.Tp);

        var ck2 = t.Combine("ck2");
        SearchFunc broken = (o, p, ct) => throw new InvalidOperationException("kaboom");
        await new Evaluator(root, broken) { Log = _ => { } }.RunAsync(new EvaluateOptions { Category = "audio", CheckpointDir = ck2, Resume = true, MinFreeMemoryMb = 0 });
        Assert.False(File.Exists(Path.Combine(ck2, "aud-01.json")));              // failed runs are retried, not frozen
    }

    [Fact]
    public void Memory_guard_reads_real_physical_memory_even_under_a_gc_heap_limit()
    {
        Assert.InRange(Evaluator.AvailablePhysicalMb(), 16, 4_000_000);   // positive and plausible (a negative value once made the harness stop before evaluating anything)
    }

    [Fact]
    public void LoadManifests_FiltersByCategoryAndMixed()
    {
        using var t = new HarnessTemp();
        var root = new DataRoot(t.Path); Directory.CreateDirectory(root.Manifests);
        void Put(string id, string cat, string hay) => File.WriteAllText(root.ManifestPath(id), new ReferenceManifest { ReferenceId = id, ReferencePath = "p", Category = cat, Haystack = hay }.ToJson());
        Put("img-001", "images", "images"); Put("aud-01", "audio", "audio"); Put("mixed-img-001", "images", "mixed"); File.WriteAllText(Path.Combine(root.Manifests, "_index.json"), "{}");
        Assert.Equal(new[] { "img-001" }, Evaluator.LoadManifests(root, "images", null).Select(m => m.ReferenceId));
        Assert.Equal(new[] { "aud-01", "img-001" }, Evaluator.LoadManifests(root, null, null).Select(m => m.ReferenceId).OrderBy(x => x));
        Assert.Equal(new[] { "mixed-img-001" }, Evaluator.LoadManifests(root, "mixed", null).Select(m => m.ReferenceId));
        Assert.Equal(new[] { "aud-01" }, Evaluator.LoadManifests(root, null, "aud-01").Select(m => m.ReferenceId));
    }
}
