using System.Diagnostics;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.Core.Ai.Faces;

public sealed record FaceItem(string Path, int Index, FaceBox Box, FaceGrade Grade, float Rank, float? Confidence, long? PersonId, LinkSource Source, bool NeedsReview, long FileId, string? Sig = null);
public sealed record PersonItem(long Id, string? Name, int Faces, int Photos, FaceItem Cover, int NeedsReview, bool Hidden, bool Confirmed);
public sealed record Suggestion(FaceItem Face, long PersonId, string? PersonName, float Similarity);
public sealed record PeopleSummary(int Photos, int Faces, int WithTemplate, int People, int Unsorted, int NeedsReview, int Excluded, int Unreadable, TimeSpan Took);

/// <summary>
/// Groups the faces of the analysed photos into people, and carries out the user's corrections.
/// Rules that never bend: a decision of the user is never overridden by the automatic grouping; two faces of one photo are never the same person;
/// a face the user removed from a person never rejoins that person; doubtful faces are left unsorted or flagged for review, never forced into a group.
/// Everything is computed locally from the encrypted face templates in the feature cache.
/// </summary>
public sealed class PeopleService(Store store, ILog log)
{
    public const float ReviewBelow = 0.40f, SuggestFrom = 0.40f;
    /// <summary>Faces the detector is less sure about than this are stored and can still join a group they clearly match, but are not listed as 'not sorted yet' (statues, posters, textures and crowd faces would bury the real ones).</summary>
    public const float ListFromScore = 0.80f;
    public ClusterParams Params { get; } = new();

    sealed class Entry { public string Path = "", Sig = ""; public long FileId, PhotoKey; public int Index; public FaceRecord Rec = null!; public FaceGrade Grade; public int Node = -1; }

    private readonly object _gate = new();
    private (string Key, List<Entry> Entries, int Unreadable)? _snap; private long _links; private IReadOnlyList<string>? _roots;

    /// <summary>A decision changed (links and groups only: the stored face data is the same, so the snapshot of faces stays).</summary>
    void Touch() { lock (_gate) _links++; }
    /// <summary>The stored face data changed (photos analysed or erased): forget the snapshot of faces.</summary>
    public void Invalidate() { lock (_gate) { _snap = null; _links++; } }

    List<Entry> Entries(IReadOnlyList<string> roots, out int unreadable, out int photos)
    {
        var files = store.ListImages(roots);
        var ids = files.Select(f => f.Id).ToHashSet();
        var data = store.LoadFeatureData(AiKinds.People, ids);
        var list = new List<Entry>(); photos = files.Count;
        // Every blob is DPAPI-encrypted (about 0.15 ms each): at 100,000 photos that is 15 s on one thread. Decrypting is independent per photo, so it runs on a few threads (measured in docs/history/V5_1_SCALE_REPORT.md).
        var parsed = new List<FaceRecord>?[files.Count]; var have = new bool[files.Count];
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = BlobDecryption.Threads }, i =>
        {
            if (data.TryGetValue(files[i].Id, out var b) && b.Length > 0) { have[i] = true; parsed[i] = FaceBlob.Read(b); }
        });
        data = null!;      // the encrypted copies are not needed any more
        int bad = 0;
        // one photograph = one photo key: byte-identical copies (same size + quick hash) and the members of a confirmed duplicate group of the latest scan (resized, re-encoded, cropped copies proven geometrically)
        var uf = new Dictionary<long, long>();
        long Find(long x) { while (uf.TryGetValue(x, out var p) && p != x) { uf[x] = uf.TryGetValue(p, out var gp) ? gp : p; x = p; } return x; }
        void Union(long x, long y) { long a = Find(x), b = Find(y); if (a != b) uf[Math.Max(a, b)] = Math.Min(a, b); uf.TryAdd(a, a); uf.TryAdd(b, b); }
        var bySig = new Dictionary<(long, string), long>(); var byGroup = new Dictionary<long, long>(); var grp = store.ConfirmedSamePhotoGroups();
        foreach (var f in files)
        {
            if (f.QuickHash != null) { if (bySig.TryGetValue((f.Size, f.QuickHash), out var first)) Union(first, f.Id); else bySig[(f.Size, f.QuickHash)] = f.Id; }
            if (grp.TryGetValue(f.Id, out var g)) { if (byGroup.TryGetValue(g, out var first)) Union(first, f.Id); else byGroup[g] = f.Id; }
        }
        for (int fi = 0; fi < files.Count; fi++)
        {
            var f = files[fi];
            if (!have[fi]) continue;
            var faces = parsed[fi]; if (faces == null) { bad++; continue; }
            long pk = Find(f.Id);
            for (int i = 0; i < faces.Count; i++) list.Add(new Entry { Path = f.Path, FileId = f.Id, PhotoKey = pk, Sig = f.QuickHash != null ? $"{f.Size}:{f.QuickHash}" : "", Index = i, Rec = faces[i], Grade = FaceQuality.Grade(faces[i]) });
            parsed[fi] = null;
        }
        unreadable = bad;
        return list;
    }

    List<Entry> Cached(IReadOnlyList<string> roots, out int unreadable, out int photos)
    {
        var key = string.Join("|", roots) + "#" + store.FeatureCount(AiKinds.People);
        lock (_gate) _roots = roots;
        lock (_gate) if (_snap is { } s && s.Key == key) { unreadable = s.Unreadable; photos = 0; return s.Entries; }
        var e = Entries(roots, out unreadable, out photos);
        lock (_gate) _snap = (key, e, unreadable);
        return e;
    }

    /// <summary>Photos whose face data could not be read (made under another Windows account, or damaged). They are reported, never guessed; erase the face data and analyse again to rebuild them.</summary>
    public int UnreadablePhotos(IReadOnlyList<string> roots) { Cached(roots, out int u, out _); return u; }

    // ---- decisions of the user, matched to the current faces ----
    static Entry? Match(List<Entry> inPath, FaceLink l)
    {
        Entry? best = null; float bd = float.MaxValue;
        foreach (var e in inPath)
        {
            float d = MathF.Abs(e.Rec.CenterX - l.Cx) + MathF.Abs(e.Rec.CenterY - l.Cy);
            if (e.Index == l.Index && d < 0.25f * Math.Max(e.Rec.W, e.Rec.H) + 0.02f) return e;
            if (d < bd) { bd = d; best = e; }
        }
        return best != null && bd < 0.5f * Math.Max(best.Rec.W, best.Rec.H) ? best : null;
    }

    sealed class Decisions
    {
        public Dictionary<Entry, long> Pinned = new(); public HashSet<Entry> Excluded = new(); public Dictionary<Entry, HashSet<long>> Rejects = new(); public Dictionary<Entry, long> Auto = new(); public Dictionary<Entry, FaceLink> Stored = new();
        public List<(FaceReject Old, Entry E)> RejectRows = new();
    }

    /// <summary>
    /// Binds stored decisions to the faces now found. A decision follows its PHOTO: same path first (unless the photo at that path has a different content signature than when the decision was made:
    /// then it is a different picture and the decision is not applied); a decision whose path is gone follows a photo with the identical content signature (renamed, moved). Resized or re-encoded copies
    /// have another signature and never inherit a decision (weak evidence). Decisions made by 5.0.0 have no signature and are matched by path as before.
    /// </summary>
    Decisions Resolve(List<Entry> entries)
    {
        var d = new Decisions(); var byPath = entries.GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var bySig = entries.Where(e => e.Sig.Length > 0).GroupBy(e => e.Sig).ToDictionary(g => g.Key, g => g.Select(e => e.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList());
        var bound = new Dictionary<Entry, FaceLink>(); var pending = new List<FaceLink>();
        foreach (var l in store.LoadFaceLinks())
        {
            if (byPath.TryGetValue(l.Path, out var inPath) && SigOk(l.Sig, inPath[0].Sig) && Match(inPath, l) is { } e) { if (!bound.ContainsKey(e)) bound[e] = l; continue; }
            if (l.Source != LinkSource.Auto && l.Sig != null) pending.Add(l);
        }
        foreach (var l in pending)       // the path is gone (or holds another picture): follow the same content elsewhere
            if (bySig.TryGetValue(l.Sig!, out var paths))
                foreach (var p in paths) if (Match(byPath[p], l) is { } e && (!bound.TryGetValue(e, out var held) || held.Source == LinkSource.Auto)) { bound[e] = l; break; }   // a user decision outranks the automatic link the surviving copy holds
        foreach (var (e, l) in bound)
        {
            if (l.Source != LinkSource.Auto) d.Stored[e] = l;
            if (l.Source == LinkSource.Excluded) d.Excluded.Add(e);
            else if (l.Source == LinkSource.User && l.PersonId is { } pid) d.Pinned[e] = pid;
            else if (l.Source == LinkSource.Auto && l.PersonId is { } ap) d.Auto[e] = ap;
        }
        foreach (var r in store.LoadFaceRejects())
        {
            Entry? e = null; var probe = new FaceLink(r.Path, r.Index, r.Cx, r.Cy, null, LinkSource.Auto, null);
            if (byPath.TryGetValue(r.Path, out var inPath) && SigOk(r.Sig, inPath[0].Sig)) e = Match(inPath, probe);
            if (e == null && r.Sig != null && bySig.TryGetValue(r.Sig, out var paths)) foreach (var p in paths) if (Match(byPath[p], probe) is { } m) { e = m; break; }
            if (e == null) continue;
            if (!d.Rejects.TryGetValue(e, out var s)) d.Rejects[e] = s = new(); s.Add(r.PersonId);
            d.RejectRows.Add((r, e));
        }
        return d;
    }
    static bool SigOk(string? stored, string current) => stored == null || current.Length == 0 || stored == current;

    /// <summary>Groups all faces of the photos under <paramref name="roots"/> again, keeping every user decision. Safe to run any time; repeats give the same groups and the same person ids.</summary>
    public PeopleSummary Rebuild(IReadOnlyList<string> roots, CancellationToken ct = default)
    {
        lock (_rebuild) return RebuildCore(roots, ct);       // one grouping at a time: two at once would create and delete each other's groups
    }
    private readonly object _rebuild = new();

    private PeopleSummary RebuildCore(IReadOnlyList<string> roots, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var entries = Entries(roots, out int unreadable, out int photos);
        var dec = Resolve(entries);
        var personIdx = new Dictionary<long, int>(); var personOf = new List<long>();
        int Idx(long pid) { if (!personIdx.TryGetValue(pid, out int i)) { personIdx[pid] = i = personOf.Count; personOf.Add(pid); } return i; }
        foreach (var pid in dec.Pinned.Values.Distinct().OrderBy(x => x)) Idx(pid);

        var nodes = new List<FaceNode>(); var nodeEntry = new List<Entry>(); var weak = new List<Entry>();
        foreach (var e in entries)
        {
            if (e.Rec.Embedding == null || dec.Excluded.Contains(e)) continue;
            bool pinned = dec.Pinned.TryGetValue(e, out var pp);
            if (!pinned && (e.Grade != FaceGrade.Good || dec.Rejects.ContainsKey(e))) { weak.Add(e); continue; }   // weak faces, and faces the user removed from someone, never start or drag a group: they only attach where the evidence is clear
            var n = new FaceNode(e.PhotoKey, e.Rec.Embedding) { Locked = pinned ? Idx(pp) : -1 };
            if (dec.Rejects.TryGetValue(e, out var rj)) n.Forbid = rj.Where(personIdx.ContainsKey).Select(x => personIdx[x]).ToHashSet();
            e.Node = nodes.Count; nodes.Add(n); nodeEntry.Add(e);
        }
        var outc = FaceClustering.Cluster(nodes, Params, ct);
        var cents = FaceClustering.Centroids(nodes, outc);
        int labels = outc.Size.Length;
        var photosIn = new HashSet<long>[labels]; for (int g = 0; g < labels; g++) photosIn[g] = new();
        for (int i = 0; i < nodes.Count; i++) photosIn[outc.Label[i]].Add(nodes[i].Photo);
        var labelOf = new Dictionary<Entry, int>(); var conf = new Dictionary<Entry, float?>();
        for (int i = 0; i < nodes.Count; i++) { labelOf[nodeEntry[i]] = outc.Label[i]; conf[nodeEntry[i]] = FaceClustering.Cohesion(nodes[i].Emb, outc.Sums[outc.Label[i]], outc.Size[outc.Label[i]]); }
        foreach (var w in weak)
        {
            ct.ThrowIfCancellationRequested();
            var wn = new FaceNode(w.PhotoKey, w.Rec.Embedding!);
            if (dec.Rejects.TryGetValue(w, out var rj)) wn.Forbid = rj.Where(personIdx.ContainsKey).Select(x => personIdx[x]).ToHashSet();
            int g = FaceClustering.Attach(wn, cents, outc.Size, outc.LockedOfLabel, gi => photosIn[gi].Contains(w.PhotoKey), Params);
            if (g >= 0) { photosIn[g].Add(w.PhotoKey); labelOf[w] = g; conf[w] = FaceClustering.Dot(wn.Emb, cents[g]); }
        }
        // group sizes now include attached weak faces; a group needs two faces (two different photos by construction) to be a person
        var count = new int[labels]; foreach (var kv in labelOf) count[kv.Value]++;
        // stable ids: a new automatic group takes the id of the old automatic group it overlaps most
        var overlap = new Dictionary<(int Label, long Old), int>();
        foreach (var kv in labelOf) if (dec.Auto.TryGetValue(kv.Key, out var old)) { var k = (kv.Value, old); overlap[k] = overlap.GetValueOrDefault(k) + 1; }
        var personOfLabel = new long?[labels]; var usedOld = new HashSet<long>(personOf);
        for (int g = 0; g < labels; g++) if (outc.LockedOfLabel[g] >= 0) personOfLabel[g] = personOf[outc.LockedOfLabel[g]];
        foreach (var o in overlap.OrderByDescending(x => x.Value).ThenBy(x => x.Key.Label))
            if (personOfLabel[o.Key.Label] == null && count[o.Key.Label] >= 2 && usedOld.Add(o.Key.Old)) personOfLabel[o.Key.Label] = o.Key.Old;
        var existing = store.ListPeopleRows().Select(p => p.Id).ToHashSet();
        for (int g = 0; g < labels; g++) if (personOfLabel[g] == null && count[g] >= 2) personOfLabel[g] = store.CreatePersonRow();
        var links = new List<FaceLink>();
        foreach (var kv in labelOf)
        {
            var e = kv.Key; if (dec.Pinned.ContainsKey(e) || personOfLabel[kv.Value] is not { } pid) continue;
            links.Add(new FaceLink(e.Path, e.Index, e.Rec.CenterX, e.Rec.CenterY, pid, LinkSource.Auto, conf.GetValueOrDefault(e)));
        }
        // keep stored decisions in step with the current numbering (a re-analysis can number faces differently): old rows out, new rows in, one transaction
        var rekey = new List<(FaceLink, FaceLink)>();
        foreach (var kv in dec.Stored)
        {
            var e = kv.Key; var o = kv.Value;
            if (o.Index != e.Index || !string.Equals(o.Path, e.Path, StringComparison.OrdinalIgnoreCase) || (e.Sig.Length > 0 && o.Sig != e.Sig) || MathF.Abs(o.Cx - e.Rec.CenterX) > 0.001f || MathF.Abs(o.Cy - e.Rec.CenterY) > 0.001f)
                rekey.Add((o, new FaceLink(e.Path, e.Index, e.Rec.CenterX, e.Rec.CenterY, o.PersonId, o.Source, null, e.Sig.Length > 0 ? e.Sig : null)));
        }
        store.RewriteUserLinks(rekey);
        var rejRekey = new List<(FaceReject, FaceReject)>();
        foreach (var (o, e) in dec.RejectRows)
            if (o.Index != e.Index || !string.Equals(o.Path, e.Path, StringComparison.OrdinalIgnoreCase) || (e.Sig.Length > 0 && o.Sig != e.Sig))
                rejRekey.Add((o, new FaceReject(e.Path, e.Index, e.Rec.CenterX, e.Rec.CenterY, o.PersonId, e.Sig.Length > 0 ? e.Sig : null)));
        store.RewriteRejects(rejRekey);
        store.ReplaceAutoLinks(links, roots);
        Invalidate();
        int people = personOfLabel.Count(x => x != null) ;
        int review = links.Count(l => l.Confidence is { } c && c < ReviewBelow);
        int unsorted = entries.Count(e => e.Rec.Embedding != null && e.Rec.Score >= ListFromScore && !dec.Excluded.Contains(e) && !dec.Pinned.ContainsKey(e) && !(labelOf.TryGetValue(e, out var lab) && personOfLabel[lab] != null));
        log.Info($"People: {entries.Count} faces, {people} groups, {unsorted} unsorted, {review} to review, {sw.Elapsed.TotalSeconds:0.0}s");
        return new PeopleSummary(photos, entries.Count, entries.Count(e => e.Rec.Embedding != null), people, unsorted, review, dec.Excluded.Count, unreadable, sw.Elapsed);
    }

    // ---------------- reading ----------------
    FaceItem Item(Entry e, FaceLink? l, bool review) => new(e.Path, e.Index, e.Rec.Box, e.Grade, FaceQuality.Rank(e.Rec), l?.Confidence, l?.PersonId, l?.Source ?? LinkSource.Auto, review, e.FileId, e.Sig.Length > 0 ? e.Sig : null);

    sealed class View { public List<Entry> Entries = new(); public Dictionary<Entry, FaceLink> Link = new(); public Dictionary<long, PersonRow> Rows = new(); public IReadOnlyList<Suggestion>? Suggestions; public int SuggestionsMax; }
    private (List<Entry> Entries, long Links, View View)? _view;

    /// <summary>
    /// The faces joined with the stored links and people. Building it costs a pass over every face (path grouping, link matching): at 100,000 photos that was repeated by every call of the People page (People, Unsorted, Review,
    /// Suggestions ...). It is now kept until a decision changes (<see cref="Touch"/>) or the face data changes (<see cref="Invalidate"/>, or a different number of stored results).
    /// </summary>
    View Load(IReadOnlyList<string> roots)
    {
        var entries = Cached(roots, out _, out _);
        long links; lock (_gate) { links = _links; if (_view is { } cv && ReferenceEquals(cv.Entries, entries) && cv.Links == links) return cv.View; }
        var v = BuildView(entries);
        lock (_gate) if (links == _links) _view = (entries, links, v);       // a decision made while this was built makes it stale: it is used once and rebuilt next time
        return v;
    }

    View BuildView(List<Entry> entries)
    {
        var v = new View { Entries = entries };
        var byPath = entries.GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var bySig = entries.Where(e => e.Sig.Length > 0).GroupBy(e => e.Sig).ToDictionary(g => g.Key, g => g.Select(e => e.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList());
        var pending = new List<FaceLink>();
        foreach (var l in store.LoadFaceLinks())
        {
            if (byPath.TryGetValue(l.Path, out var inPath) && SigOk(l.Sig, inPath[0].Sig) && Match(inPath, l) is { } e) { if (!v.Link.ContainsKey(e)) v.Link[e] = l; continue; }
            if (l.Source != LinkSource.Auto && l.Sig != null) pending.Add(l);
        }
        foreach (var l in pending) if (bySig.TryGetValue(l.Sig!, out var ps)) foreach (var p in ps) if (Match(byPath[p], l) is { } e2 && (!v.Link.TryGetValue(e2, out var held) || held.Source == LinkSource.Auto)) { v.Link[e2] = l; break; }
        foreach (var r in store.ListPeopleRows()) v.Rows[r.Id] = r;
        return v;
    }
    static bool Review(FaceLink? l) => l is { Source: LinkSource.Auto, Confidence: { } c } && c < ReviewBelow;

    /// <summary>The people found (groups of at least two faces or any group the user named or confirmed), largest first. Hidden people are listed only when asked.</summary>
    public IReadOnlyList<PersonItem> People(IReadOnlyList<string> roots, bool includeHidden = false)
    {
        var v = Load(roots); var res = new List<PersonItem>();
        foreach (var g in v.Link.Where(kv => kv.Value.PersonId != null).GroupBy(kv => kv.Value.PersonId!.Value))
        {
            if (!v.Rows.TryGetValue(g.Key, out var row) || (row.Hidden && !includeHidden)) continue;
            var items = g.Select(kv => Item(kv.Key, kv.Value, Review(kv.Value))).ToList();
            var cover = items.OrderByDescending(i => i.Grade == FaceGrade.Good ? 1 : 0).ThenByDescending(i => i.Rank).First();
            res.Add(new PersonItem(g.Key, row.Name, items.Count, g.Select(kv => kv.Key.PhotoKey).Distinct().Count(), cover, items.Count(i => i.NeedsReview), row.Hidden, g.Any(kv => kv.Value.Source == LinkSource.User)));
        }
        return res.OrderByDescending(p => p.Name != null).ThenByDescending(p => p.Photos).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public IReadOnlyList<FaceItem> FacesOf(IReadOnlyList<string> roots, long personId)
    {
        var v = Load(roots);
        return v.Link.Where(kv => kv.Value.PersonId == personId).Select(kv => Item(kv.Key, kv.Value, Review(kv.Value))).OrderBy(i => i.NeedsReview ? 0 : 1).ThenByDescending(i => i.Rank).ToList();
    }

    /// <summary>Faces with a template that belong to nobody yet (small, blurred, turned away, or alone). Best pictures first.</summary>
    public IReadOnlyList<FaceItem> Unsorted(IReadOnlyList<string> roots)
    {
        var v = Load(roots);
        return v.Entries.Where(e => e.Rec.Embedding != null && e.Rec.Score >= ListFromScore && !(v.Link.TryGetValue(e, out var l) && (l.PersonId != null || l.Source == LinkSource.Excluded)))
            .Select(e => Item(e, null, false)).OrderByDescending(i => i.Rank).ToList();
    }

    public IReadOnlyList<FaceItem> Excluded(IReadOnlyList<string> roots)
    {
        var v = Load(roots); return v.Entries.Where(e => v.Link.TryGetValue(e, out var l) && l.Source == LinkSource.Excluded).Select(e => Item(e, v.Link[e], false)).ToList();
    }

    /// <summary>Assigned faces the grouping is least sure about (they sit loosely in their group), least sure first.</summary>
    public IReadOnlyList<FaceItem> ReviewQueue(IReadOnlyList<string> roots)
    {
        var v = Load(roots);
        return v.Link.Where(kv => kv.Value.PersonId != null && Review(kv.Value)).Select(kv => Item(kv.Key, kv.Value, true)).OrderBy(i => i.Confidence ?? 0).ToList();
    }

    /// <summary>For unsorted faces: the person they resemble most, when that resemblance is worth asking about. A question for the user, never an assignment (faces the user removed from a person are never offered that person again; hidden people are not offered).</summary>
    public IReadOnlyList<Suggestion> Suggestions(IReadOnlyList<string> roots, int max = 200)
    {
        var v = Load(roots);
        lock (v) if (v.Suggestions != null && v.SuggestionsMax == max) return v.Suggestions;      // the same state of the faces and decisions gives the same answer: the page asks again for every redraw
        var res = ComputeSuggestions(v, max);
        lock (v) { v.Suggestions = res; v.SuggestionsMax = max; }
        return res;
    }

    IReadOnlyList<Suggestion> ComputeSuggestions(View v, int max)
    {
        var groups = v.Link.Where(kv => kv.Value.PersonId != null).GroupBy(kv => kv.Value.PersonId!.Value).Where(g => v.Rows.TryGetValue(g.Key, out var r) && !r.Hidden).ToList();
        var cents = groups.Select(g =>
        {
            var sum = new float[FaceBlob.Dim]; int n = 0;
            foreach (var kv in g) { if (kv.Key.Rec.Embedding is not { } emb || Review(kv.Value)) continue; for (int i = 0; i < sum.Length; i++) sum[i] += emb[i]; n++; }   // doubtful faces do not define the person
            double ss = 0; foreach (var x in sum) ss += (double)x * x; float inv = ss > 1e-12 ? (float)(1 / Math.Sqrt(ss)) : 0f; for (int i = 0; i < sum.Length; i++) sum[i] *= inv;     // normalised once
            return (Id: g.Key, Unit: sum, n, Photos: g.Select(kv => kv.Key.PhotoKey).ToHashSet());
        }).Where(c => c.n > 0).ToArray();
        var rejected = store.LoadFaceRejects().GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var cand = v.Entries.Where(x => x.Rec.Embedding != null && x.Rec.Score >= ListFromScore && !(v.Link.TryGetValue(x, out var l0) && (l0.PersonId != null || l0.Source == LinkSource.Excluded))).ToList();
        var found = new Suggestion?[cand.Count];
        Parallel.For(0, cand.Count, i =>
        {
            var e = cand[i]; float best = 0; long bp = 0;
            HashSet<long>? no = null;
            if (rejected.TryGetValue(e.Path, out var rl)) no = rl.Where(r => MathF.Abs(r.Cx - e.Rec.CenterX) + MathF.Abs(r.Cy - e.Rec.CenterY) < 0.5f * Math.Max(e.Rec.W, e.Rec.H)).Select(r => r.PersonId).ToHashSet();
            foreach (var c in cents)
            {
                // the cheap test first: the set lookups (same photo / rejected) only matter for the rare centroid that beats the best so far, not for every one of the (faces x people) pairs
                float s = FaceClustering.Dot(e.Rec.Embedding!, c.Unit);
                if (s <= best) continue;
                if (c.Photos.Contains(e.PhotoKey) || (no != null && no.Contains(c.Id))) continue;
                best = s; bp = c.Id;
            }
            if (best >= SuggestFrom) found[i] = new Suggestion(Item(e, null, false), bp, v.Rows[bp].Name, best);
        });
        return found.Where(x => x != null).Select(x => x!).OrderByDescending(s => s.Similarity).Take(max).ToList();
    }

    /// <summary>Every face found in one photo, with the person it was assigned to (if any).</summary>
    public IReadOnlyList<FaceItem> FacesInPhoto(IReadOnlyList<string> roots, string path)
    {
        var v = Load(roots);
        return v.Entries.Where(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase)).Select(e => { v.Link.TryGetValue(e, out var l); return Item(e, l, Review(l)); }).ToList();
    }

    // ---------------- corrections ----------------
    // Every correction takes the same lock as Rebuild: a grouping that started before the click can never write back an older state over the user's decision.
    static float Cx(FaceItem f) => f.Box.X + f.Box.W / 2; static float Cy(FaceItem f) => f.Box.Y + f.Box.H / 2;

    /// <summary>Names a person and confirms the group: its faces stop being re-decided automatically (except the ones flagged for review). An empty name only removes the name.</summary>
    public void Rename(IReadOnlyList<string> roots, long personId, string? name)
    {
        lock (_rebuild)
        {
            store.RenamePerson(personId, name);
            if (!string.IsNullOrWhiteSpace(name))
                foreach (var f in FacesOf(roots, personId)) if (!f.NeedsReview && f.Source == LinkSource.Auto) store.SetUserLink(f.Path, f.Index, Cx(f), Cy(f), personId, LinkSource.User, f.Sig);
            Touch();
        }
    }
    /// <summary>
    /// What a face correction changed, kept so it can be taken back exactly (<see cref="Undo"/>): the previous link and rejection rows of every face it touched, including decisions the user made earlier.
    /// It is valid only while nothing else has changed the decisions or the face data since (another correction, a regrouping, new analysis): then <see cref="Undo"/> declines instead of guessing.
    /// </summary>
    public sealed class PeopleUndo
    {
        internal PeopleUndo(Store.FaceState before, long version, long generation, int faces, long? createdPerson) { Before = before; Version = version; Generation = generation; Faces = faces; CreatedPerson = createdPerson; }
        internal Store.FaceState Before { get; }
        internal long Version { get; }
        /// <summary>The generation of the decisions in the DATABASE right after the correction: another window's later change makes <see cref="Undo"/> decline.</summary>
        internal long Generation { get; }
        /// <summary>How many faces the correction was about.</summary>
        public int Faces { get; }
        /// <summary>The person the correction created (a new person made from faces), if any.</summary>
        public long? CreatedPerson { get; }
    }

    sealed class KeyComparer : IEqualityComparer<(string Path, int Index)>
    {
        public static readonly KeyComparer Instance = new();
        public bool Equals((string Path, int Index) a, (string Path, int Index) b) => a.Index == b.Index && string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Path, int Index) k) => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Path), k.Index);
    }

    /// <summary>
    /// A decision follows its photo: after a photo was moved or renamed (and before the next regrouping) the row that decides about a face still sits under the OLD path, and the faces read it by content signature.
    /// A correction written only under the new path would leave that old row binding the face (a removal would be ignored, a restore would come back). So before a batch is applied, every stored row that RESOLVES to the
    /// same face (same rules as reading and regrouping) is added to it: link rows are cleared (they are recorded for undo with the rest of the batch), and a rejection of a person the face is being assigned to is deleted.
    /// </summary>
    void AddResolvingRows(Store.FaceBatch b)
    {
        IReadOnlyList<string>? roots; lock (_gate) roots = _roots;
        if (roots == null) return;
        var keys = new HashSet<(string, int)>(KeyComparer.Instance);
        foreach (var l in b.Links) keys.Add((l.Path, l.Index)); foreach (var c in b.Clears) keys.Add(c); foreach (var r in b.Rejects) keys.Add((r.Path, r.Index)); foreach (var d in b.RejectDeletes) keys.Add((d.Path, d.Index));
        if (keys.Count == 0) return;
        var entries = Cached(roots, out _, out _);
        var want = new HashSet<Entry>(); foreach (var e in entries) if (keys.Contains((e.Path, e.Index))) want.Add(e);
        if (want.Count == 0) return;
        var byPath = entries.GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var bySig = entries.Where(e => e.Sig.Length > 0).GroupBy(e => e.Sig).ToDictionary(g => g.Key, g => g.Select(e => e.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList());
        Entry? Bind(string path, int index, float cx, float cy, string? sig, bool anySource)
        {
            var probe = new FaceLink(path, index, cx, cy, null, LinkSource.Auto, null);
            if (byPath.TryGetValue(path, out var inPath) && SigOk(sig, inPath[0].Sig) && Match(inPath, probe) is { } e) return e;
            if (anySource && sig != null && bySig.TryGetValue(sig, out var paths)) foreach (var pp in paths) if (Match(byPath[pp], probe) is { } e2) return e2;
            return null;
        }
        bool SameKey(string path, int index, Entry e) => index == e.Index && string.Equals(path, e.Path, StringComparison.OrdinalIgnoreCase);
        foreach (var l in store.LoadFaceLinks())
            if (Bind(l.Path, l.Index, l.Cx, l.Cy, l.Sig, l.Source != LinkSource.Auto) is { } e && want.Contains(e) && !SameKey(l.Path, l.Index, e)) b.Clears.Add((l.Path, l.Index));
        var assigned = new Dictionary<(string, int), HashSet<long>>(KeyComparer.Instance); var added = new Dictionary<(string, int), HashSet<long>>(KeyComparer.Instance);
        foreach (var l in b.Links) if (l.PersonId is > 0) { if (!assigned.TryGetValue((l.Path, l.Index), out var hs)) assigned[(l.Path, l.Index)] = hs = new(); hs.Add(l.PersonId.Value); }
        foreach (var r in b.Rejects) { if (!added.TryGetValue((r.Path, r.Index), out var hs)) added[(r.Path, r.Index)] = hs = new(); hs.Add(r.PersonId); }
        if (assigned.Count == 0) return;
        foreach (var r in store.LoadFaceRejects())
            if (Bind(r.Path, r.Index, r.Cx, r.Cy, r.Sig, true) is { } e && want.Contains(e) && assigned.TryGetValue((e.Path, e.Index), out var persons) && persons.Contains(r.PersonId)
                && !(added.TryGetValue((e.Path, e.Index), out var keep) && keep.Contains(r.PersonId)))
                b.RejectDeletes.Add((r.Path, r.Index, r.PersonId));
    }

    static FaceLink Link(FaceItem f, long? personId, LinkSource source) => new(f.Path, f.Index, Cx(f), Cy(f), personId, source, null, f.Sig);
    static FaceReject Reject(FaceItem f, long personId) => new(f.Path, f.Index, Cx(f), Cy(f), personId, f.Sig);

    /// <summary>Applies a batch in one transaction (all or nothing), then marks the decisions as changed. The returned token undoes exactly this change.</summary>
    PeopleUndo Run(Store.FaceBatch b, int faces)
    {
        lock (_rebuild)
        {
            AddResolvingRows(b);
            var (before, created, generation) = store.ApplyFaceBatch(b);
            Touch();
            long v; lock (_gate) v = _links;
            return new PeopleUndo(before, v, generation, faces, created);
        }
    }

    /// <summary>Takes a correction back: every face it touched returns to its previous decisions (links, confirmations, rejections), in one transaction. False when something else changed the decisions or the face data since (nothing is changed then).</summary>
    public bool Undo(PeopleUndo undo)
    {
        lock (_rebuild)
        {
            lock (_gate) if (undo.Version != _links) return false;
            if (!store.RestoreFaces(undo.Before, undo.Generation)) return false;       // checked inside the transaction against the database: a second window counts too
            Touch();
            return true;
        }
    }

    /// <summary>Confirms many faces for one person in one transaction (same result as <see cref="Assign"/> for each).</summary>
    public PeopleUndo AssignMany(IReadOnlyList<FaceItem> faces, long personId)
    {
        var b = new Store.FaceBatch(); foreach (var f in faces) b.Links.Add(Link(f, personId, LinkSource.User));
        return Run(b, faces.Count);
    }
    /// <summary>Confirms faces for different people in one transaction (each face is pinned to the person given with it).</summary>
    public PeopleUndo AssignEach(IReadOnlyList<(FaceItem Face, long PersonId)> faces)
    {
        var b = new Store.FaceBatch(); foreach (var (f, pid) in faces) b.Links.Add(Link(f, pid, LinkSource.User));
        return Run(b, faces.Count);
    }
    /// <summary>Hides many faces (posters, reflections) in one transaction (same result as <see cref="Exclude"/> for each).</summary>
    public PeopleUndo ExcludeMany(IReadOnlyList<FaceItem> faces)
    {
        var b = new Store.FaceBatch(); foreach (var f in faces) b.Links.Add(Link(f, null, LinkSource.Excluded));
        return Run(b, faces.Count);
    }
    /// <summary>Confirms a face belongs to the person (it is pinned there).</summary>
    public PeopleUndo Assign(FaceItem f, long personId) => AssignMany(new[] { f }, personId);
    /// <summary>
    /// "This is not them": the faces leave the person and never rejoin automatically. The rest of the group is confirmed as it stands (faces flagged for review stay open), because the user just looked at it;
    /// that is what makes "never rejoins" enforceable.
    /// </summary>
    public PeopleUndo Remove(IReadOnlyList<string> roots, FaceItem f, long personId) => RemoveMany(roots, new[] { f }, personId);
    public PeopleUndo RemoveMany(IReadOnlyList<string> roots, IReadOnlyList<FaceItem> faces, long personId)
    {
        lock (_rebuild) { var b = new Store.FaceBatch(); AddRemoval(b, roots, faces, personId); return Run(b, faces.Count); }
    }
    /// <summary>"Not this person" for faces of different people (the to-check list): each leaves the person it is in, one transaction for all.</summary>
    public PeopleUndo RemoveFromTheirPeople(IReadOnlyList<string> roots, IReadOnlyList<FaceItem> faces)
    {
        lock (_rebuild)
        {
            var b = new Store.FaceBatch(); int n = 0;
            foreach (var g in faces.Where(f => f.PersonId != null).GroupBy(f => f.PersonId!.Value)) { var l = g.ToList(); AddRemoval(b, roots, l, g.Key); n += l.Count; }
            return Run(b, n);
        }
    }
    /// <summary>Moves faces from one person to another in ONE transaction: they leave <paramref name="from"/> as in <see cref="RemoveMany"/> (never rejoin it) and are confirmed for <paramref name="to"/>. Fails as a whole when <paramref name="to"/> no longer exists.</summary>
    public PeopleUndo MoveMany(IReadOnlyList<string> roots, IReadOnlyList<FaceItem> faces, long from, long to)
    {
        if (from == to) throw new ArgumentException("Choose a different person to move the faces to.");
        lock (_rebuild)
        {
            var b = new Store.FaceBatch(); AddRemoval(b, roots, faces, from);
            foreach (var f in faces) b.Links.Add(Link(f, to, LinkSource.User));
            return Run(b, faces.Count);
        }
    }
    void AddRemoval(Store.FaceBatch b, IReadOnlyList<string> roots, IReadOnlyList<FaceItem> faces, long personId)
    {
        var gone = faces.Select(f => (f.Path, f.Index)).ToHashSet();
        var rest = FacesOf(roots, personId).Where(x => !gone.Contains((x.Path, x.Index))).ToList();
        var pin = rest.Where(x => !x.NeedsReview && x.Source == LinkSource.Auto).ToList(); if (!rest.Any(x => x.Source == LinkSource.User) && pin.Count == 0) pin = rest;
        foreach (var x in pin) b.Links.Add(Link(x, personId, LinkSource.User));
        foreach (var f in faces) { b.Rejects.Add(Reject(f, personId)); b.Clears.Add((f.Path, f.Index)); }
    }
    /// <summary>Hides a face from everything (a poster, a reflection, a false detection). Reversible.</summary>
    public PeopleUndo Exclude(FaceItem f) => ExcludeMany(new[] { f });
    public PeopleUndo Restore(FaceItem f) { var b = new Store.FaceBatch(); b.Clears.Add((f.Path, f.Index)); return Run(b, 1); }
    /// <summary>Merges two people: all faces of <paramref name="from"/> join <paramref name="into"/>, and stay together (merging is the user's statement that they are one person, so doubtful faces count as confirmed).</summary>
    public void Merge(long into, long from) { lock (_rebuild) { store.MergePeopleRows(into, from); Touch(); } }
    /// <summary>Makes a new person from the chosen faces. When they come from a person, they are barred from rejoining that person.</summary>
    public long Split(IEnumerable<FaceItem> faces, long? fromPerson, string? name = null) => SplitUndoable(faces.ToList(), fromPerson, name).PersonId;
    /// <summary>Same as <see cref="Split"/>, in one transaction, with a token that takes it back (the new person disappears with it).</summary>
    public (long PersonId, PeopleUndo Undo) SplitUndoable(IReadOnlyList<FaceItem> faces, long? fromPerson, string? name = null)
    {
        var b = new Store.FaceBatch { CreatePerson = true, NewPersonName = name };
        foreach (var f in faces) { if (fromPerson is { } old) b.Rejects.Add(Reject(f, old)); b.Links.Add(Link(f, Store.FaceBatch.NewPerson, LinkSource.User)); }
        var u = Run(b, faces.Count);
        return (u.CreatedPerson!.Value, u);
    }
    /// <summary>
    /// Non-destructive remedy for "this Windows account cannot read these face templates": drops ONLY the unreadable templates (<see cref="TemplateRepair.DiscardUnreadable"/>) and forgets the snapshot, so the next analysis reads those
    /// photos again. Names, groups, confirmations, exclusions and rejections are kept and re-attach to the new faces. Waits for a grouping in progress. Returns how many photos lost their unreadable data.
    /// </summary>
    public int DiscardUnreadableTemplates(IReadOnlyList<string> roots)
    {
        lock (_rebuild) { int n = TemplateRepair.DiscardUnreadable(store, roots); Invalidate(); return n; }
    }
    public void Hide(long personId, bool hidden) { lock (_rebuild) { store.HidePerson(personId, hidden); Touch(); } }
    /// <summary>Deletes every group, assignment and decision, and the stored face templates (the photos are untouched). Waits for a grouping in progress.</summary>
    public bool EraseAll() { lock (_rebuild) { var wiped = store.ClearPeopleData(); Invalidate(); return wiped; } }
}
