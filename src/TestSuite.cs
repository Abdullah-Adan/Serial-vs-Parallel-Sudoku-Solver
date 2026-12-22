namespace ParallelSudoku;

public sealed record TestCase(string Id, int Size, string Description, string Expected, string Actual, bool Pass);

/// <summary>Functional tests F1-F8 from report Table 4, run for both 9x9 and 16x16.</summary>
public static class TestSuite
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    public static List<TestCase> RunAll()
    {
        var all = new List<TestCase>();
        foreach (int n in new[] { 9, 16 }) all.AddRange(RunFor(n));
        return all;
    }

    static List<TestCase> RunFor(int n)
    {
        var list = new List<TestCase>();
        var rng = new Random(1000 + n);
        var puzzle = Generator.MakePuzzle(n, n == 9 ? 36 : 140, unique: false, rng);
        string line = Board.ToLine(puzzle);

        void Add(string id, string desc, string expected, Func<(string actual, bool pass)> body)
        {
            try
            {
                var (actual, pass) = body();
                list.Add(new TestCase(id, n, desc, expected, actual, pass));
            }
            catch (Exception ex)
            {
                list.Add(new TestCase(id, n, desc, expected, "Exception: " + ex.GetType().Name + " " + ex.Message, false));
            }
        }

        (SolveResult seq, SolveResult par) SolveBoth(int[,] g, int workers = 4)
        {
            using var cts = new CancellationTokenSource(Limit);
            return (SequentialSolver.Solve(g, cts.Token), ParallelSolver.Solve(g, workers, cts.Token));
        }

        int[,] Empty() => new int[n, n];

        // F1  valid solvable puzzle
        Add("F1", "Valid solvable puzzle", "Both solvers return verified grids", () =>
        {
            var (s, p) = SolveBoth(puzzle);
            bool ok = s.Status == SolveStatus.Solved && p.Status == SolveStatus.Solved
                      && Verifier.Verify(puzzle, s.Grid!) && Verifier.Verify(puzzle, p.Grid!);
            return (ok ? "Both solved, both grids verified" : $"seq={s.Status}, par={p.Status}", ok);
        });

        // F2  wrong length or symbol
        Add("F2", "Wrong length or unknown symbol", "Rejected with a message", () =>
        {
            string bad = n == 9 ? "G" : "H";
            var cases = new[] { line[..^1], "X" + line[1..], bad + line[1..] };
            int rejected = cases.Count(c => Board.Parse(c, out _) == null);
            return ($"{rejected} of 3 malformed inputs rejected", rejected == 3);
        });

        // F3-F5  repeated givens
        Add("F3", "Repeated given in a row", "Rejected before search", () =>
        {
            var g = Empty(); g[0, 0] = 1; g[0, 3] = 1;
            string? m = Board.FindConflict(g);
            return (m ?? "No conflict reported", m != null && m.Contains("row"));
        });
        Add("F4", "Repeated given in a column", "Rejected before search", () =>
        {
            var g = Empty(); g[0, 0] = 1; g[3, 0] = 1;
            string? m = Board.FindConflict(g);
            return (m ?? "No conflict reported", m != null && m.Contains("column"));
        });
        Add("F5", "Repeated given in a box", "Rejected before search", () =>
        {
            var g = Empty(); g[0, 0] = 1; g[1, 1] = 1;
            string? m = Board.FindConflict(g);
            return (m ?? "No conflict reported", m != null && m.Contains("box"));
        });

        // F6  conflict-free but unsolvable: row 0 holds 1..n-1, cell (0,n-1) is empty and n sits below it in its column
        Add("F6", "Conflict-free but unsolvable", "Both report no solution", () =>
        {
            var g = Empty();
            for (int c = 0; c < n - 1; c++) g[0, c] = c + 1;
            g[1, n - 1] = n;
            if (Board.FindConflict(g) != null) return ("Test puzzle has a conflict (test bug)", false);
            var (s, p) = SolveBoth(g);
            bool ok = s.Status == SolveStatus.Unsolvable && p.Status == SolveStatus.Unsolvable;
            return ($"seq={s.Status}, par={p.Status}", ok);
        });

        // F7  completed valid grid
        Add("F7", "Completed valid grid", "Accepted and returned unchanged", () =>
        {
            var full = Generator.FullGrid(n, new Random(7));
            if (Board.FindConflict(full) != null) return ("Full grid rejected", false);
            var (s, p) = SolveBoth(full);
            bool same(int[,]? a) => a != null && Board.ToLine(a) == Board.ToLine(full);
            bool ok = s.Status == SolveStatus.Solved && p.Status == SolveStatus.Solved && same(s.Grid) && same(p.Grid);
            return (ok ? "Returned unchanged by both solvers" : $"seq={s.Status}, par={p.Status}", ok);
        });

        // F8  stress: F1 repeated 30 times with 8 workers
        Add("F8", "F1 repeated 30 times, 8 workers", "Every result valid; no hang or exception", () =>
        {
            int good = 0;
            using var cts = new CancellationTokenSource(Limit);
            for (int i = 0; i < 30; i++)
            {
                var r = ParallelSolver.Solve(puzzle, 8, cts.Token);
                if (r.Status == SolveStatus.Solved && Verifier.Verify(puzzle, r.Grid!)) good++;
            }
            return ($"{good} of 30 runs valid", good == 30);
        });

        return list;
    }
}
