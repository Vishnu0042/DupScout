namespace DupScout.App.Results.Logic;

public enum DiffKind { Same, Changed, Removed, Added }

/// <summary>One aligned row of a side-by-side text diff. Left = file A, right = file B.</summary>
public sealed record DiffRow(int? LeftNo, string? Left, int? RightNo, string? Right, DiffKind Kind);

public sealed class DiffResult
{
    public List<DiffRow> Rows { get; } = new();
    public bool TooLarge { get; set; }
    public string? Reason { get; set; }
    public int ChangedLines { get; set; }
    public int OnlyInA { get; set; }
    public int OnlyInB { get; set; }
    public bool Identical => !TooLarge && ChangedLines == 0 && OnlyInA == 0 && OnlyInB == 0;
}

/// <summary>
/// Line-based diff (Myers O(ND) shortest edit script, written for this app). Bounded: inputs above
/// <c>maxLines</c> lines, or needing more than <c>maxEdits</c> edits, return a graceful TooLarge result.
/// </summary>
public static class LineDiff
{
    public static DiffResult Compute(IReadOnlyList<string> a, IReadOnlyList<string> b, int maxLines = 20000, int maxEdits = 2500, CancellationToken ct = default)
    {
        var res = new DiffResult();
        if (a.Count > maxLines || b.Count > maxLines)
        {
            res.TooLarge = true;
            res.Reason = $"Too large to diff here ({Math.Max(a.Count, b.Count):N0} lines; the limit is {maxLines:N0}).";
            return res;
        }

        int pre = 0;
        while (pre < a.Count && pre < b.Count && string.Equals(a[pre], b[pre], StringComparison.Ordinal)) pre++;
        int suf = 0;
        while (suf < a.Count - pre && suf < b.Count - pre && string.Equals(a[a.Count - 1 - suf], b[b.Count - 1 - suf], StringComparison.Ordinal)) suf++;

        for (int i = 0; i < pre; i++) res.Rows.Add(new DiffRow(i + 1, a[i], i + 1, b[i], DiffKind.Same));

        int n = a.Count - pre - suf, m = b.Count - pre - suf;
        var ops = Script(a, b, pre, n, m, maxEdits, ct);
        if (ops == null)
        {
            res.Rows.Clear(); res.TooLarge = true;
            res.Reason = "The two texts differ too much to show a line-by-line comparison.";
            return res;
        }

        // Group consecutive non-equal ops: pair deletions with insertions into "Changed" rows.
        var dels = new List<int>(); var ins = new List<int>();
        void Flush()
        {
            int pair = Math.Min(dels.Count, ins.Count);
            for (int i = 0; i < pair; i++)
            {
                res.Rows.Add(new DiffRow(dels[i] + 1, a[dels[i]], ins[i] + 1, b[ins[i]], DiffKind.Changed)); res.ChangedLines++;
            }
            for (int i = pair; i < dels.Count; i++) { res.Rows.Add(new DiffRow(dels[i] + 1, a[dels[i]], null, null, DiffKind.Removed)); res.OnlyInA++; }
            for (int i = pair; i < ins.Count; i++) { res.Rows.Add(new DiffRow(null, null, ins[i] + 1, b[ins[i]], DiffKind.Added)); res.OnlyInB++; }
            dels.Clear(); ins.Clear();
        }
        foreach (var (kind, ai, bi) in ops)
        {
            switch (kind)
            {
                case 0: Flush(); res.Rows.Add(new DiffRow(ai + 1, a[ai], bi + 1, b[bi], DiffKind.Same)); break;
                case 1: dels.Add(ai); break;
                default: ins.Add(bi); break;
            }
        }
        Flush();

        for (int i = 0; i < suf; i++)
        {
            int ai = a.Count - suf + i, bi = b.Count - suf + i;
            res.Rows.Add(new DiffRow(ai + 1, a[ai], bi + 1, b[bi], DiffKind.Same));
        }
        return res;
    }

    // op kinds: 0 equal, 1 delete from A, 2 insert from B. Indices are absolute (prefix already added).
    private static List<(int Kind, int A, int B)>? Script(IReadOnlyList<string> a, IReadOnlyList<string> b, int off, int n, int m, int maxEdits, CancellationToken ct)
    {
        var ops = new List<(int, int, int)>();
        if (n == 0 && m == 0) return ops;
        if (n == 0) { for (int j = 0; j < m; j++) ops.Add((2, -1, off + j)); return ops; }
        if (m == 0) { for (int i = 0; i < n; i++) ops.Add((1, off + i, -1)); return ops; }

        int max = Math.Min(n + m, maxEdits);
        int shift = max + 1;
        var v = new int[2 * max + 3];
        var trace = new List<int[]>();
        bool found = false;
        for (int d = 0; d <= max && !found; d++)
        {
            ct.ThrowIfCancellationRequested();
            var snap = new int[2 * d + 3];
            Array.Copy(v, shift - d - 1, snap, 0, snap.Length);
            trace.Add(snap);
            for (int k = -d; k <= d; k += 2)
            {
                int x = (k == -d || (k != d && v[shift + k - 1] < v[shift + k + 1])) ? v[shift + k + 1] : v[shift + k - 1] + 1;
                int y = x - k;
                while (x < n && y < m && string.Equals(a[off + x], b[off + y], StringComparison.Ordinal)) { x++; y++; }
                v[shift + k] = x;
                if (x >= n && y >= m) { found = true; break; }
            }
        }
        if (!found) return null;

        int cx = n, cy = m;
        for (int d = trace.Count - 1; d >= 0; d--)
        {
            var snap = trace[d]; int baseIdx = d + 1; // snap[j] holds v[k] for k = j - (d + 1)
            int k = cx - cy;
            int prevK = (k == -d || (k != d && snap[baseIdx + k - 1] < snap[baseIdx + k + 1])) ? k + 1 : k - 1;
            int prevX = snap[baseIdx + prevK]; int prevY = prevX - prevK;
            while (cx > prevX && cy > prevY) { ops.Add((0, off + cx - 1, off + cy - 1)); cx--; cy--; }
            if (d > 0)
            {
                if (cx == prevX) ops.Add((2, -1, off + prevY));       // insertion of b[prevY]
                else ops.Add((1, off + prevX, -1));                    // deletion of a[prevX]
            }
            cx = prevX; cy = prevY;
        }
        ops.Reverse();
        return ops;
    }
}
