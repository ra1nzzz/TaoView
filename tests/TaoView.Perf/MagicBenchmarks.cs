using System.Collections.Immutable;
using TaoView.Services.Magic;

namespace TaoView.Perf;

internal static class MagicBenchmarks
{
    public static IReadOnlyList<BenchmarkCase> CreateCases(int seed)
    {
        string[] exprCorpus = BuildExpressionCorpus(100);

        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var evalState = new MagicWidgetStateBag();
        evalState.Values["a"] = 42.5;
        evalState.Values["b"] = 17.25;
        evalState.Values["c"] = 8.0;
        evalState.Values["flag"] = true;
        evalState.Values["name"] = "TaoView";

        var evalCtx = new MagicEvalContext(
            evalState,
            new Dictionary<string, MagicSourceDataSnapshot>(StringComparer.Ordinal),
            now);

        var numExpr = MustCompile("((state.a * 2 + state.b - state.c) / 3 + (state.a - state.b) * 1.5 + 12.5) / 2");
        var callExpr = MustCompile("clamp(min(max(state.a, state.b), state.a + state.c), 0, 100) + round(abs(state.b - state.a))");
        var condExpr = MustCompile("state.flag && (state.a > 10 || state.b < 0) ? (state.c >= 8 ? state.a + 1 : state.b) : 0");

        string lrc500 = BenchmarkFixtures.CreateLrcText(seed, 500);
        string lrc2000 = BenchmarkFixtures.CreateLrcText(seed + 1, 2000);
        var rng = new Random(seed + 99);
        double[] seekPositions = new double[256];
        for (int i = 0; i < seekPositions.Length; i++)
        {
            seekPositions[i] = rng.NextDouble() * 3200.0;
        }
        int seekCursor = 0;

        var (projPlan, projState, projSources) = BenchmarkFixtures.CreateMagicProjectionFixture(seed);
        var feedSourceIds = ImmutableArray.Create("feedA", "feedB");

        return new List<BenchmarkCase>
        {
            new()
            {
                Id = "MAG-01",
                Suite = "magic",
                Name = "MagicExpressionEngine.TryCompile (100 distinct exprs)",
                TargetNote = "2x faster",
                WarmupIterations = 5,
                MeasuredIterations = 30,
                BatchSize = 1,
                Run = () =>
                {
                    long ok = 0;
                    for (int i = 0; i < exprCorpus.Length; i++)
                    {
                        if (MagicExpressionEngine.TryCompile(exprCorpus[i], false, false, false, out var c, out _) && c is not null)
                            ok++;
                    }
                    return ok;
                },
                Verify = v => v == 100
            },
            new()
            {
                Id = "MAG-02",
                Suite = "magic",
                Name = "MagicExpressionEngine.TryEvaluate (20-node numeric)",
                TargetNote = "3x faster",
                WarmupIterations = 30,
                MeasuredIterations = 200,
                BatchSize = 50,
                Run = () =>
                {
                    bool ok = MagicExpressionEngine.TryEvaluate(numExpr, evalCtx, out var res, out _);
                    return ok && res is double d ? (long)(d * 100.0) : -1;
                },
                Verify = v => v > 0
            },
            new()
            {
                Id = "MAG-03",
                Suite = "magic",
                Name = "MagicExpressionEngine.TryEvaluate (nested 3-arg calls)",
                TargetNote = "Zero arg-array allocations",
                WarmupIterations = 30,
                MeasuredIterations = 200,
                BatchSize = 50,
                Run = () =>
                {
                    bool ok = MagicExpressionEngine.TryEvaluate(callExpr, evalCtx, out var res, out _);
                    return ok && res is double d ? (long)(d * 100.0) : -1;
                },
                Verify = v => v > 0
            },
            new()
            {
                Id = "MAG-04",
                Suite = "magic",
                Name = "MagicExpressionEngine.TryEvaluate (ternary + short-circuit)",
                TargetNote = "2x faster",
                WarmupIterations = 30,
                MeasuredIterations = 200,
                BatchSize = 50,
                Run = () =>
                {
                    bool ok = MagicExpressionEngine.TryEvaluate(condExpr, evalCtx, out var res, out _);
                    return ok && res is double d ? (long)(d * 100.0) : -1;
                },
                Verify = v => v == 4350
            },
            new()
            {
                Id = "MAG-05",
                Suite = "magic",
                Name = "MagicExpressionEngine.EvalCurrentLyric (500-line LRC)",
                TargetNote = "50x faster, 0 B/op cached",
                WarmupIterations = 5,
                MeasuredIterations = 40,
                BatchSize = 1,
                Run = () =>
                {
                    string line = MagicExpressionEngine.EvalCurrentLyric(lrc500, 420.5);
                    return line.Length;
                },
                Verify = v => v > 0
            },
            new()
            {
                Id = "MAG-06",
                Suite = "magic",
                Name = "MagicExpressionEngine.EvalCurrentLyric (2,000-line random seeks)",
                TargetNote = "50x faster",
                WarmupIterations = 3,
                MeasuredIterations = 15,
                BatchSize = 1,
                Run = () =>
                {
                    double pos = seekPositions[(seekCursor++) & 255];
                    string line = MagicExpressionEngine.EvalCurrentLyric(lrc2000, pos);
                    return line.Length;
                },
                Verify = v => v > 0
            },
            new()
            {
                Id = "MAG-07",
                Suite = "magic",
                Name = "MagicReducer.ProjectViewTree (61-node widget + feed)",
                TargetNote = "3x faster, >=70% lower alloc",
                WarmupIterations = 10,
                MeasuredIterations = 100,
                BatchSize = 1,
                Run = () =>
                {
                    var (root, issues) = MagicReducer.ProjectViewTree(projPlan, projState, projSources, now);
                    return root is null ? -1 : root.Children.Length + issues.Length;
                },
                Verify = v => v == 13
            },
            new()
            {
                Id = "MAG-08",
                Suite = "magic",
                Name = "MagicReducer.BuildMergedFeedItems (2 sources x 20 items)",
                TargetNote = "2x faster warm feed merge",
                WarmupIterations = 15,
                MeasuredIterations = 150,
                BatchSize = 2,
                Run = () =>
                {
                    var merged = MagicReducer.BuildMergedFeedItems(feedSourceIds, projSources, withinHours: 24, nowUtc: now, maxItems: 20);
                    return merged.Length;
                },
                Verify = v => v == 20
            }
        };
    }

    private static MagicCompiledExpr MustCompile(string raw)
    {
        if (!MagicExpressionEngine.TryCompile(raw, false, false, false, out var compiled, out var err) || compiled is null)
            throw new InvalidOperationException($"Failed to compile benchmark expression '{raw}': {err}");
        return compiled;
    }

    private static string[] BuildExpressionCorpus(int count)
    {
        var arr = new string[count];
        for (int i = 0; i < count; i++)
        {
            arr[i] = (i % 5) switch
            {
                0 => $"clamp(state.a + {i}, 0, {100 + i})",
                1 => $"state.flag ? formatNumber(state.a * {1 + (i % 7)}, 1) : 'idle-{i}'",
                2 => $"min(max(state.b, {i % 20}), state.a + {i % 13})",
                3 => $"round(abs(state.a - state.b) + {i * 0.5:F1})",
                _ => $"state.name + ' #' + string({i}) + (state.a > {i % 30} ? '!' : '.')"
            };
        }
        return arr;
    }
}
