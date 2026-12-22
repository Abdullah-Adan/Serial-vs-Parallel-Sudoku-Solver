using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ParallelSudoku;

public sealed record PuzzleRow(string Id, int Size, string Level, int Clues, long SeqNodes, string Unique, string Line);

public sealed class ConfigStats
{
    public string Status { get; set; } = "ok";          // ok | timeout | unsolvable
    public List<double> RunsMs { get; set; } = new();
    public double? Median { get; set; }
    public double? Mean { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public double? Std { get; set; }
    public long Nodes { get; set; }                       // from one separate counted (untimed) run
}

public sealed class PuzzleResult
{
    public string Id { get; set; } = "";
    public int Size { get; set; }
    public string Level { get; set; } = "";
    public Dictionary<string, ConfigStats> Configs { get; set; } = new();
    public Dictionary<string, double?> Speedup { get; set; } = new();
    public Dictionary<string, double?> Efficiency { get; set; } = new();
    public bool Excluded { get; set; }                    // a configuration timed out
}

public sealed class DatasetPerP
{
    public double? MeanMs { get; set; }
    public double? MedianMs { get; set; }
    public double? Speedup { get; set; }
    public double? Efficiency { get; set; }
    public double? SpeedupMedianPuzzle { get; set; }
    public double? NodeRatio { get; set; }                // parallel nodes / sequential nodes
}

public sealed class DatasetResult
{
    public int Size { get; set; }
    public string Level { get; set; } = "";
    public int Puzzles { get; set; }
    public int Included { get; set; }
    public int Timeouts { get; set; }
    public double? SeqMeanMs { get; set; }
    public double? SeqMedianMs { get; set; }
    public double? SeqNodes { get; set; }
    public Dictionary<string, DatasetPerP> PerP { get; set; } = new();
}

public sealed class BenchSettings
{
    public int Runs { get; set; } = 10;
    public int Warmup { get; set; } = 3;
    public int TimeoutSec { get; set; } = 60;
    public int[] Workers { get; set; } = { 1, 2, 4, 8 };
    public int FrontierFactor { get; set; } = ParallelSolver.DefaultFrontierFactor;
}

public static class Benchmark
{
    public static List<PuzzleRow> LoadPuzzles(string path)
    {
        var rows = new List<PuzzleRow>();
        foreach (var line in File.ReadLines(path).Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var f = line.Split(',');
            rows.Add(new PuzzleRow(f[0], int.Parse(f[1]), f[2], int.Parse(f[3]), long.Parse(f[4]), f[5], f[6].Trim()));
        }
        return rows;
    }

    static SolveResult RunConfig(int cfg, int[,] grid, CancellationToken ct, bool count, int factor)
        => cfg == 0 ? SequentialSolver.Solve(grid, ct, count) : ParallelSolver.Solve(grid, cfg, ct, count, factor);

    static double Median(List<double> v)
    {
        var s = v.OrderBy(x => x).ToList();
        int m = s.Count / 2;
        return s.Count % 2 == 1 ? s[m] : (s[m - 1] + s[m]) / 2.0;
    }

    static double Std(List<double> v)
    {
        if (v.Count < 2) return 0;
        double mean = v.Average();
        return Math.Sqrt(v.Sum(x => (x - mean) * (x - mean)) / (v.Count - 1));
    }

    static string CpuName()
    {
        try
        {
            if (OperatingSystem.IsLinux())
                foreach (var l in File.ReadLines("/proc/cpuinfo"))
                    if (l.StartsWith("model name")) return l.Split(':', 2)[1].Trim();
            var e = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
            if (!string.IsNullOrEmpty(e)) return e;
        }
        catch { }
        return "unknown";
    }

    public static Dictionary<string, object?> MachineInfo() => new()
    {
        ["cpu"] = CpuName(),
        ["logicalProcessors"] = Environment.ProcessorCount,
        ["os"] = RuntimeInformation.OSDescription,
        ["architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
        ["runtime"] = RuntimeInformation.FrameworkDescription,
        ["memoryMB"] = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024),
#if DEBUG
        ["build"] = "Debug (timings not valid)",
#else
        ["build"] = "Release",
#endif
    };

    public static Dictionary<string, object?> Run(List<PuzzleRow> puzzles, BenchSettings st, string? filter, string outDir,
                                                  List<TestCase> tests, string note)
    {
        var configs = new List<int> { 0 };
        configs.AddRange(st.Workers);
        var timeout = TimeSpan.FromSeconds(st.TimeoutSec);
        var results = new List<PuzzleResult>();
        int verified = 0, verifyFailed = 0;

        var selected = puzzles.Where(p => filter == null || $"{p.Size}x{p.Size}".Contains(filter) || p.Id.Contains(filter)).ToList();
        Console.WriteLine($"Benchmark: {selected.Count} puzzles, configs: seq + P={string.Join(",", st.Workers)}, {st.Runs} runs, {st.Warmup} warm-up, timeout {st.TimeoutSec}s");

        // Global warm-up per size so JIT compilation does not distort the first measurements.
        foreach (var grp in selected.GroupBy(p => p.Size))
        {
            var g0 = Board.Parse(grp.First().Line, out _)!;
            for (int w = 0; w < st.Warmup; w++)
                foreach (int cfg in configs)
                {
                    using var cts = new CancellationTokenSource(timeout);
                    RunConfig(cfg, g0, cts.Token, false, st.FrontierFactor);
                }
        }

        int idx = 0;
        foreach (var pz in selected)
        {
            idx++;
            var grid = Board.Parse(pz.Line, out _)!;
            var pr = new PuzzleResult { Id = pz.Id, Size = pz.Size, Level = pz.Level };
            foreach (int cfg in configs) pr.Configs[cfg == 0 ? "seq" : cfg.ToString()] = new ConfigStats();
            var timedOut = new HashSet<int>();

            GC.Collect(); GC.WaitForPendingFinalizers();
            for (int run = 0; run < st.Runs; run++)
            {
                for (int j = 0; j < configs.Count; j++)
                {
                    int cfg = configs[(j + run) % configs.Count];       // rotate order every run
                    if (timedOut.Contains(cfg)) continue;
                    var cs = pr.Configs[cfg == 0 ? "seq" : cfg.ToString()];
                    using var cts = new CancellationTokenSource(timeout);
                    var r = RunConfig(cfg, grid, cts.Token, false, st.FrontierFactor);
                    if (r.Status == SolveStatus.Timeout) { timedOut.Add(cfg); cs.Status = "timeout"; continue; }
                    if (r.Status == SolveStatus.Unsolvable) { cs.Status = "unsolvable"; continue; }
                    // verification is outside the timed region
                    if (Verifier.Verify(grid, r.Grid!)) verified++; else verifyFailed++;
                    cs.RunsMs.Add(r.Ms);
                }
            }

            // one separate counted run per configuration (not timed)
            foreach (int cfg in configs)
            {
                var cs = pr.Configs[cfg == 0 ? "seq" : cfg.ToString()];
                if (cs.Status != "ok") continue;
                using var cts = new CancellationTokenSource(timeout);
                cs.Nodes = RunConfig(cfg, grid, cts.Token, true, st.FrontierFactor).Nodes;
            }

            foreach (var cs in pr.Configs.Values.Where(c => c.RunsMs.Count > 0))
            {
                cs.Median = Median(cs.RunsMs); cs.Mean = cs.RunsMs.Average();
                cs.Min = cs.RunsMs.Min(); cs.Max = cs.RunsMs.Max(); cs.Std = Std(cs.RunsMs);
            }
            pr.Excluded = pr.Configs.Values.Any(c => c.Status != "ok");
            if (!pr.Excluded)
            {
                double ts = pr.Configs["seq"].Median!.Value;
                foreach (int p in st.Workers)
                {
                    double tp = pr.Configs[p.ToString()].Median!.Value;
                    pr.Speedup[p.ToString()] = ts / tp;
                    pr.Efficiency[p.ToString()] = ts / tp / p;
                }
            }
            results.Add(pr);
            Console.WriteLine($"[{idx,2}/{selected.Count}] {pz.Id,-12} seq={pr.Configs["seq"].Median?.ToString("F2", CultureInfo.InvariantCulture) ?? pr.Configs["seq"].Status,9} ms" +
                              string.Join("", st.Workers.Select(p => $"  P{p}={pr.Configs[p.ToString()].Median?.ToString("F2", CultureInfo.InvariantCulture) ?? pr.Configs[p.ToString()].Status}")));
        }

        var datasets = BuildDatasets(results, st);

        // verification summary becomes test F9
        var allTests = new List<TestCase>(tests)
        {
            new("F9", 0, "Every timed benchmark result passes the independent verifier", "No failures",
                $"{verified} verified, {verifyFailed} failed", verifyFailed == 0 && verified > 0)
        };

        var doc = new Dictionary<string, object?>
        {
            ["meta"] = new Dictionary<string, object?>
            {
                ["generatedUtc"] = DateTime.UtcNow.ToString("u"),
                ["machine"] = MachineInfo(),
                ["settings"] = st,
                ["note"] = note,
                ["verified"] = verified,
                ["verifyFailed"] = verifyFailed,
            },
            ["puzzles"] = selected,
            ["results"] = results,
            ["datasets"] = datasets,
            ["tests"] = allTests,
        };

        Directory.CreateDirectory(outDir);
        var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        File.WriteAllText(Path.Combine(outDir, "results.json"), json);
        File.WriteAllText(Path.Combine(outDir, "results.js"), "window.SUDOKU_RESULTS = " + json + ";\n");
        WriteRawCsv(Path.Combine(outDir, "results_raw.csv"), results);
        File.WriteAllText(Path.Combine(outDir, "report_tables.md"), MarkdownTables(datasets, st));
        Console.WriteLine($"\nWrote results.json, results.js, results_raw.csv and report_tables.md to {outDir}");
        return doc;
    }

    static List<DatasetResult> BuildDatasets(List<PuzzleResult> results, BenchSettings st)
    {
        var order = new[] { "easy", "medium", "hard" };
        var list = new List<DatasetResult>();
        foreach (var grp in results.GroupBy(r => (r.Size, r.Level)).OrderBy(g => g.Key.Size).ThenBy(g => Array.IndexOf(order, g.Key.Level)))
        {
            var inc = grp.Where(r => !r.Excluded).ToList();
            var ds = new DatasetResult
            {
                Size = grp.Key.Size, Level = grp.Key.Level, Puzzles = grp.Count(),
                Included = inc.Count, Timeouts = grp.Count() - inc.Count,
            };
            if (inc.Count > 0)
            {
                var seq = inc.Select(r => r.Configs["seq"].Median!.Value).ToList();
                ds.SeqMeanMs = seq.Average(); ds.SeqMedianMs = Median(seq);
                ds.SeqNodes = inc.Average(r => (double)r.Configs["seq"].Nodes);
                foreach (int p in st.Workers)
                {
                    string k = p.ToString();
                    var tp = inc.Select(r => r.Configs[k].Median!.Value).ToList();
                    var perPuzzle = inc.Select(r => r.Speedup[k]!.Value).ToList();
                    double s = ds.SeqMeanMs.Value / tp.Average();
                    ds.PerP[k] = new DatasetPerP
                    {
                        MeanMs = tp.Average(), MedianMs = Median(tp), Speedup = s, Efficiency = s / p,
                        SpeedupMedianPuzzle = Median(perPuzzle),
                        NodeRatio = ds.SeqNodes > 0 ? inc.Average(r => (double)r.Configs[k].Nodes) / ds.SeqNodes : null,
                    };
                }
            }
            list.Add(ds);
        }
        return list;
    }

    static void WriteRawCsv(string path, List<PuzzleResult> results)
    {
        var sb = new StringBuilder("puzzle,size,level,config,run,ms,status\n");
        foreach (var r in results)
            foreach (var (cfg, cs) in r.Configs)
            {
                if (cs.RunsMs.Count == 0) sb.AppendLine($"{r.Id},{r.Size},{r.Level},{cfg},0,,{cs.Status}");
                for (int i = 0; i < cs.RunsMs.Count; i++)
                    sb.AppendLine($"{r.Id},{r.Size},{r.Level},{cfg},{i + 1},{cs.RunsMs[i].ToString("F4", CultureInfo.InvariantCulture)},{cs.Status}");
            }
        File.WriteAllText(path, sb.ToString());
    }

    static string F(double? v, string fmt = "F2") => v == null ? "–" : v.Value.ToString(fmt, CultureInfo.InvariantCulture);

    static string MarkdownTables(List<DatasetResult> ds, BenchSettings st)
    {
        var sb = new StringBuilder();
        string name(DatasetResult d) => $"{d.Size}×{d.Size} {char.ToUpper(d.Level[0])}{d.Level[1..]}";
        sb.AppendLine("## Table 5. Execution time in ms, mean / median over the puzzles of each dataset (median of runs per puzzle)\n");
        sb.AppendLine("| Dataset | Sequential | " + string.Join(" | ", st.Workers.Select(p => $"P = {p}")) + " |");
        sb.AppendLine("| --- | --- | " + string.Join(" | ", st.Workers.Select(_ => "---")) + " |");
        foreach (var d in ds)
            sb.AppendLine($"| {name(d)} | {F(d.SeqMeanMs)} / {F(d.SeqMedianMs)} | " +
                string.Join(" | ", st.Workers.Select(p => d.PerP.TryGetValue(p.ToString(), out var x) ? $"{F(x.MeanMs)} / {F(x.MedianMs)}" : "–")) + " |");
        sb.AppendLine("\n## Table 6. Speedup S and efficiency E% (S = mean sequential time / mean parallel time, E = S / P)\n");
        sb.AppendLine("| Dataset | " + string.Join(" | ", st.Workers.Select(p => $"P = {p} (S / E)")) + " |");
        sb.AppendLine("| --- | " + string.Join(" | ", st.Workers.Select(_ => "---")) + " |");
        foreach (var d in ds)
            sb.AppendLine($"| {name(d)} | " +
                string.Join(" | ", st.Workers.Select(p => d.PerP.TryGetValue(p.ToString(), out var x) ? $"{F(x.Speedup)} / {F(x.Efficiency * 100, "F1")}%" : "–")) + " |");
        sb.AppendLine("\nTimeouts excluded from a dataset: " + string.Join(", ", ds.Select(d => $"{name(d)}: {d.Timeouts}")));
        return sb.ToString();
    }
}
