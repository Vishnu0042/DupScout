using System.Numerics;

namespace DupScout.Core.Ai.Faces;

/// <summary>One face as the clustering sees it. <see cref="Locked"/> &gt;= 0 pins the face to that group (a person the user decided); <see cref="Forbid"/> lists groups it must never join.</summary>
public sealed class FaceNode(long photo, float[] emb)
{
    public long Photo = photo; public float[] Emb = emb;
    public int Locked = -1; public HashSet<int>? Forbid;
}

public sealed class ClusterParams
{
    /// <summary>Average cosine similarity between two groups needed to merge them (before the small-group penalty).</summary>
    public double Link = 0.36;
    /// <summary>Extra similarity demanded of small groups: threshold = Link + SmallPenalty / min(group sizes). Two lone faces are the least reliable evidence.</summary>
    public double SmallPenalty = 0.14;
    public int Neighbours = 40;
    /// <summary>Pairs below this similarity are never candidates.</summary>
    public double Floor = 0.18;
    /// <summary>A weak face joins a group only above this similarity to the group's average ...</summary>
    public double Attach = 0.46;
    /// <summary>... and only if the best group beats the second best by this much.</summary>
    public double AttachMargin = 0.06;
}

public sealed record ClusterOutcome(int[] Label, int[] Size, int[] LockedOfLabel, float[][] Sums);

/// <summary>
/// Average-linkage agglomerative clustering of face templates with hard constraints:
/// two faces of one photo are never the same person; two different locked groups never merge; a face never joins a group it was removed from.
/// Average linkage between unit vectors equals dot(sumA, sumB) / (|A||B|), so no pairwise matrix is kept: candidate pairs come from a k-nearest-neighbour graph, memory is O(n k).
/// </summary>
public static class FaceClustering
{
    sealed class Cl { public float[] Sum = null!; public int Size; public HashSet<long> Photos = null!; public int Locked = -1; public HashSet<int>? Forbid; public int Ver; public bool Alive = true; public HashSet<int> Adj = new(); }

    public static float Dot(float[] a, float[] b)
    {
        int i = 0, n = a.Length; float s = 0; int w = Vector<float>.Count;
        var acc = Vector<float>.Zero;
        for (; i <= n - w; i += w) acc += new Vector<float>(a, i) * new Vector<float>(b, i);
        s = Vector.Sum(acc);
        for (; i < n; i++) s += a[i] * b[i];
        return s;
    }

    public static ClusterOutcome Cluster(IReadOnlyList<FaceNode> nodes, ClusterParams p, CancellationToken ct = default)
    {
        int n = nodes.Count, dim = n > 0 ? nodes[0].Emb.Length : 0;
        var cid = new int[n]; var parent = new int[n]; var cl = new List<Cl>(n);
        for (int i = 0; i < n; i++) { cid[i] = i; parent[i] = i; cl.Add(new Cl { Sum = (float[])nodes[i].Emb.Clone(), Size = 1, Photos = new HashSet<long> { nodes[i].Photo }, Locked = nodes[i].Locked, Forbid = nodes[i].Forbid != null ? new HashSet<int>(nodes[i].Forbid!) : null }); }
        // faces the user pinned to the same person start as one group (the user's word beats the photo rule)
        var firstOf = new Dictionary<int, int>();
        for (int i = 0; i < n; i++)
        {
            int g = nodes[i].Locked; if (g < 0) continue;
            if (!firstOf.TryGetValue(g, out int f)) { firstOf[g] = i; continue; }
            Absorb(cl, f, i); cl[i].Alive = false; cid[i] = f; parent[i] = f;
        }
        // k nearest neighbours (blocked brute force; vectors are unit length)
        var nbr = new int[n][];
        int k = Math.Min(p.Neighbours, Math.Max(0, n - 1));
        Parallel.For(0, n, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) },
            () => new float[n], (i, st, buf) =>
            {
                var ei = nodes[i].Emb;
                for (int j = 0; j < n; j++) buf[j] = j == i ? -2f : Dot(ei, nodes[j].Emb);
                var heap = new PriorityQueue<int, float>();
                for (int j = 0; j < n; j++) { if (buf[j] < p.Floor) continue; if (heap.Count < k) heap.Enqueue(j, buf[j]); else if (k > 0 && heap.TryPeek(out _, out var lo) && buf[j] > lo) { heap.Dequeue(); heap.Enqueue(j, buf[j]); } }
                var arr = new int[heap.Count]; for (int t = 0; t < arr.Length; t++) arr[t] = heap.Dequeue();
                nbr[i] = arr; return buf;
            }, _ => { });
        for (int i = 0; i < n; i++) foreach (int j in nbr[i]) { int a = cid[i], b = cid[j]; if (a == b) continue; cl[a].Adj.Add(b); cl[b].Adj.Add(a); }
        var pq = new PriorityQueue<(int A, int B, int VA, int VB), double>();
        double Sim(int a, int b) => Dot(cl[a].Sum, cl[b].Sum) / ((double)cl[a].Size * cl[b].Size);
        void Push(int a, int b) { double s = Sim(a, b); if (s >= p.Link) pq.Enqueue((a, b, cl[a].Ver, cl[b].Ver), -s); }
        for (int a = 0; a < n; a++) if (cl[a].Alive) foreach (int b in cl[a].Adj) if (a < b) Push(a, b);
        while (pq.TryDequeue(out var e, out var negs))
        {
            ct.ThrowIfCancellationRequested();
            double s = -negs; var (a, b, va, vb) = e;
            if (!cl[a].Alive || !cl[b].Alive || cl[a].Ver != va || cl[b].Ver != vb) continue;
            if (s < p.Link + p.SmallPenalty / Math.Min(cl[a].Size, cl[b].Size)) continue;
            if (Blocked(cl[a], cl[b])) continue;
            // keep the group with the larger photo set; the other disappears into it
            int keep = cl[a].Photos.Count >= cl[b].Photos.Count ? a : b, gone = keep == a ? b : a;
            Absorb(cl, keep, gone); cl[gone].Alive = false; cl[keep].Ver++;
            foreach (int x in cl[gone].Adj) { if (x == keep) continue; cl[x].Adj.Remove(gone); cl[x].Adj.Add(keep); cl[keep].Adj.Add(x); }
            cl[keep].Adj.Remove(gone); cl[keep].Adj.Remove(keep); cl[gone].Adj.Clear();
            parent[gone] = keep;
            foreach (int x in cl[keep].Adj) Push(keep, x);
        }
        // labels
        var label = new int[n]; var map = new Dictionary<int, int>(); var size = new List<int>(); var locked = new List<int>(); var sums = new List<float[]>();
        for (int i = 0; i < n; i++)
        {
            int r = i; while (parent[r] != r) r = parent[r];
            if (!map.TryGetValue(r, out int lab)) { map[r] = lab = map.Count; size.Add(cl[r].Size); locked.Add(cl[r].Locked); sums.Add(cl[r].Sum); }
            label[i] = lab;
        }
        return new ClusterOutcome(label, size.ToArray(), locked.ToArray(), sums.ToArray());
    }

    static void Absorb(List<Cl> cl, int keep, int gone)
    {
        var K = cl[keep]; var G = cl[gone];
        for (int d = 0; d < K.Sum.Length; d++) K.Sum[d] += G.Sum[d];
        K.Size += G.Size;
        if (K.Photos.Count < G.Photos.Count) { (K.Photos, G.Photos) = (G.Photos, K.Photos); }
        foreach (var ph in G.Photos) K.Photos.Add(ph);
        if (K.Locked < 0) K.Locked = G.Locked;
        if (G.Forbid != null) { K.Forbid ??= new(); K.Forbid.UnionWith(G.Forbid); }
    }

    static bool Blocked(Cl a, Cl b)
    {
        if (a.Locked >= 0 && b.Locked >= 0 && a.Locked != b.Locked) return true;
        if (b.Locked >= 0 && a.Forbid != null && a.Forbid.Contains(b.Locked)) return true;
        if (a.Locked >= 0 && b.Forbid != null && b.Forbid.Contains(a.Locked)) return true;
        var (s, l) = a.Photos.Count <= b.Photos.Count ? (a.Photos, b.Photos) : (b.Photos, a.Photos);
        foreach (var ph in s) if (l.Contains(ph)) return true;     // one photo cannot show the same person twice
        return false;
    }

    /// <summary>Group average templates (unit length) for a clustering outcome.</summary>
    public static float[][] Centroids(IReadOnlyList<FaceNode> nodes, ClusterOutcome o)
    {
        int k = o.Size.Length, dim = nodes.Count > 0 ? nodes[0].Emb.Length : 0;
        var c = new float[k][]; for (int i = 0; i < k; i++) c[i] = new float[dim];
        for (int i = 0; i < nodes.Count; i++) { var t = c[o.Label[i]]; var e = nodes[i].Emb; for (int d = 0; d < dim; d++) t[d] += e[d]; }
        for (int i = 0; i < k; i++) { double ss = 0; foreach (var x in c[i]) ss += (double)x * x; float inv = ss > 1e-12 ? (float)(1 / Math.Sqrt(ss)) : 0; for (int d = 0; d < dim; d++) c[i][d] *= inv; }
        return c;
    }

    /// <summary>
    /// Decides where a weak face (small, blurred or turned away) may go: the group whose average it matches best, only if that match is strong, clearly better than the runner-up,
    /// the group does not already contain this photo's face, and the user never removed the face from it. Returns the group index or -1 (unsorted; never guessed).
    /// </summary>
    public static int Attach(FaceNode weak, float[][] centroids, int[] sizes, int[] lockedOfLabel, Func<int, bool> photoAlreadyIn, ClusterParams p)
    {
        double best = -1, second = -1; int bi = -1;
        for (int g = 0; g < centroids.Length; g++)
        {
            if (sizes[g] < 2 && lockedOfLabel[g] < 0) continue;
            if (weak.Forbid != null && lockedOfLabel[g] >= 0 && weak.Forbid.Contains(lockedOfLabel[g])) continue;
            if (photoAlreadyIn(g)) continue;
            double s = Dot(weak.Emb, centroids[g]);
            if (s > best) { second = best; best = s; bi = g; } else if (s > second) second = s;
        }
        return bi >= 0 && best >= p.Attach && best - Math.Max(second, 0) >= p.AttachMargin ? bi : -1;
    }

    /// <summary>Average similarity of a face to the other members of its group (null for a group of one): low values flag faces worth a second look.</summary>
    public static float? Cohesion(float[] emb, float[] groupSum, int size) => size < 2 ? null : (Dot(emb, groupSum) - 1f) / (size - 1);
}
