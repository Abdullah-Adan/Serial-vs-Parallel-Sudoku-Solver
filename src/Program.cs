using System.Globalization;
using System.Text;

namespace ParallelSudoku;

public static class Program
{
    static readonly string Usage = """
        Parallel Sudoku Solver (C# / .NET 11 / TPL)

        Usage:  dotnet run -c Release -- <command> [options]

          all        Run the functional tests, then the full benchmark, and refresh the dashboard data
          test       Run functional tests F1-F8 (9x9 and 16x16)
          bench      Run the benchmark only        [--runs 10 --warmup 3 --timeout 60 --workers 1,2,4,8 --filter 16x16]
          solve      Solve one puzzle serial+parallel  [--puzzle <81/256 symbols> | --file <path> | --demo 9|16] [--workers 4]
          generate   Build data/puzzles.csv          [--seed 42 --per-level 5]
          dashboard  Print where the dashboard is and how to open it
        """;

    public static int Main(string[] args)
    {
        if (args.Length == 0) { Console.WriteLine(Usage); return 0; }
        var cmd = args[0].ToLowerInvariant();
        var opts = ParseOpts(args.Skip(1).ToArray());
        try
        {
            return cmd switch
            {
                "all" => CmdAll(opts),
                "test" => CmdTest(),
                "bench" => CmdBench(opts, runTests: false),
                "solve" => CmdSolve(opts),
                "generate" => CmdGenerate(opts),
                "dashboard" => CmdDashboard(),
                _ => Fail(Usage),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Error: " + ex.Message);
            return 1;
        }
    }

    static int Fail(string msg) { Console.Error.WriteLine(msg); return 2; }

    static Dictionary<string, string> ParseOpts(string[] a)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < a.Length; i++)
            if (a[i].StartsWith("--"))
                d[a[i][2..]] = i + 1 < a.Length && !a[i + 1].StartsWith("--") ? a[++i] : "true";
        return d;
    }

    static int Int(Dictionary<string, string> o, string k, int def) => o.TryGetValue(k, out var v) ? int.Parse(v) : def;

    /// <summary>Project root = the folder that contains data/ and dashboard/ (found from the working or binary folder).</summary>
    static string Root()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var d = new DirectoryInfo(start);
            for (int i = 0; i < 8 && d != null; i++, d = d.Parent)
                if (Directory.Exists(Path.Combine(d.FullName, "dashboard")) && Directory.Exists(Path.Combine(d.FullName, "data")))
                    return d.FullName;
        }
        return Directory.GetCurrentDirectory();
    }

    static int CmdDashboard()
    {
        var p = Path.Combine(Root(), "dashboard", "dashboard.html");
        Console.WriteLine("Open this file in any browser:\n  " + p);
        return 0;
    }

    // ---------------------------------------------------------------- tests
    static int PrintTests(List<TestCase> tests)
    {
        Console.WriteLine("\nFunctional tests (report Table 4)");
        Console.WriteLine(new string('-', 96));
        foreach (var t in tests)
            Console.WriteLine($"{t.Id,-3} {(t.Size == 0 ? "all" : t.Size + "x" + t.Size),-6} {t.Description,-40} {(t.Pass ? "PASS" : "FAIL")}  {t.Actual}");
        int failed = tests.Count(t => !t.Pass);
        Console.WriteLine(new string('-', 96));
        Console.WriteLine(failed == 0 ? $"All {tests.Count} tests passed." : $"{failed} test(s) FAILED.");
        return failed == 0 ? 0 : 1;
    }

    static int CmdTest() => PrintTests(TestSuite.RunAll());

    // ---------------------------------------------------------------- benchmark
    static int CmdAll(Dictionary<string, string> o) => CmdBench(o, runTests: true);

    static int CmdBench(Dictionary<string, string> o, bool runTests)
    {
        var root = Root();
        var dataPath = o.TryGetValue("data", out var dp) ? dp : Path.Combine(root, "data", "puzzles.csv");
        var outDir = o.TryGetValue("out", out var od) ? od : Path.Combine(root, "dashboard");
        var st = new BenchSettings
        {
            Runs = Int(o, "runs", 10), Warmup = Int(o, "warmup", 3), TimeoutSec = Int(o, "timeout", 60),
            Workers = o.TryGetValue("workers", out var w) ? w.Split(',').Select(int.Parse).ToArray() : new[] { 1, 2, 4, 8 },
        };
        o.TryGetValue("filter", out var filter);
        o.TryGetValue("note", out var note);

        Console.WriteLine($"Logical processors: {Environment.ProcessorCount}");
#if DEBUG
        Console.WriteLine("WARNING: Debug build. Run with -c Release for valid timings.");
#endif
        var tests = TestSuite.RunAll();
        if (runTests) PrintTests(tests);
        Benchmark.Run(Benchmark.LoadPuzzles(dataPath), st, filter, outDir, tests, note ?? "");
        Console.WriteLine("Open dashboard/dashboard.html in a browser to see the results.");
        return 0;
    }

    // ---------------------------------------------------------------- solve
    const string Demo9  = "530070000600195000098000060800060003400803001700020006060000280000419005000080079";
    static string Demo16()
    {
        var rng = new Random(2024);
        return Board.ToLine(Generator.MakePuzzle(16, 150, unique: false, rng));
    }

    static int CmdSolve(Dictionary<string, string> o)
    {
        string text =
            o.TryGetValue("puzzle", out var p) ? p :
            o.TryGetValue("file", out var f) ? File.ReadAllText(f) :
            o.TryGetValue("demo", out var d) && d == "16" ? Demo16() : Demo9;

        var grid = Board.Parse(text, out var err);
        if (grid == null) return Fail("Rejected: " + err);
        var conflict = Board.FindConflict(grid);
        if (conflict != null) return Fail("Rejected: " + conflict);

        int workers = Int(o, "workers", Math.Min(8, Environment.ProcessorCount));
        int timeout = Int(o, "timeout", 60);
        int n = grid.GetLength(0);
        Console.WriteLine($"Puzzle ({n}x{n}, {Board.Clues(grid)} clues):\n{Board.Format(grid)}");

        using var c1 = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        var seq = SequentialSolver.Solve(grid, c1.Token, countNodes: true);
        using var c2 = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        var par = ParallelSolver.Solve(grid, workers, c2.Token, countNodes: true);

        void Show(string name, SolveResult r)
        {
            Console.WriteLine($"{name}: {r.Status}  {r.Ms:F3} ms  nodes={r.Nodes}" +
                              (r.Grid != null ? $"  verified={Verifier.Verify(grid, r.Grid)}" : ""));
        }
        Show("Sequential", seq);
        Show($"Parallel (P={workers})", par);
        if (par.Grid != null) Console.WriteLine("\nSolution (parallel):\n" + Board.Format(par.Grid));
        if (seq.Status == SolveStatus.Solved && par.Status == SolveStatus.Solved)
            Console.WriteLine($"Speedup (single run, not a benchmark): {seq.Ms / par.Ms:F2}x");
        return 0;
    }

    // ---------------------------------------------------------------- generate
    sealed record Cand(int[,] Grid, int Clues, long Nodes, double Ms, string Unique);

    static int CmdGenerate(Dictionary<string, string> o)
    {
        int seed = Int(o, "seed", 42), perLevel = Int(o, "per-level", 5);
        var outPath = o.TryGetValue("out", out var op) ? op : Path.Combine(Root(), "data", "puzzles.csv");
        var sb = new StringBuilder("id,size,level,clues,seq_nodes,unique,puzzle\n");

        foreach (int n in new[] { 9, 16 })
        {
            int pool = Int(o, $"pool{n}", n == 9 ? 120 : 70);
            double maxMs = Int(o, $"maxms{n}", n == 9 ? 1500 : 700);
            int lo = Int(o, $"minclues{n}", n == 9 ? 22 : 90), hi = Int(o, $"maxclues{n}", n == 9 ? 40 : 135);
            bool unique = !o.ContainsKey("no-unique") && (n == 9 || o.ContainsKey("unique16"));
            var rng = new Random(seed * 100 + n);
            var cands = new List<Cand>();
            int attempts = 0;
            while (cands.Count < pool && attempts++ < pool * 8)
            {
                int target = rng.Next(lo, hi + 1);
                var g = Generator.MakePuzzle(n, target, unique, rng);
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(maxMs));
                var r = SequentialSolver.Solve(g, cts.Token, countNodes: true);
                if (r.Status != SolveStatus.Solved) continue;
                int cnt = SolverCore.CountSolutions(g, 2, 400_000);
                cands.Add(new Cand(g, Board.Clues(g), r.Nodes, r.Ms, cnt == 1 ? "yes" : cnt < 0 ? "unknown" : "no"));
            }
            var uniq = cands.Where(c => c.Unique == "yes").ToList();
            var use = (uniq.Count >= 15 ? uniq : cands).OrderBy(c => c.Nodes).ToList();
            Console.WriteLine($"{n}x{n}: pool {cands.Count} (unique: {uniq.Count}), nodes min/median/max = " +
                              $"{use.First().Nodes}/{use[use.Count / 2].Nodes}/{use.Last().Nodes}");

            (string level, double a, double b)[] bands = { ("easy", 0.05, 0.30), ("medium", 0.40, 0.65), ("hard", 0.88, 1.0) };
            foreach (var (level, a, b) in bands)
                for (int k = 0; k < perLevel; k++)
                {
                    double pos = a + (b - a) * (k + (level == "hard" ? 1 : 0.5)) / perLevel;
                    int i = Math.Min(use.Count - 1, (int)(pos * use.Count));
                    var c = use[i];
                    sb.AppendLine($"{n}x{n}-{char.ToUpper(level[0])}{k + 1},{n},{level},{c.Clues},{c.Nodes},{c.Unique},{Board.ToLine(c.Grid)}");
                    Console.WriteLine($"  {n}x{n}-{char.ToUpper(level[0])}{k + 1}: clues={c.Clues} nodes={c.Nodes} ({c.Ms:F1} ms) unique={c.Unique}");
                }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllText(outPath, sb.ToString());
        Console.WriteLine("Wrote " + outPath);
        return 0;
    }
}
