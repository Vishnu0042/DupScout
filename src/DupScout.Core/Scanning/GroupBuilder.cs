using DupScout.Core.Models;

namespace DupScout.Core.Scanning;

public static class GroupBuilder
{
    /// <summary>Exact groups: same size + same SHA-256. Groups whose members are all hard links of one physical file are dropped (no space to reclaim).</summary>
    public static List<DuplicateGroup> BuildExact(IEnumerable<FileRecord> hashed)
    {
        var result = new List<DuplicateGroup>();
        foreach (var grp in hashed.Where(f => f.Sha256 != null).GroupBy(f => (f.Size, f.Sha256)))
        {
            var list = grp.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count < 2) continue;
            int distinct = list.Select(f => f.VolumeSerial == 0 ? (0UL, (ulong)f.Id) : (f.VolumeSerial, f.FileIndex)).Distinct().Count();
            if (distinct < 2) continue;
            var g = new DuplicateGroup { Kind = GroupKind.Exact, Category = list[0].Category, Summary = "Exact duplicate (identical content, SHA-256)" };
            var seen = new HashSet<(ulong, ulong)>();
            foreach (var f in list)
            {
                bool link = f.VolumeSerial != 0 && !seen.Add((f.VolumeSerial, f.FileIndex));
                g.Members.Add(new GroupMember { File = f, Relation = link ? "Hard link (same physical file)" : "Exact", Method = "SHA-256" });
            }
            KeeperSuggester.Apply(g);
            result.Add(g);
        }
        return result;
    }

    /// <summary>
    /// Star clustering instead of connected components. Connected components chain: A~B and B~C put A and C in one group even
    /// when A and C look nothing alike, and one weak link can merge two big groups. Here each group is an anchor plus the files
    /// that matched the anchor *directly*, so every member is individually verified against the anchor.
    /// The anchor is the file with the most direct matches (ties: best score, then lowest id) among files not yet placed.
    /// </summary>
    public static List<List<long>> StarClusters(IEnumerable<SimilarPair> pairs)
    {
        var adj = new Dictionary<long, Dictionary<long, double>>();
        void Link(long x, long y, double s)
        {
            if (!adj.TryGetValue(x, out var d)) adj[x] = d = new();
            if (!d.TryGetValue(y, out var cur) || s > cur) d[y] = s;
        }
        foreach (var p in pairs) { if (p.A == p.B) continue; var s = p.Score ?? 0; Link(p.A, p.B, s); Link(p.B, p.A, s); }
        var placed = new HashSet<long>(); var result = new List<List<long>>();
        // The anchor is always the unplaced file with the largest (direct unplaced matches, their score sum, lowest id). That is a total order, so a sorted set that is updated only where a placement changed
        // something (the neighbours of the files just placed) picks exactly the file the old full rescan picked, in O(E log N) instead of O(clusters x E) (100,000 photos: tens of thousands of clusters).
        var key = new Dictionary<long, (int Deg, double Sum)>();
        var order = new SortedSet<(int NegDeg, double NegSum, long Id)>();
        void Refresh(long id)
        {
            if (key.Remove(id, out var old)) order.Remove((-old.Deg, -old.Sum, id));
            if (placed.Contains(id)) return;
            int deg = 0; double sum = 0;
            foreach (var (o, sc) in adj[id]) if (!placed.Contains(o)) { deg++; sum += sc; }     // same enumeration order as before: the same floating-point sum
            if (deg == 0) return;
            key[id] = (deg, sum); order.Add((-deg, -sum, id));
        }
        foreach (var id in adj.Keys) Refresh(id);
        while (order.Count > 0)
        {
            long best = order.Min.Id;
            var cl = new List<long> { best }; placed.Add(best);
            foreach (var o in adj[best].Keys.OrderBy(x => x)) if (placed.Add(o)) cl.Add(o);
            result.Add(cl);
            var touched = new HashSet<long>();
            foreach (var m in cl) { foreach (var o in adj[m].Keys) if (!placed.Contains(o)) touched.Add(o); }
            foreach (var m in cl) Refresh(m);                     // removes the placed files from the set
            foreach (var t in touched) Refresh(t);
        }
        return result;
    }

    private static GroupKind KindFor(FileCategory c) => c switch
    {
        FileCategory.Image => GroupKind.SimilarImage, FileCategory.Video => GroupKind.SimilarVideo, FileCategory.Audio => GroupKind.SimilarAudio,
        FileCategory.Document => GroupKind.SimilarDocument, FileCategory.Archive => GroupKind.SimilarArchive, _ => GroupKind.Exact
    };

    /// <summary>
    /// Similarity groups = star clusters of analyzer pairs (see <see cref="StarClusters"/>). Each representative file also brings its exact copies
    /// (<paramref name="exactCopies"/>: rep id -> identical files), shown with relation "Exact copy".
    /// </summary>
    public static List<DuplicateGroup> BuildSimilar(FileCategory category, IReadOnlyList<SimilarPair> pairs,
        IReadOnlyDictionary<long, FileRecord> files, IReadOnlyDictionary<long, List<FileRecord>> exactCopies, string method)
    {
        var usable = pairs.Where(p => files.ContainsKey(p.A) && files.ContainsKey(p.B)).ToList();
        // confirmed matches and look-alikes ("Similar": hash/fingerprint close but not verified) never share a group
        var result = BuildFrom(category, usable.Where(p => p.Relation != "Similar").ToList(), files, exactCopies);
        // a look-alike pair inside one confirmed group adds nothing: drop it so the "possible" list only holds genuinely open questions
        var groupOf = new Dictionary<long, int>();
        for (int i = 0; i < result.Count; i++) foreach (var m in result[i].Members) groupOf[m.File.Id] = i;
        bool Redundant(SimilarPair p) => groupOf.TryGetValue(p.A, out var ga) && groupOf.TryGetValue(p.B, out var gb) && ga == gb;
        result.AddRange(BuildFrom(category, usable.Where(p => p.Relation == "Similar" && !Redundant(p)).ToList(), files, exactCopies));
        return result;
    }

    private static List<DuplicateGroup> BuildFrom(FileCategory category, List<SimilarPair> pairs,
        IReadOnlyDictionary<long, FileRecord> files, IReadOnlyDictionary<long, List<FileRecord>> exactCopies)
    {
        var result = new List<DuplicateGroup>();
        if (pairs.Count == 0) return result;
        var byPair = new Dictionary<(long, long), SimilarPair>();
        foreach (var p in pairs)
        {
            var key = p.A < p.B ? (p.A, p.B) : (p.B, p.A);
            if (!byPair.TryGetValue(key, out var cur) || (p.Score ?? 0) > (cur.Score ?? 0)) byPair[key] = p;
        }
        var clusters = StarClusters(pairs);
        var clusterOf = new Dictionary<long, int>();
        for (int ci = 0; ci < clusters.Count; ci++) foreach (var id in clusters[ci]) clusterOf[id] = ci;
        var pairsOf = new List<SimilarPair>?[clusters.Count];          // the pairs inside each cluster, in the original pair order (one pass; filtering all pairs once per cluster was quadratic)
        foreach (var p in pairs) if (clusterOf.TryGetValue(p.A, out var ca) && clusterOf.TryGetValue(p.B, out var cb) && ca == cb) (pairsOf[ca] ??= new()).Add(p);
        for (int ci = 0; ci < clusters.Count; ci++)
        {
            var ids = clusters[ci];
            long anchor = ids[0];   // StarClusters puts the anchor first; every other member matched it directly
            var g = new DuplicateGroup { Kind = KindFor(category), Category = category };
            SimilarPair PairOf(long id) => id == anchor
                ? ids.Skip(1).Select(o => byPair[o < anchor ? (o, anchor) : (anchor, o)]).OrderByDescending(p => p.Score ?? 0).First()
                : byPair[id < anchor ? (id, anchor) : (anchor, id)];
            foreach (var id in ids.OrderBy(i => files[i].Path, StringComparer.OrdinalIgnoreCase))
            {
                var bp = PairOf(id);
                g.Members.Add(new GroupMember { File = files[id], Score = bp.Score, Relation = bp.Relation, Method = bp.Method });
                if (exactCopies.TryGetValue(id, out var copies))
                    foreach (var c in copies)
                        g.Members.Add(new GroupMember { File = c, Relation = "Exact copy of " + files[id].Name, Method = "SHA-256" });
            }
            var rels = (pairsOf[ci] ?? new List<SimilarPair>()).GroupBy(p => p.Relation).OrderByDescending(x => x.Count()).Select(x => x.Key).ToList();
            g.Summary = string.Join(", ", rels.Take(3));
            g.NeedsReview = NeedsReview(g, rels, ids.Count);
            KeeperSuggester.Apply(g);
            result.Add(g);
        }
        return result;
    }

    /// <summary>Low-confidence buckets go to manual review: generic "Similar", weak scores, or large chained clusters.</summary>
    private static bool NeedsReview(DuplicateGroup g, List<string> relations, int repCount)
    {
        if (relations.Contains("Similar")) return true;
        if (repCount > 40) return true;
        double floor = g.Kind == GroupKind.SimilarImage ? 0.86 : 0.90;
        return g.Members.Any(m => m.Score is double s && s < floor);
    }
}
