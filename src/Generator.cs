namespace ParallelSudoku;

/// <summary>Random puzzle generator used to build the benchmark dataset (data/puzzles.csv).</summary>
public static class Generator
{
    static int[] Shuffled(int k, Random rng) => Enumerable.Range(0, k).OrderBy(_ => rng.Next()).ToArray();

    /// <summary>Random complete valid grid (pattern grid with shuffled rows, columns and symbols).</summary>
    public static int[,] FullGrid(int n, Random rng)
    {
        int b = Board.BoxSize(n);
        var rows = new List<int>();
        foreach (int g in Shuffled(b, rng)) foreach (int r in Shuffled(b, rng)) rows.Add(g * b + r);
        var cols = new List<int>();
        foreach (int g in Shuffled(b, rng)) foreach (int c in Shuffled(b, rng)) cols.Add(g * b + c);
        var nums = Shuffled(n, rng);

        var grid = new int[n, n];
        for (int r = 0; r < n; r++)
            for (int c = 0; c < n; c++)
                grid[r, c] = nums[(b * (rows[r] % b) + rows[r] / b + cols[c]) % n] + 1;
        return grid;
    }

    /// <summary>
    /// Removes cells from a full grid until about <paramref name="targetClues"/> remain.
    /// With <paramref name="unique"/> a removal is only kept if the puzzle still has exactly one solution
    /// (decided within <paramref name="budget"/> nodes).
    /// </summary>
    public static int[,] MakePuzzle(int n, int targetClues, bool unique, Random rng, long budget = 3000)
    {
        var g = FullGrid(n, rng);
        var order = Shuffled(n * n, rng);
        int clues = n * n;
        foreach (int idx in order)
        {
            if (clues <= targetClues) break;
            int r = idx / n, c = idx % n;
            int keep = g[r, c];
            g[r, c] = 0;
            if (unique && SolverCore.CountSolutions(g, 2, budget) != 1) g[r, c] = keep;
            else clues--;
        }
        return g;
    }
}
