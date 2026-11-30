namespace SwitchUpdater.Services;

/// <summary>
/// Line-based diff (Myers' O(ND) algorithm, the one behind "git diff"): the shortest list of added and removed
/// lines that turns one text into another, grouped into hunks with context like a unified diff.
/// </summary>
public static class LineDiff
{
    public enum Kind { Same, Added, Removed }

    /// <param name="Old">Line number in the old text (1-based), null for added lines.</param>
    /// <param name="New">Line number in the new text (1-based), null for removed lines.</param>
    public readonly record struct Line(Kind Kind, int? Old, int? New, string Text);

    public sealed record Hunk(int OldStart, int NewStart, List<Line> Lines);

    /// <summary>Above this many differences the texts are treated as completely different (bounded time and memory).</summary>
    private const int MaxEdits = 4000;

    public static List<Line> Compare(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        // Common prefix and suffix need no search.
        int pre = 0;
        while (pre < a.Count && pre < b.Count && a[pre] == b[pre]) pre++;
        int suf = 0;
        while (suf < a.Count - pre && suf < b.Count - pre && a[a.Count - 1 - suf] == b[b.Count - 1 - suf]) suf++;

        var result = new List<Line>(Math.Max(a.Count, b.Count) + 8);
        for (int i = 0; i < pre; i++) result.Add(new Line(Kind.Same, i + 1, i + 1, a[i]));

        var x = a.Skip(pre).Take(a.Count - pre - suf).ToArray();
        var y = b.Skip(pre).Take(b.Count - pre - suf).ToArray();
        foreach (var (kind, xi, yi) in Middle(x, y))
            result.Add(kind switch
            {
                Kind.Same => new Line(Kind.Same, pre + xi + 1, pre + yi + 1, x[xi]),
                Kind.Removed => new Line(Kind.Removed, pre + xi + 1, null, x[xi]),
                _ => new Line(Kind.Added, null, pre + yi + 1, y[yi]),
            });

        for (int i = suf; i > 0; i--)
            result.Add(new Line(Kind.Same, a.Count - i + 1, b.Count - i + 1, a[a.Count - i]));
        return result;
    }

    /// <summary>Myers' greedy algorithm with a saved trace for backtracking. Indices are into x and y.</summary>
    private static List<(Kind Kind, int X, int Y)> Middle(string[] x, string[] y)
    {
        int n = x.Length, m = y.Length;
        var ops = new List<(Kind, int, int)>();
        if (n == 0 || m == 0 || Math.Abs(n - m) > MaxEdits)
            return AllReplaced(n, m);

        int max = Math.Min(n + m, MaxEdits);
        int off = max + 1;
        var v = new int[2 * max + 3];
        var trace = new List<int[]>();
        int found = -1;
        for (int d = 0; d <= max && found < 0; d++)
        {
            // Keep v as it was before this round (only the range round d reads: -(d+1)..d+1).
            var snap = new int[2 * d + 3];
            Array.Copy(v, off - d - 1, snap, 0, snap.Length);
            trace.Add(snap);
            for (int k = -d; k <= d; k += 2)
            {
                int xp = k == -d || (k != d && v[off + k - 1] < v[off + k + 1]) ? v[off + k + 1] : v[off + k - 1] + 1;
                int yp = xp - k;
                while (xp < n && yp < m && x[xp] == y[yp]) { xp++; yp++; }
                v[off + k] = xp;
                if (xp >= n && yp >= m) { found = d; break; }
            }
        }
        if (found < 0) return AllReplaced(n, m);

        int cx = n, cy = m;
        for (int d = found; d >= 0; d--)
        {
            var snap = trace[d];
            int Get(int k) => snap[k + d + 1];
            int k = cx - cy;
            int prevK = k == -d || (k != d && Get(k - 1) < Get(k + 1)) ? k + 1 : k - 1;
            int prevX = d == 0 ? 0 : Get(prevK);
            int prevY = d == 0 ? 0 : prevX - prevK;
            while (cx > prevX && cy > prevY) { cx--; cy--; ops.Add((Kind.Same, cx, cy)); }
            if (d > 0)
            {
                if (cx == prevX) ops.Add((Kind.Added, cx, prevY)); // moved down: y[prevY] inserted
                else ops.Add((Kind.Removed, prevX, cy));          // moved right: x[prevX] deleted
            }
            cx = prevX;
            cy = prevY;
        }
        ops.Reverse();
        return ops;
    }

    private static List<(Kind, int, int)> AllReplaced(int n, int m)
    {
        var ops = new List<(Kind, int, int)>(n + m);
        for (int i = 0; i < n; i++) ops.Add((Kind.Removed, i, 0));
        for (int j = 0; j < m; j++) ops.Add((Kind.Added, 0, j));
        return ops;
    }

    /// <summary>Groups changes into hunks with <paramref name="context"/> unchanged lines around them.</summary>
    public static List<Hunk> Hunks(List<Line> lines, int context = 3)
    {
        var hunks = new List<Hunk>();
        int i = 0;
        while (i < lines.Count)
        {
            while (i < lines.Count && lines[i].Kind == Kind.Same) i++;
            if (i >= lines.Count) break;
            int start = Math.Max(0, i - context);
            int end = i;
            // Extend while the next change is within 2*context unchanged lines.
            while (true)
            {
                while (end < lines.Count && lines[end].Kind != Kind.Same) end++;
                int gap = end;
                while (gap < lines.Count && lines[gap].Kind == Kind.Same && gap - end < 2 * context) gap++;
                if (gap < lines.Count && lines[gap].Kind != Kind.Same) { end = gap; continue; }
                end = Math.Min(lines.Count, end + context);
                break;
            }
            var slice = lines.GetRange(start, end - start);
            hunks.Add(new Hunk(slice.FirstOrDefault(l => l.Old is not null).Old ?? 0, slice.FirstOrDefault(l => l.New is not null).New ?? 0, slice));
            i = end;
        }
        return hunks;
    }
}
