using System.Diagnostics;
using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Ai;

/// <summary>
/// 5.1 scale work (docs/history/V5_1_SCALE_REPORT.md): the People page data path on a large synthetic library, the indexes that keep "how many / which" queries off the whole feature table, the
/// grouping code that used to rescan everything once per group, and the face-analysis worker model (memory per worker, threads that end with the pass). Bounds are generous on purpose: correctness
/// is asserted exactly, memory and time only grossly.
/// </summary>
[Collection("EmbeddingConfig")]       // CPU-heavy (15,000 faces, parallel decryption, 4 worker threads): runs alone so it cannot slow the timing-sensitive tests that run in parallel with it
public class ScaleTests : IDisposable
{
    private readonly TestEnv _e = new();
    public void Dispose() => _e.Dispose();

    static float[] Norm(float[] v) { double s = 0; foreach (var x in v) s += (double)x * x; var k = (float)(1 / Math.Sqrt(s)); return v.Select(x => x * k).ToArray(); }
    static float[] Unit(Random r) { var v = new float[FaceBlob.Dim]; for (int i = 0; i < v.Length; i++) v[i] = (float)(r.NextDouble() * 2 - 1); return Norm(v); }
    static float[] Near(float[] c, Random r, double noise) => Norm(c.Select(x => x + (float)((r.NextDouble() * 2 - 1) * noise)).ToArray());
    static FaceRecord Face(float[] emb, float cx = .5f, float cy = .5f, float score = .95f) => new(score, cx - .1f, cy - .1f, .2f, .2f, new float[] { cx - .05f, cy - .03f, cx + .05f, cy - .03f, cx, cy, cx - .04f, cy + .05f, cx + .04f, cy + .05f }, 80, 120, emb);

    /// <summary>Writes photos with faces straight into the store (as indexing does), in batches. Returns the paths.</summary>
    List<string> Fill(int photos, Func<int, FaceRecord[]> faces)
    {
        var paths = new List<string>(photos);
        for (int start = 0; start < photos; start += 2000)
        {
            var batch = new List<FileRecord>();
            for (int i = start; i < Math.Min(photos, start + 2000); i++)
                batch.Add(new FileRecord { Path = $@"C:\scale\{i / 100:0000}\IMG_{i:000000}.jpg", Size = 1000 + i, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), CreatedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
            _e.Store.UpsertFiles(batch, 0, touchScan: false);
            _e.Store.PutFeatures(batch.Select((f, k) => (f.Id, AiKinds.People, 1, f.Size, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(faces(start + k)), (FileMeta?)null)).ToList());
            paths.AddRange(batch.Select(f => f.Path));
        }
        return paths;
    }

    static readonly List<string> Roots = new() { @"C:\scale" };

    // ---------------- the People data path at scale ----------------

    [Fact]
    public void A_large_library_is_grouped_into_the_planted_people_with_bounded_memory()
    {
        const int people = 300, perPerson = 40, strangers = 3000;
        var r = new Random(5); var centres = Enumerable.Range(0, people).Select(_ => Unit(r)).ToArray();
        int photos = people * perPerson + strangers;
        Fill(photos, i => i < people * perPerson ? new[] { Face(Near(centres[i / perPerson], new Random(i), .05)) } : new[] { Face(Unit(new Random(1_000_000 + i))) });
        long before = GC.GetTotalMemory(true);
        var svc = new PeopleService(_e.Store, NullLog.Instance); var sw = Stopwatch.StartNew();
        var sum = svc.Rebuild(Roots);
        var found = svc.People(Roots);
        Assert.Equal(photos, sum.Photos); Assert.Equal(photos, sum.Faces);
        Assert.InRange(found.Count, people - 3, people + 3);                                          // every planted person is one group (a few strangers may never group)
        Assert.All(found.Take(250), p => Assert.InRange(p.Faces, perPerson - 4, perPerson + 4));
        Assert.True(svc.Unsorted(Roots).Count >= strangers * 9 / 10);                                  // faces of nobody stay unsorted, they are not forced into groups
        var big = found[0]; Assert.Equal(big.Faces, svc.FacesOf(Roots, big.Id).Count);
        var s1 = svc.Suggestions(Roots); var s2 = svc.Suggestions(Roots);
        Assert.Same(s1, s2);                                                                           // unchanged state: the page's repeated asks cost nothing
        long grown = GC.GetTotalMemory(true) - before;
        Assert.True(grown < 700L * 1024 * 1024, $"managed memory grew by {grown >> 20} MB for {photos} photos");   // grossly bounded (about 100 MB expected), not a tight number
        Assert.True(sw.Elapsed < TimeSpan.FromMinutes(3), $"took {sw.Elapsed}");                       // a gross guard only, never a timing assertion
    }

    [Fact]
    public void The_snapshot_of_faces_is_read_in_parallel_and_equals_a_serial_read()
    {
        var r = new Random(9); var centre = Unit(r);
        var paths = Fill(900, i => i % 7 == 0 ? new[] { Face(Near(centre, new Random(i), .05)), Face(Unit(new Random(i + 5000)), .8f, .8f) } : new[] { Face(Near(centre, new Random(i), .05)) });
        var svc = new PeopleService(_e.Store, NullLog.Instance); svc.Rebuild(Roots);
        int expectedFaces = 900 + (900 + 6) / 7;
        Assert.Equal(expectedFaces, svc.Rebuild(Roots).Faces);
        // every photo shows up with exactly the faces stored for it
        var files = _e.Store.ListImages(Roots); var data = _e.Store.LoadFeatureData(AiKinds.People, files.Select(f => f.Id).ToHashSet());
        Assert.Equal(files.Sum(f => FaceBlob.Read(data[f.Id])!.Count), expectedFaces);
        Assert.Equal(expectedFaces, svc.FacesInPhoto(Roots, paths[0]).Count + Enumerable.Range(1, paths.Count - 1).Sum(i => svc.FacesInPhoto(Roots, paths[i]).Count));
    }

    [Fact]
    public void The_cached_view_follows_every_decision_and_every_change_of_the_face_data()
    {
        var r = new Random(3); var a = Unit(r); var b = Unit(r);
        Fill(60, i => new[] { Face(Near(i < 30 ? a : b, new Random(i), .05)) });
        var svc = new PeopleService(_e.Store, NullLog.Instance); svc.Rebuild(Roots);
        var people = svc.People(Roots); Assert.Equal(2, people.Count);
        Assert.Same(svc.Suggestions(Roots), svc.Suggestions(Roots));
        var first = svc.FacesOf(Roots, people[0].Id);
        svc.Rename(Roots, people[0].Id, "Anna");                                                      // a decision: what the page reads next must show it
        Assert.Equal("Anna", svc.People(Roots).Single(p => p.Id == people[0].Id).Name);
        Assert.All(svc.FacesOf(Roots, people[0].Id), f => Assert.Equal(LinkSource.User, f.Source));
        var one = svc.FacesOf(Roots, people[0].Id)[0];
        var cached = svc.Suggestions(Roots);
        svc.Exclude(one);
        Assert.Contains(svc.Excluded(Roots), f => f.Path == one.Path);
        Assert.NotSame(cached, svc.Suggestions(Roots));                                                // the decision made the cached answers stale
        svc.Restore(one); Assert.Empty(svc.Excluded(Roots));
        // new face data (indexing ran again): the snapshot is rebuilt
        var extra = new FileRecord { Path = @"C:\scale\9999\extra.jpg", Size = 5, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow };
        _e.Store.UpsertFiles(new[] { extra }, 0, touchScan: false);
        _e.Store.PutFeatures(new[] { (extra.Id, AiKinds.People, 1, 5L, extra.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(new[] { Face(Near(a, new Random(77), .05)) }), (FileMeta?)null) });
        svc.Invalidate();
        Assert.Contains(svc.Unsorted(Roots), f => f.Path == extra.Path);
    }

    [Fact]
    public void Batch_corrections_make_the_same_decisions_as_one_call_per_face()
    {
        var r = new Random(12); var a = Unit(r); var b = Unit(r);
        Fill(80, i => new[] { Face(Near(i < 40 ? a : b, new Random(i), .05)) });
        var one = new PeopleService(_e.Store, NullLog.Instance); one.Rebuild(Roots);
        var people = one.People(Roots); var target = people[0].Id;
        var faces = one.FacesOf(Roots, people[1].Id).Take(15).ToList(); var gone = one.FacesOf(Roots, people[1].Id).Skip(15).Take(5).ToList();
        foreach (var f in faces) one.Assign(f, target);
        foreach (var f in gone) one.Exclude(f);
        var expected = _e.Store.LoadFaceLinks().Where(l => l.Source != LinkSource.Auto).OrderBy(l => l.Path).ThenBy(l => l.Index).Select(l => (l.Path, l.Index, l.PersonId, l.Source, l.Sig)).ToList();
        Assert.Equal(20, expected.Count);
        // the same decisions in two batches on a fresh store state
        foreach (var l in _e.Store.LoadFaceLinks().Where(l => l.Source != LinkSource.Auto)) _e.Store.ClearFaceLink(l.Path, l.Index);
        var batch = new PeopleService(_e.Store, NullLog.Instance); batch.Rebuild(Roots);
        batch.AssignMany(faces, target); batch.ExcludeMany(gone);
        var actual = _e.Store.LoadFaceLinks().Where(l => l.Source != LinkSource.Auto).OrderBy(l => l.Path).ThenBy(l => l.Index).Select(l => (l.Path, l.Index, l.PersonId, l.Source, l.Sig)).ToList();
        Assert.Equal(expected, actual);
        Assert.Equal(5, batch.Excluded(Roots).Count);                                                   // the cached view followed the batch
        batch.AssignMany(Array.Empty<FaceItem>(), target); batch.ExcludeMany(Array.Empty<FaceItem>());  // empty batches are harmless
    }

    [Fact]
    public void Catalog_face_counts_and_the_face_summary_match_what_is_stored()
    {
        var r = new Random(4); var centre = Unit(r);
        Fill(500, i => Enumerable.Range(0, i % 4).Select(k => Face(Near(centre, new Random(i * 10 + k), .05), .2f + .2f * k, .5f)).ToArray());
        using var svc = new PhotoIntelligence(_e.Store, new ModelStore(Path.Combine(_e.Root, "models")), NullLog.Instance, new ToolLocator());
        var cat = svc.Catalog(Roots, classify: false);
        Assert.Equal(500, cat.Count);
        Assert.All(cat, p => Assert.Equal(int.Parse(Path.GetFileNameWithoutExtension(p.Path)[4..]) % 4, p.Faces));
        var fd = svc.FaceData(); int withFaces = Enumerable.Range(0, 500).Count(i => i % 4 > 0), boxes = Enumerable.Range(0, 500).Sum(i => i % 4);
        Assert.Equal(withFaces, fd.PhotosWithFaces); Assert.Equal(boxes, fd.FaceBoxes);
        Assert.Equal(withFaces, svc.PhotosWithFaces(Roots).Count);
        Assert.Equal(500, svc.Stats(Roots).Faces);
        Assert.Equal(fd, svc.FaceData());                                                                // asked again: the kept answer
        var extra = new FileRecord { Path = @"C:\scale\9998\extra.jpg", Size = 7, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow };
        _e.Store.UpsertFiles(new[] { extra }, 0, touchScan: false);
        _e.Store.PutFeatures(new[] { (extra.Id, AiKinds.People, 1, 7L, extra.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(new[] { Face(Near(centre, new Random(5), .05)), Face(Near(centre, new Random(6), .05), .8f, .5f) }), (FileMeta?)null) });
        var fd2 = svc.FaceData();                                                                        // new stored face data (a different number of results): not the kept answer
        Assert.Equal(withFaces + 1, fd2.PhotosWithFaces); Assert.Equal(boxes + 2, fd2.FaceBoxes);
        Assert.Equal(501, svc.Catalog(Roots, classify: false).Count);
        Assert.Equal(2, svc.Catalog(Roots, classify: false).Single(p => p.Path.EndsWith("extra.jpg")).Faces);
    }

    // ---------------- storage ----------------

    [Fact]
    public void The_feature_kind_index_exists_is_used_and_is_created_again_without_error()
    {
        using (var c = _e.Db.Open())
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = "EXPLAIN QUERY PLAN SELECT COUNT(*) FROM features WHERE kind='photo-people'";
            using var rd = cmd.ExecuteReader(); var plan = new List<string>(); while (rd.Read()) plan.Add(rd.GetString(3));
            Assert.Contains(plan, p => p.Contains("features_kind"));                                    // a covering index scan, not a scan of the table with its 8 KB blobs
        }
        var again = new Database(_e.Db.Path);                                                          // an existing database (indexed or not) opens and is completed idempotently
        using (var c = again.Open()) Database.Exec(c, "DROP INDEX features_kind");
        var third = new Database(_e.Db.Path);
        using (var c = third.Open()) Assert.Equal(1L, Database.Scalar(c, "SELECT COUNT(*) FROM sqlite_master WHERE name='features_kind'"));
        using (var c = third.Open()) Assert.Equal(5L, Database.Scalar(c, "PRAGMA user_version"));        // no schema-version change
    }

    // ---------------- grouping ----------------

    /// <summary>The previous implementation (rescans every file once per group); kept here as the reference the new one must reproduce exactly.</summary>
    static List<List<long>> ReferenceStarClusters(IEnumerable<SimilarPair> pairs)
    {
        var adj = new Dictionary<long, Dictionary<long, double>>();
        void Link(long x, long y, double s) { if (!adj.TryGetValue(x, out var d)) adj[x] = d = new(); if (!d.TryGetValue(y, out var cur) || s > cur) d[y] = s; }
        foreach (var p in pairs) { if (p.A == p.B) continue; var s = p.Score ?? 0; Link(p.A, p.B, s); Link(p.B, p.A, s); }
        var placed = new HashSet<long>(); var result = new List<List<long>>();
        while (true)
        {
            long best = 0; int bestDeg = 0; double bestSum = -1; bool any = false;
            foreach (var (id, nb) in adj)
            {
                if (placed.Contains(id)) continue;
                int deg = 0; double sum = 0;
                foreach (var (o, sc) in nb) if (!placed.Contains(o)) { deg++; sum += sc; }
                if (deg == 0) continue;
                if (!any || deg > bestDeg || (deg == bestDeg && (sum > bestSum || (sum == bestSum && id < best)))) { any = true; best = id; bestDeg = deg; bestSum = sum; }
            }
            if (!any) break;
            var cl = new List<long> { best }; placed.Add(best);
            foreach (var o in adj[best].Keys.OrderBy(x => x)) if (placed.Add(o)) cl.Add(o);
            result.Add(cl);
        }
        return result;
    }

    [Theory]
    [InlineData(1, 40, 90, 1)]      // few distinct scores: many ties in (degree, score sum), decided by id
    [InlineData(2, 300, 900, 4)]
    [InlineData(3, 2000, 3500, 1000)]
    [InlineData(4, 600, 5000, 7)]   // dense
    public void Star_clustering_makes_exactly_the_groups_of_the_original_algorithm(int seed, int nodes, int edges, int distinctScores)
    {
        var r = new Random(seed); var pairs = new List<SimilarPair>();
        for (int i = 0; i < edges; i++)
        {
            long a = r.Next(nodes), b = r.Next(nodes); if (r.Next(10) == 0) b = a + 1;      // a few chains and repeated pairs, plus self pairs (ignored)
            pairs.Add(new SimilarPair(a * 3 + 1, b * 3 + 1, r.Next(distinctScores) / (double)distinctScores, "x", "y"));
        }
        var expected = ReferenceStarClusters(pairs); var actual = GroupBuilder.StarClusters(pairs);
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++) Assert.Equal(expected[i], actual[i]);
    }

    [Fact]
    public void Group_summaries_still_list_the_most_common_relations_of_each_group()
    {
        // 600 groups of 3 pictures: a ~ b (Resized), a ~ c (Cropped or Rotated); no pair crosses groups
        var files = new Dictionary<long, FileRecord>(); var pairs = new List<SimilarPair>(); var r = new Random(8);
        for (int g = 0; g < 600; g++)
        {
            long a = g * 10 + 1, b = a + 1, c = a + 2;
            foreach (var id in new[] { a, b, c }) files[id] = new FileRecord { Id = id, Path = $@"C:\x\{id}.jpg", Size = 100 + id, Extension = ".jpg", Category = FileCategory.Image };
            pairs.Add(new SimilarPair(a, b, .97, "Resized", "m")); pairs.Add(new SimilarPair(a, c, .95, g % 2 == 0 ? "Cropped" : "Rotated", "m")); pairs.Add(new SimilarPair(b, c, .90, g % 2 == 0 ? "Cropped" : "Rotated", "m"));
        }
        var groups = GroupBuilder.BuildSimilar(FileCategory.Image, pairs, files, new Dictionary<long, List<FileRecord>>(), "image");
        Assert.Equal(600, groups.Count);
        foreach (var g in groups)
        {
            var ids = g.Members.Select(m => m.File.Id).ToHashSet();
            var expected = pairs.Where(p => ids.Contains(p.A) && ids.Contains(p.B)).GroupBy(p => p.Relation).OrderByDescending(x => x.Count()).Select(x => x.Key).Take(3);
            Assert.Equal(string.Join(", ", expected), g.Summary);
            Assert.Equal(3, g.Members.Count);
        }
    }

    // ---------------- extraction workers ----------------

    sealed class Probe(bool dedicated, int mem) : IContentAnalyzer
    {
        public readonly HashSet<int> Threads = new(); public readonly List<bool> OnPool = new(); public int Calls, Fail; public Func<FileRecord, bool>? Throw; public Action? OnCall;
        public string Kind => "probe"; public int Version => 1; public FileCategory Category => FileCategory.Image; public bool Supports(string e) => true;
        public int WorkerMemoryMb => mem; public bool DedicatedThreads => dedicated;
        public FeatureResult? Extract(AnalysisInput input, CancellationToken ct)
        {
            lock (Threads) { Threads.Add(Environment.CurrentManagedThreadId); OnPool.Add(Thread.CurrentThread.IsThreadPoolThread); Calls++; }
            OnCall?.Invoke(); ct.ThrowIfCancellationRequested();
            if (Throw?.Invoke(input.File) == true) throw new InvalidOperationException("boom");
            Thread.Sleep(2); return new FeatureResult(new byte[] { 1, 2, 3 }, new FileMeta(1, 1));
        }
        public IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct) => Array.Empty<SimilarPair>();
    }

    List<FileRecord> Files(int n)
    {
        var l = Enumerable.Range(0, n).Select(i => new FileRecord { Path = _e.Write($"probe/{i}.jpg", new byte[10 + i], new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)), Size = 10 + i, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), CreatedUtc = DateTime.UtcNow, QuickHash = "q" + i }).ToList();
        _e.Store.UpsertFiles(l, 0, touchScan: false); foreach (var f in l) f.QuickHash = "q" + f.Id; _e.Store.SaveHashes(l); return l;
    }

    static ResolvedLimits Limits(int mem, int files) => new PerformanceSettings { Mode = PerformanceMode.Custom, Threads = files, MemoryLimitMb = mem, MaxConcurrentFiles = files }.Resolve();

    [Fact]
    public void Heavy_workers_get_fewer_threads_and_dedicated_workers_leave_the_thread_pool()
    {
        var pipe = new FeaturePipeline(_e.Store, NullLog.Instance, new ToolLocator()); var files = Files(120); var gate = new SemaphoreSlim(1);
        var heavy = new Probe(dedicated: true, mem: 500);
        var st = pipe.EnsureAsync(heavy, files, Limits(2048, 16), gate, new ScanControl(), CancellationToken.None).GetAwaiter().GetResult();
        Assert.Equal(120, st.Extracted); Assert.Equal(0, st.Failed); Assert.Equal(120, heavy.Calls);
        Assert.InRange(heavy.Threads.Count, 1, 4);                                                    // 2048 MB / 500 MB per worker = 4 workers at most (not 16)
        Assert.All(heavy.OnPool, onPool => Assert.False(onPool));                                    // their own threads: per-thread native caches die with them
        var light = new Probe(dedicated: false, mem: 0);
        var files2 = Files(130).Skip(120).ToList();
        pipe.EnsureAsync(light, files2, Limits(2048, 16), gate, new ScanControl(), CancellationToken.None).GetAwaiter().GetResult();
        Assert.All(light.OnPool, onPool => Assert.True(onPool));                                     // the default path still uses the pool
    }

    [Fact]
    public void A_dedicated_worker_pass_saves_finished_work_on_cancel_and_resumes()
    {
        var pipe = new FeaturePipeline(_e.Store, NullLog.Instance, new ToolLocator()); var files = Files(200); var gate = new SemaphoreSlim(1);
        using var cts = new CancellationTokenSource(); var probe = new Probe(true, 300);
        probe.OnCall = () => { if (probe.Calls == 60) cts.Cancel(); };
        Assert.ThrowsAny<OperationCanceledException>(() => pipe.EnsureAsync(probe, files, Limits(2048, 8), gate, new ScanControl(), cts.Token).GetAwaiter().GetResult());
        int saved = _e.Store.FeatureCount("probe");
        Assert.InRange(saved, 40, 199);                                                                // what was finished is in the database
        var resume = new Probe(true, 300);
        var st = pipe.EnsureAsync(resume, files, Limits(2048, 8), gate, new ScanControl(), CancellationToken.None).GetAwaiter().GetResult();
        Assert.Equal(saved, st.CacheHits); Assert.Equal(200 - saved, st.Extracted);                   // the next run continues, it does not start over
        Assert.Equal(200, _e.Store.FeatureCount("probe"));
    }

    [Fact]
    public void A_failing_file_in_a_dedicated_worker_pass_is_counted_and_does_not_stop_the_others()
    {
        var pipe = new FeaturePipeline(_e.Store, NullLog.Instance, new ToolLocator()); var files = Files(50); var gate = new SemaphoreSlim(1);
        var bad = files[7].Path; var probe = new Probe(true, 300) { Throw = f => f.Path == bad };
        var errors = new List<string>();
        var st = pipe.EnsureAsync(probe, files, Limits(2048, 8), gate, new ScanControl(), CancellationToken.None, onError: (p, _) => { lock (errors) errors.Add(p); }).GetAwaiter().GetResult();
        Assert.Equal(1, st.Failed); Assert.Equal(49, st.Extracted); Assert.Equal(new[] { bad }, errors);
    }

    // ---------------- scan: exact copies ----------------

    sealed class StubImages : IContentAnalyzer
    {
        public string Kind => "image"; public int Version => 1; public FileCategory Category => FileCategory.Image; public bool Supports(string e) => e == ".jpg";
        public FeatureResult? Extract(AnalysisInput input, CancellationToken ct) => new(new byte[] { 1, 2, 3, 4 }, new FileMeta(11, 7, Format: "stub"));
        public IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct) => Array.Empty<SimilarPair>();
    }

    [Fact]
    public async Task Many_sets_of_exact_copies_are_grouped_and_inherit_the_metadata_of_their_representative()
    {
        using var env = new TestEnv(new IContentAnalyzer[] { new StubImages() });
        for (int i = 0; i < 400; i++) { var bytes = TestEnv.Bytes(i, 300 + i); for (int k = 0; k < 3; k++) env.Write($@"set{i / 50}\f{i}_{k}.jpg", bytes); }
        var (sum, groups) = await env.Scan(env.Options(o => { o.AnalyzeImages = true; }));
        Assert.Equal(1200, sum.FilesIndexed);
        Assert.Equal(400, groups.Count(g => g.Kind == GroupKind.Exact));
        // the copies were not analysed themselves: their size/format come from the representative
        using var c = env.Db.Open();
        Assert.Equal(1200L, Database.Scalar(c, "SELECT COUNT(*) FROM files WHERE width=11 AND height=7"));
    }
}
