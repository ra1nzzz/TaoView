using System.Diagnostics;
using System.IO;

namespace TaoView.Perf;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        string suite = "all";
        int seed = 2600;
        int launches = 3;
        string? outputDir = null;
        string? compareBaseline = null;
        string? compareOptimized = null;
        bool failOnRegression = false;
        int workerLaunch = 0;
        bool listOnly = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--suite" when i + 1 < args.Length:
                    suite = args[++i];
                    break;
                case "--seed" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out seed)) seed = 2600;
                    break;
                case "--launches" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out launches) || launches < 1) launches = 3;
                    break;
                case "--output" when i + 1 < args.Length:
                    outputDir = args[++i];
                    break;
                case "--compare" when i + 2 < args.Length:
                    compareBaseline = args[++i];
                    compareOptimized = args[++i];
                    break;
                case "--fail-on-regression":
                    failOnRegression = true;
                    break;
                case "--worker-launch" when i + 1 < args.Length:
                    int.TryParse(args[++i], out workerLaunch);
                    break;
                case "--list":
                    listOnly = true;
                    break;
                case "--help":
                case "-h":
                    PrintUsage();
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown argument: {args[i]}");
                    PrintUsage();
                    return 2;
            }
        }

        if (compareBaseline is not null && compareOptimized is not null)
        {
            return BenchmarkRunner.CompareReports(compareBaseline, compareOptimized, failOnRegression);
        }

        var allCases = RegisterAllBenchmarks(seed);
        var selected = FilterCases(allCases, suite);

        if (listOnly)
        {
            foreach (var c in selected)
            {
                Console.WriteLine($"{c.Id,-8} [{c.Suite,-10}] {c.Name} ({c.TargetNote})");
            }
            return 0;
        }

        if (selected.Count == 0)
        {
            Console.Error.WriteLine($"No benchmarks matched suite '{suite}'.");
            return 2;
        }

        if (workerLaunch > 0 || launches <= 1)
        {
            var report = RunSingleLaunch(selected, suite, seed, workerLaunch > 0);
            if (!string.IsNullOrWhiteSpace(outputDir))
            {
                BenchmarkRunner.WriteResults(outputDir, report);
            }
            if (workerLaunch == 0)
            {
                Console.WriteLine(BenchmarkRunner.FormatMarkdownTable(report));
            }
            return report.Cases.All(c => c.Verified) ? 0 : 1;
        }

        return RunMultiLaunchOrchestrator(suite, seed, launches, outputDir);
    }

    private static BenchmarkRunReport RunSingleLaunch(
        IReadOnlyList<BenchmarkCase> cases,
        string suite,
        int seed,
        bool quiet)
    {
        var report = new BenchmarkRunReport
        {
            Seed = seed,
            Suite = suite,
            Launches = 1
        };

        foreach (var c in cases)
        {
            var metrics = BenchmarkRunner.ExecuteCase(c);
            report.Cases.Add(metrics);
            if (!metrics.Verified)
            {
                Console.Error.WriteLine($"Verification FAILED for [{metrics.Id}] {metrics.Name}");
            }
            if (!quiet)
            {
                Console.WriteLine(
                    $"  [{metrics.Id}] {metrics.Name}: median={BenchmarkRunner.FormatDuration(metrics.MedianNs)}, " +
                    $"p99={BenchmarkRunner.FormatDuration(metrics.P99Ns)}, alloc={BenchmarkRunner.FormatBytes(metrics.AllocatedBytesPerOp)}/op, " +
                    $"ok={metrics.Verified}");
            }
        }

        return report;
    }

    private static int RunMultiLaunchOrchestrator(string suite, int seed, int launches, string? outputDir)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"TaoViewPerf_Launches_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var reports = new List<BenchmarkRunReport>(launches);
        var swTotal = Stopwatch.StartNew();

        try
        {
            string? processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath))
            {
                Console.Error.WriteLine("Unable to resolve current executable path for multi-launch execution.");
                return 2;
            }

            bool isDotnetHost = Path.GetFileNameWithoutExtension(processPath)
                .Equals("dotnet", StringComparison.OrdinalIgnoreCase);
            string entryAssembly = typeof(Program).Assembly.Location;

            for (int launch = 1; launch <= launches; launch++)
            {
                string launchDir = Path.Combine(tempRoot, $"launch-{launch}");
                Directory.CreateDirectory(launchDir);

                var psi = new ProcessStartInfo
                {
                    FileName = processPath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                if (isDotnetHost)
                {
                    psi.ArgumentList.Add(entryAssembly);
                }
                psi.ArgumentList.Add("--suite");
                psi.ArgumentList.Add(suite);
                psi.ArgumentList.Add("--seed");
                psi.ArgumentList.Add(seed.ToString());
                psi.ArgumentList.Add("--launches");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("--worker-launch");
                psi.ArgumentList.Add(launch.ToString());
                psi.ArgumentList.Add("--output");
                psi.ArgumentList.Add(launchDir);

                var swLaunch = Stopwatch.StartNew();
                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    Console.Error.WriteLine($"Failed to start worker launch {launch}.");
                    return 2;
                }

                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                swLaunch.Stop();

                if (proc.ExitCode != 0)
                {
                    Console.Error.WriteLine($"Worker launch {launch} failed with exit code {proc.ExitCode}.");
                    if (!string.IsNullOrWhiteSpace(stdout)) Console.Error.WriteLine(stdout);
                    if (!string.IsNullOrWhiteSpace(stderr)) Console.Error.WriteLine(stderr);
                    return proc.ExitCode;
                }

                var loaded = BenchmarkRunner.LoadReport(launchDir);
                if (loaded is null)
                {
                    Console.Error.WriteLine($"Worker launch {launch} did not produce results.json.");
                    return 2;
                }
                reports.Add(loaded);
                Console.WriteLine($"Launch {launch}/{launches} completed in {swLaunch.Elapsed.TotalSeconds:F2}s ({loaded.Cases.Count} cases).");
            }

            var aggregated = BenchmarkRunner.AggregateLaunches(reports, suite, seed);
            if (!string.IsNullOrWhiteSpace(outputDir))
            {
                BenchmarkRunner.WriteResults(outputDir, aggregated);
                Console.WriteLine($"Wrote results.json and results.csv to {outputDir}");
            }

            swTotal.Stop();
            Console.WriteLine($"Total wall time ({launches} launches): {swTotal.Elapsed.TotalSeconds:F2}s");
            Console.WriteLine();
            Console.WriteLine(BenchmarkRunner.FormatMarkdownTable(aggregated));
            return aggregated.Cases.All(c => c.Verified) ? 0 : 1;
        }
        finally
        {
            BenchmarkFixtures.SafeDeleteDirectory(tempRoot);
        }
    }

    private static List<BenchmarkCase> RegisterAllBenchmarks(int seed)
    {
        var list = new List<BenchmarkCase>(48);
        list.AddRange(ConfigBenchmarks.CreateCases(seed));
        list.AddRange(WindowDesktopBenchmarks.CreateCases(seed));
        list.AddRange(IconBenchmarks.CreateCases(seed));
        list.AddRange(ParallaxBenchmarks.CreateCases(seed));
        list.AddRange(IpcBenchmarks.CreateCases(seed));
        list.AddRange(MagicBenchmarks.CreateCases(seed));
        list.AddRange(NotesBenchmarks.CreateCases(seed));
        list.AddRange(RuntimeBenchmarks.CreateCases(seed));
        return list;
    }

    private static List<BenchmarkCase> FilterCases(List<BenchmarkCase> all, string suite)
    {
        if (string.IsNullOrWhiteSpace(suite) || suite.Equals("all", StringComparison.OrdinalIgnoreCase))
            return all;

        var tokens = suite.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var set = new HashSet<string>(tokens, StringComparer.OrdinalIgnoreCase);

        return all.Where(c =>
            set.Contains(c.Suite) ||
            set.Contains(c.Id) ||
            (set.Contains("windowdesktop") && (c.Suite.Equals("window", StringComparison.OrdinalIgnoreCase) || c.Suite.Equals("desktop", StringComparison.OrdinalIgnoreCase))) ||
            (set.Contains("ipchttp") && (c.Suite.Equals("ipc", StringComparison.OrdinalIgnoreCase) || c.Suite.Equals("http", StringComparison.OrdinalIgnoreCase))))
            .ToList();
    }

    private static void PrintUsage()
    {
        Console.WriteLine("TaoView.Perf Benchmark Runner");
        Console.WriteLine("  --suite all|config|window|desktop|icon|parallax|ipc|http|magic|notes|runtime");
        Console.WriteLine("  --seed <int>                  Deterministic fixture seed (default: 2600)");
        Console.WriteLine("  --launches <int>              Independent process launches (default: 3)");
        Console.WriteLine("  --output <dir>                Write results.json and results.csv");
        Console.WriteLine("  --compare <base> <opt>        Compare two output directories");
        Console.WriteLine("  --fail-on-regression          Exit non-zero on regression in --compare mode");
        Console.WriteLine("  --list                        List registered benchmark cases");
    }
}
