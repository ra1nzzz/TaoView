namespace TaoView.Perf;

internal static class RuntimeBenchmarks
{
    public static IReadOnlyList<BenchmarkCase> CreateCases(int seed)
    {
        var rng = new Random(seed + 700);
        int[] mixedDueMs = new int[1000];
        for (int i = 0; i < mixedDueMs.Length; i++)
        {
            mixedDueMs[i] = 5_000 + rng.Next(55_000);
        }

        System.Threading.Timer? singleTimer = null;
        int callbackCount = 0;

        return new List<BenchmarkCase>
        {
            new()
            {
                Id = "RUN-01",
                Suite = "runtime",
                Name = "Timer debounce coalescing (10,000 reschedules, 1 key)",
                TargetNote = "RuntimeScheduler keyed debounce baseline",
                WarmupIterations = 5,
                MeasuredIterations = 30,
                BatchSize = 1,
                Setup = () =>
                {
                    callbackCount = 0;
                    singleTimer = new System.Threading.Timer(
                        _ => Interlocked.Increment(ref callbackCount),
                        null,
                        Timeout.Infinite,
                        Timeout.Infinite);
                },
                Run = () =>
                {
                    long updated = 0;
                    for (int i = 0; i < 10_000; i++)
                    {
                        if (singleTimer!.Change(60_000, Timeout.Infinite))
                            updated++;
                    }
                    singleTimer!.Change(Timeout.Infinite, Timeout.Infinite);
                    return updated;
                },
                Verify = v => v == 10_000 && Volatile.Read(ref callbackCount) == 0,
                Teardown = () =>
                {
                    singleTimer?.Dispose();
                    singleTimer = null;
                }
            },
            new()
            {
                Id = "RUN-02",
                Suite = "runtime",
                Name = "Multi-key timer schedule + cancel (1,000 keys, mixed deadlines)",
                TargetNote = "Shared monotonic priority-queue scheduler baseline",
                WarmupIterations = 3,
                MeasuredIterations = 15,
                BatchSize = 1,
                Run = () =>
                {
                    var timers = new System.Threading.Timer[mixedDueMs.Length];
                    long scheduled = 0;
                    try
                    {
                        for (int i = 0; i < mixedDueMs.Length; i++)
                        {
                            timers[i] = new System.Threading.Timer(
                                static _ => { },
                                null,
                                mixedDueMs[i],
                                Timeout.Infinite);
                            scheduled++;
                        }
                    }
                    finally
                    {
                        for (int i = 0; i < timers.Length; i++)
                        {
                            timers[i]?.Dispose();
                        }
                    }
                    return scheduled;
                },
                Verify = v => v == 1000
            }
        };
    }
}
