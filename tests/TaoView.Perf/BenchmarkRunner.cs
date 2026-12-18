using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace TaoView.Perf;

internal sealed class BenchmarkCase
{
    public required string Id { get; init; }
    public required string Suite { get; init; }
    public required string Name { get; init; }
    public required string TargetNote { get; init; }
    public int WarmupIterations { get; init; } = 20;
    public int MeasuredIterations { get; init; } = 100;
    public int BatchSize { get; init; } = 1;
    public bool IsMultiThreaded { get; init; }
    public bool ZeroAllocTarget { get; init; }
    public Action? Setup { get; init; }
    public Action? Teardown { get; init; }
    public required Func<long> Run { get; init; }
    public Func<long, bool>? Verify { get; init; }
}

internal sealed class BenchmarkMetrics
{
    public string Id { get; set; } = string.Empty;
    public string Suite { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TargetNote { get; set; } = string.Empty;
    public int Launches { get; set; } = 1;
    public int MeasuredSamples { get; set; }
    public int BatchSize { get; set; } = 1;
    public long TotalOps { get; set; }
    public double MedianNs { get; set; }
    public double P95Ns { get; set; }
    public double P99Ns { get; set; }
    public double MeanNs { get; set; }
    public double StdDevNs { get; set; }
    public double MinNs { get; set; }
    public double MaxNs { get; set; }
    public double OpsPerSec { get; set; }
    public double AllocatedBytesPerOp { get; set; }
    public int Gen0Delta { get; set; }
    public int Gen1Delta { get; set; }
    public int Gen2Delta { get; set; }
    public double ProcessCpuMs { get; set; }
    public double PrivateBytesMb { get; set; }
    public double WorkingSetMb { get; set; }
    public int HandleCount { get; set; }
    public bool ZeroAllocTarget { get; set; }
    public bool Verified { get; set; }
}

internal sealed class BenchmarkRunReport
{
    public int SchemaVersion { get; set; } = 1;
    public string TimestampUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    public int Seed { get; set; } = 2600;
    public string Suite { get; set; } = "all";
    public int Launches { get; set; } = 1;
    public string MachineName { get; set; } = Environment.MachineName;
    public string OsVersion { get; set; } = Environment.OSVersion.ToString();
    public string DotNetVersion { get; set; } = Environment.Version.ToString();
    public int ProcessorCount { get; set; } = Environment.ProcessorCount;
    public List<BenchmarkMetrics> Cases { get; set; } = new();
}

internal static class BenchmarkRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static long _blackhole;

    public static BenchmarkMetrics ExecuteCase(BenchmarkCase bench)
    {
        int batch = Math.Max(1, bench.BatchSize);
        int warmup = Math.Max(1, bench.WarmupIterations);
        int measured = Math.Max(1, bench.MeasuredIterations);
        long[] sampleTicks = new long[measured];

        bench.Setup?.Invoke();
        try
        {
            long verifyVal = 0;
            for (int w = 0; w < warmup; w++)
            {
                for (int b = 0; b < batch; b++)
                {
                    verifyVal = bench.Run();
                    Volatile.Write(ref _blackhole, verifyVal);
                }
            }

            bool verified = bench.Verify is null || bench.Verify(verifyVal);

            // Stabilize heap before entering measured region (never collect inside measured iterations).
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

            using var proc = Process.GetCurrentProcess();
            TimeSpan cpuBefore = proc.TotalProcessorTime;
            int gen0Before = GC.CollectionCount(0);
            int gen1Before = GC.CollectionCount(1);
            int gen2Before = GC.CollectionCount(2);
            long allocBefore = bench.IsMultiThreaded
                ? GC.GetTotalAllocatedBytes(precise: true)
                : GC.GetAllocatedBytesForCurrentThread();

            long sink = 0;
            for (int i = 0; i < measured; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                for (int b = 0; b < batch; b++)
                {
                    sink ^= bench.Run();
                }
                sampleTicks[i] = Stopwatch.GetTimestamp() - t0;
            }
            Volatile.Write(ref _blackhole, sink);

            long allocAfter = bench.IsMultiThreaded
                ? GC.GetTotalAllocatedBytes(precise: true)
                : GC.GetAllocatedBytesForCurrentThread();
            int gen0Delta = GC.CollectionCount(0) - gen0Before;
            int gen1Delta = GC.CollectionCount(1) - gen1Before;
            int gen2Delta = GC.CollectionCount(2) - gen2Before;

            proc.Refresh();
            double cpuMs = (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            double privateMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
            double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
            int handles = proc.HandleCount;

            double nsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;
            double[] samplesNs = new double[measured];
            double sum = 0;
            for (int i = 0; i < measured; i++)
            {
                double ns = (sampleTicks[i] * nsPerTick) / batch;
                samplesNs[i] = ns;
                sum += ns;
            }

            Array.Sort(samplesNs);
            double mean = sum / measured;
            double varSum = 0;
            for (int i = 0; i < measured; i++)
            {
                double d = samplesNs[i] - mean;
                varSum += d * d;
            }
            double stdDev = Math.Sqrt(varSum / measured);

            double median = Percentile(samplesNs, 0.50);
            double p95 = Percentile(samplesNs, 0.95);
            double p99 = Percentile(samplesNs, 0.99);
            long totalOps = (long)measured * batch;
            double allocPerOp = Math.Max(0, allocAfter - allocBefore) / (double)totalOps;
            double opsPerSec = median > 0.0001 ? 1_000_000_000.0 / median : 0.0;

            return new BenchmarkMetrics
            {
                Id = bench.Id,
                Suite = bench.Suite,
                Name = bench.Name,
                TargetNote = bench.TargetNote,
                Launches = 1,
                MeasuredSamples = measured,
                BatchSize = batch,
                TotalOps = totalOps,
                MedianNs = Math.Round(median, 2),
                P95Ns = Math.Round(p95, 2),
                P99Ns = Math.Round(p99, 2),
                MeanNs = Math.Round(mean, 2),
                StdDevNs = Math.Round(stdDev, 2),
                MinNs = Math.Round(samplesNs[0], 2),
                MaxNs = Math.Round(samplesNs[measured - 1], 2),
                OpsPerSec = Math.Round(opsPerSec, 2),
                AllocatedBytesPerOp = Math.Round(allocPerOp, 2),
                Gen0Delta = gen0Delta,
                Gen1Delta = gen1Delta,
                Gen2Delta = gen2Delta,
                ProcessCpuMs = Math.Round(cpuMs, 2),
                PrivateBytesMb = Math.Round(privateMb, 2),
                WorkingSetMb = Math.Round(wsMb, 2),
                HandleCount = handles,
                ZeroAllocTarget = bench.ZeroAllocTarget,
                Verified = verified
            };
        }
        finally
        {
            bench.Teardown?.Invoke();
        }
    }

    public static BenchmarkRunReport AggregateLaunches(IReadOnlyList<BenchmarkRunReport> reports, string suite, int seed)
    {
        var agg = new BenchmarkRunReport
        {
            Seed = seed,
            Suite = suite,
            Launches = reports.Count,
            TimestampUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };

        if (reports.Count == 0) return agg;

        var caseIds = reports[0].Cases.Select(c => c.Id).ToList();
        foreach (string id in caseIds)
        {
            var group = reports
                .Select(r => r.Cases.FirstOrDefault(c => c.Id == id))
                .Where(c => c is not null)
                .Cast<BenchmarkMetrics>()
                .ToList();
            if (group.Count == 0) continue;

            var first = group[0];
            double medianNs = MedianOf(group.Select(g => g.MedianNs));
            agg.Cases.Add(new BenchmarkMetrics
            {
                Id = first.Id,
                Suite = first.Suite,
                Name = first.Name,
                TargetNote = first.TargetNote,
                Launches = group.Count,
                MeasuredSamples = first.MeasuredSamples,
                BatchSize = first.BatchSize,
                TotalOps = first.TotalOps,
                MedianNs = Math.Round(medianNs, 2),
                P95Ns = Math.Round(MedianOf(group.Select(g => g.P95Ns)), 2),
                P99Ns = Math.Round(MedianOf(group.Select(g => g.P99Ns)), 2),
                MeanNs = Math.Round(MedianOf(group.Select(g => g.MeanNs)), 2),
                StdDevNs = Math.Round(MedianOf(group.Select(g => g.StdDevNs)), 2),
                MinNs = Math.Round(group.Min(g => g.MinNs), 2),
                MaxNs = Math.Round(group.Max(g => g.MaxNs), 2),
                OpsPerSec = Math.Round(medianNs > 0.0001 ? 1_000_000_000.0 / medianNs : 0.0, 2),
                AllocatedBytesPerOp = Math.Round(MedianOf(group.Select(g => g.AllocatedBytesPerOp)), 2),
                Gen0Delta = (int)Math.Round(MedianOf(group.Select(g => (double)g.Gen0Delta))),
                Gen1Delta = (int)Math.Round(MedianOf(group.Select(g => (double)g.Gen1Delta))),
                Gen2Delta = (int)Math.Round(MedianOf(group.Select(g => (double)g.Gen2Delta))),
                ProcessCpuMs = Math.Round(MedianOf(group.Select(g => g.ProcessCpuMs)), 2),
                PrivateBytesMb = Math.Round(MedianOf(group.Select(g => g.PrivateBytesMb)), 2),
                WorkingSetMb = Math.Round(MedianOf(group.Select(g => g.WorkingSetMb)), 2),
                HandleCount = (int)Math.Round(MedianOf(group.Select(g => (double)g.HandleCount))),
                ZeroAllocTarget = first.ZeroAllocTarget,
                Verified = group.All(g => g.Verified)
            });
        }

        return agg;
    }

    public static void WriteResults(string outputDir, BenchmarkRunReport report)
    {
        Directory.CreateDirectory(outputDir);
        string jsonPath = Path.Combine(outputDir, "results.json");
        string csvPath = Path.Combine(outputDir, "results.csv");

        File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, JsonOptions), new UTF8Encoding(false));

        var sb = new StringBuilder(4096);
        sb.AppendLine("id,suite,name,launches,samples,batch_size,total_ops,median_ns,p95_ns,p99_ns,mean_ns,stddev_ns,ops_per_sec,alloc_b_per_op,gen0,gen1,gen2,cpu_ms,private_mb,ws_mb,handles,verified,target");
        foreach (var c in report.Cases)
        {
            sb.Append(CsvEscape(c.Id)).Append(',')
              .Append(CsvEscape(c.Suite)).Append(',')
              .Append(CsvEscape(c.Name)).Append(',')
              .Append(c.Launches.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(c.MeasuredSamples.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(c.BatchSize.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(c.TotalOps.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(c.MedianNs.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.P95Ns.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.P99Ns.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.MeanNs.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.StdDevNs.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.OpsPerSec.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.AllocatedBytesPerOp.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.Gen0Delta.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(c.Gen1Delta.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(c.Gen2Delta.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(c.ProcessCpuMs.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.PrivateBytesMb.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.WorkingSetMb.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.HandleCount.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(c.Verified ? "true" : "false").Append(',')
              .Append(CsvEscape(c.TargetNote))
              .AppendLine();
        }
        File.WriteAllText(csvPath, sb.ToString(), new UTF8Encoding(false));
    }

    public static BenchmarkRunReport? LoadReport(string dirOrFile)
    {
        string path = Directory.Exists(dirOrFile) ? Path.Combine(dirOrFile, "results.json") : dirOrFile;
        if (!File.Exists(path)) return null;
        string json = File.ReadAllText(path, Encoding.UTF8);
        return JsonSerializer.Deserialize<BenchmarkRunReport>(json, JsonOptions);
    }

    public static string FormatMarkdownTable(BenchmarkRunReport report)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine($"# TaoView.Perf Summary (seed={report.Seed}, launches={report.Launches}, suite={report.Suite})");
        sb.AppendLine();
        sb.AppendLine($"- Machine: `{report.MachineName}` ({report.ProcessorCount} logical CPUs), .NET `{report.DotNetVersion}`");
        sb.AppendLine($"- Timestamp: `{report.TimestampUtc}`");
        sb.AppendLine();
        sb.AppendLine("| ID | Suite | Case | Median | P95 | P99 | Mean | Ops/s | Alloc B/op | Gen0/1/2 | OK |");
        sb.AppendLine("|---|---|---|---:|---:|---:|---:|---:|---:|---:|:---:|");
        foreach (var c in report.Cases)
        {
            sb.Append("| `").Append(c.Id).Append("` | ")
              .Append(c.Suite).Append(" | ")
              .Append(c.Name).Append(" | ")
              .Append(FormatDuration(c.MedianNs)).Append(" | ")
              .Append(FormatDuration(c.P95Ns)).Append(" | ")
              .Append(FormatDuration(c.P99Ns)).Append(" | ")
              .Append(FormatDuration(c.MeanNs)).Append(" | ")
              .Append(FormatOps(c.OpsPerSec)).Append(" | ")
              .Append(FormatBytes(c.AllocatedBytesPerOp)).Append(" | ")
              .Append($"{c.Gen0Delta}/{c.Gen1Delta}/{c.Gen2Delta}").Append(" | ")
              .Append(c.Verified ? "PASS" : "FAIL")
              .AppendLine(" |");
        }
        return sb.ToString();
    }

    public static int CompareReports(string baselineDir, string optimizedDir, bool failOnRegression)
    {
        var baseReport = LoadReport(baselineDir);
        var optReport = LoadReport(optimizedDir);
        if (baseReport is null)
        {
            Console.Error.WriteLine($"Baseline report not found at: {baselineDir}");
            return 2;
        }
        if (optReport is null)
        {
            Console.Error.WriteLine($"Optimized report not found at: {optimizedDir}");
            return 2;
        }

        var optMap = optReport.Cases.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var regressions = new List<string>();

        Console.WriteLine("| ID | Case | Base Median | Opt Median | Speedup | P99 Delta | Base Alloc | Opt Alloc | Status |");
        Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---:|---|");

        foreach (var b in baseReport.Cases)
        {
            if (!optMap.TryGetValue(b.Id, out var o))
            {
                Console.WriteLine($"| `{b.Id}` | {b.Name} | {FormatDuration(b.MedianNs)} | MISSING | - | - | {FormatBytes(b.AllocatedBytesPerOp)} | - | MISSING |");
                regressions.Add($"{b.Id}: missing in optimized report");
                continue;
            }

            double speedup = o.MedianNs > 0.001 ? b.MedianNs / o.MedianNs : 0.0;
            double medRegPct = b.MedianNs > 0.001 ? ((o.MedianNs - b.MedianNs) / b.MedianNs) * 100.0 : 0.0;
            double p99RegPct = b.P99Ns > 0.001 ? ((o.P99Ns - b.P99Ns) / b.P99Ns) * 100.0 : 0.0;

            string status = "OK";
            if (!o.Verified)
            {
                status = "VERIFY_FAIL";
                regressions.Add($"{b.Id}: correctness verification failed");
            }
            else if (o.ZeroAllocTarget && o.AllocatedBytesPerOp > 0.5)
            {
                status = "ALLOC_FAIL";
                regressions.Add($"{b.Id}: zero-alloc target allocated {o.AllocatedBytesPerOp:F1} B/op");
            }
            else if (medRegPct > 5.0)
            {
                status = "MED_REGRESS";
                regressions.Add($"{b.Id}: median regressed +{medRegPct:F1}%");
            }
            else if (p99RegPct > 10.0)
            {
                status = "P99_REGRESS";
                regressions.Add($"{b.Id}: p99 regressed +{p99RegPct:F1}%");
            }
            else if (speedup >= 1.10)
            {
                status = "FASTER";
            }

            Console.WriteLine(
                $"| `{b.Id}` | {b.Name} | {FormatDuration(b.MedianNs)} | {FormatDuration(o.MedianNs)} | " +
                $"{speedup:F2}x | {p99RegPct:+0.0;-0.0;0.0}% | {FormatBytes(b.AllocatedBytesPerOp)} | {FormatBytes(o.AllocatedBytesPerOp)} | {status} |");
        }

        Console.WriteLine();
        if (regressions.Count > 0)
        {
            Console.WriteLine($"Regressions/Failures detected: {regressions.Count}");
            foreach (string r in regressions) Console.WriteLine($"  - {r}");
            return failOnRegression ? 1 : 0;
        }

        Console.WriteLine("Comparison passed with 0 regressions.");
        return 0;
    }

    public static string FormatDuration(double ns)
    {
        if (ns >= 1_000_000.0) return $"{ns / 1_000_000.0:F2} ms";
        if (ns >= 1_000.0) return $"{ns / 1_000.0:F2} us";
        return $"{ns:F1} ns";
    }

    public static string FormatOps(double ops)
    {
        if (ops >= 1_000_000.0) return $"{ops / 1_000_000.0:F2}M";
        if (ops >= 1_000.0) return $"{ops / 1_000.0:F1}K";
        return $"{ops:F1}";
    }

    public static string FormatBytes(double bytes)
    {
        if (bytes >= 1024.0 * 1024.0) return $"{bytes / (1024.0 * 1024.0):F2} MiB";
        if (bytes >= 1024.0) return $"{bytes / 1024.0:F1} KiB";
        return $"{bytes:F0} B";
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];
        double idx = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(idx);
        int hi = Math.Min(sorted.Length - 1, lo + 1);
        double frac = idx - lo;
        return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
    }

    private static double MedianOf(IEnumerable<double> values)
    {
        double[] arr = values.OrderBy(v => v).ToArray();
        return Percentile(arr, 0.50);
    }

    private static string CsvEscape(string s)
    {
        if (s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0) return s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }
}
