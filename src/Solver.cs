using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;

namespace ParallelSudoku;

public enum SolveStatus { Solved, Unsolvable, Timeout }

/// <summary>Per-task node counter. Only used for analysis runs, never during timed runs.</summary>
public sealed class NodeCounter { public long N; }

public sealed record SolveResult(SolveStatus Status, int[,]? Grid, double Ms, long Nodes);

/// <summary>
/// The single search routine shared by the sequential and the parallel solver (report Section 4.2).
/// Candidates are kept as bits of an int, MRV picks the next cell, the recursion is plain backtracking.
/// </summary>
public static class SolverCore
{
    /// <summary>Bit mask of the legal values (bits 1..n) for cell (r,c).</summary>
    public static int Candidates(int[,] g, int r, int c)
    {
        int n = g.GetLength(0), b = Board.BoxSize(n), used = 0;
        for (int i = 0; i < n; i++)
            used |= (1 << g[r, i]) | (1 << g[i, c]);
        int r0 = r - r % b, c0 = c - c % b;
        for (int i = 0; i < b; i++)
            for (int j = 0; j < b; j++)
                used |= 1 << g[r0 + i, c0 + j];
        return ~used & ((1 << (n + 1)) - 2);
    }

    /// <summary>
    /// Minimum Remaining Values: the empty cell with the fewest candidates; ties go to the first such cell
    /// in row-major order. Returns false when the grid has no empty cell.
    /// </summary>
    public static bool SelectCell(int[,] g, out int row, out int col, out int mask)
    {
        int n = g.GetLength(0), best = int.MaxValue;
        row = col = -1; mask = 0;
        for (int r = 0; r < n; r++)
            for (int c = 0; c < n; c++)
            {
                if (g[r, c] != 0) continue;
                int m = Candidates(g, r, c);
                int k = BitOperations.PopCount((uint)m);
                if (k < best)
                {
                    best = k; row = r; col = c; mask = m;
                    if (k == 0) return true;      // cannot be beaten, dead end found
                }
            }
        return row >= 0;
    }

    /// <summary>Recursive backtracking. On success the board is left solved; on failure it is restored.</summary>
    public static bool Solve(int[,] g, CancellationToken ct, NodeCounter? counter = null)
    {
        if (ct.IsCancellationRequested) return false;
        if (counter != null) counter.N++;
        if (!SelectCell(g, out int r, out int c, out int mask)) return true;
        int n = g.GetLength(0);
        for (int v = 1; v <= n; v++)
        {
            if ((mask & (1 << v)) == 0) continue;
            g[r, c] = v;
            if (Solve(g, ct, counter)) return true;
        }
        g[r, c] = 0;                               // backtrack
        return false;
    }

    /// <summary>
    /// Counts solutions up to <paramref name="limit"/> within a node budget (used by the puzzle generator).
    /// Returns -1 if the budget ran out before the answer was certain.
    /// </summary>
    public static int CountSolutions(int[,] puzzle, int limit, long nodeBudget)
    {
        var work = (int[,])puzzle.Clone();
        long budget = nodeBudget;
        bool exhausted = false;
        int found = 0;

        void Rec()
        {
            if (found >= limit || exhausted) return;
            if (--budget < 0) { exhausted = true; return; }
            if (!SelectCell(work, out int r, out int c, out int mask)) { found++; return; }
            int n = work.GetLength(0);
            for (int v = 1; v <= n; v++)
            {
                if ((mask & (1 << v)) == 0) continue;
                work[r, c] = v;
                Rec();
                if (found >= limit || exhausted) { work[r, c] = 0; return; }
            }
            work[r, c] = 0;
        }

        Rec();
        return exhausted && found < limit ? -1 : found;
    }
}

/// <summary>Single-threaded baseline (report Section 5).</summary>
public static class SequentialSolver
{
    public static SolveResult Solve(int[,] puzzle, CancellationToken ct = default, bool countNodes = false)
    {
        var g = (int[,])puzzle.Clone();
        var counter = countNodes ? new NodeCounter() : null;
        var sw = Stopwatch.StartNew();
        bool ok = SolverCore.Solve(g, ct, counter);
        sw.Stop();
        var status = ok ? SolveStatus.Solved : ct.IsCancellationRequested ? SolveStatus.Timeout : SolveStatus.Unsolvable;
        return new SolveResult(status, ok ? g : null, sw.Elapsed.TotalMilliseconds, counter?.N ?? 0);
    }
}

/// <summary>
/// Shared-memory task-parallel solver on the .NET TPL (report Section 6).
/// Frontier expansion by MRV, one cloned board per task, NoBuffering hand-out, locked result, cooperative cancellation.
/// </summary>
public static class ParallelSolver
{
    public const int DefaultFrontierFactor = 8;

    public static SolveResult Solve(int[,] puzzle, int workers, CancellationToken outer = default,
                                    bool countNodes = false, int frontierFactor = DefaultFrontierFactor)
    {
        var sw = Stopwatch.StartNew();
        long nodes = 0;

        SolveResult Done(SolveStatus st, int[,]? grid)
        {
            sw.Stop();
            return new SolveResult(st, grid, sw.Elapsed.TotalMilliseconds, nodes);
        }

        // ---- Phase 1: serial frontier expansion (level by level, MRV cell of every board) ----
        var frontier = new List<int[,]> { (int[,])puzzle.Clone() };
        while (frontier.Count > 0 && frontier.Count < frontierFactor * workers)
        {
            var next = new List<int[,]>();
            foreach (var s in frontier)
            {
                if (outer.IsCancellationRequested) return Done(SolveStatus.Timeout, null);
                nodes++;
                if (!SolverCore.SelectCell(s, out int r, out int c, out int mask)) return Done(SolveStatus.Solved, s);
                for (int v = 1; v <= s.GetLength(0); v++)
                {
                    if ((mask & (1 << v)) == 0) continue;
                    var child = (int[,])s.Clone();        // independent state for every task
                    child[r, c] = v;
                    next.Add(child);
                }
            }
            frontier = next;
        }
        if (frontier.Count == 0) return Done(SolveStatus.Unsolvable, null);

        // ---- Phase 2: parallel search of the independent boards ----
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var gate = new object();
        int[,]? solution = null;
        var options = new ParallelOptions { MaxDegreeOfParallelism = workers };
        Partitioner<int[,]> source = Partitioner.Create(frontier, EnumerablePartitionerOptions.NoBuffering);

        Parallel.ForEach(source, options, (board, loop) =>
        {
            if (cts.IsCancellationRequested) return;
            var counter = countNodes ? new NodeCounter() : null;
            bool ok = SolverCore.Solve(board, cts.Token, counter);
            if (counter != null) Interlocked.Add(ref nodes, counter.N);
            if (!ok) return;
            lock (gate) { solution ??= board; }      // first result wins
            cts.Cancel();                            // ask running searches to unwind
            loop.Stop();                             // start no new iterations
        });

        if (solution != null) return Done(SolveStatus.Solved, solution);
        return Done(outer.IsCancellationRequested ? SolveStatus.Timeout : SolveStatus.Unsolvable, null);
    }
}

/// <summary>Independent verifier (report Appendix A.2): does not reuse the candidate function.</summary>
public static class Verifier
{
    public static bool Verify(int[,] puzzle, int[,] s)
    {
        int n = s.GetLength(0), b = Board.BoxSize(n);
        if (puzzle.GetLength(0) != n) return false;
        int full = (1 << (n + 1)) - 2;
        for (int u = 0; u < n; u++)
        {
            int row = 0, col = 0, box = 0;
            for (int i = 0; i < n; i++)
            {
                int x = s[u, i], y = s[i, u];
                int z = s[u / b * b + i / b, u % b * b + i % b];
                if (x < 1 || x > n || y < 1 || y > n || z < 1 || z > n) return false;
                row |= 1 << x; col |= 1 << y; box |= 1 << z;
                if (puzzle[u, i] != 0 && puzzle[u, i] != s[u, i]) return false;
            }
            if (row != full || col != full || box != full) return false;
        }
        return true;
    }
}
