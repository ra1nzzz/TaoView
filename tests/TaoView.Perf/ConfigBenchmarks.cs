using System.IO;
using TaoView.Models;
using TaoView.Services;

namespace TaoView.Perf;

internal static class ConfigBenchmarks
{
    public static IReadOnlyList<BenchmarkCase> CreateCases(int seed)
    {
        var defaultCfg = DefaultConfigFactory.CreateDefault();
        var largeCfgA = BenchmarkFixtures.CreateLargeConfig(seed, 100, 64, 1000);
        var largeCfgEqual = BenchmarkFixtures.CreateLargeConfig(seed, 100, 64, 1000);

        var largeCfgTheme = BenchmarkFixtures.CreateLargeConfig(seed, 100, 64, 1000);
        largeCfgTheme.General.Theme = "MidnightGlass";

        var largeCfgNotes = BenchmarkFixtures.CreateLargeConfig(seed, 100, 64, 1000);
        largeCfgNotes.NotesSync.LastSyncLatencyMs = 147;
        largeCfgNotes.NotesSync.LastSyncMessage = "Updated sync status";

        var largeCfgGrid = BenchmarkFixtures.CreateLargeConfig(seed, 100, 64, 1000);
        const string lastGridKey = @"C:\Users\Bench\Desktop\Item_0999.lnk";
        largeCfgGrid.DesktopZones.IconGridPositions[lastGridKey] = new DesktopIconGridPosition
        {
            PageId = 2,
            Col = 18,
            Row = 12
        };

        string? tempDir = null;
        ConfigService? configService = null;
        int updateCounter = 0;

        return new List<BenchmarkCase>
        {
            new()
            {
                Id = "CFG-01",
                Suite = "config",
                Name = "ConfigChangeClassifier.Snapshot (default)",
                TargetNote = "5x faster",
                WarmupIterations = 25,
                MeasuredIterations = 150,
                BatchSize = 1,
                Run = () =>
                {
                    var snap = ConfigChangeClassifier.Snapshot(defaultCfg);
                    return snap.Dock.PinnedApps.Count + snap.Widgets.Cards.Count;
                },
                Verify = v => v == defaultCfg.Dock.PinnedApps.Count + defaultCfg.Widgets.Cards.Count
            },
            new()
            {
                Id = "CFG-02",
                Suite = "config",
                Name = "ConfigChangeClassifier.Snapshot (large 100p/64c/1000g)",
                TargetNote = "10x faster",
                WarmupIterations = 5,
                MeasuredIterations = 30,
                BatchSize = 1,
                Run = () =>
                {
                    var snap = ConfigChangeClassifier.Snapshot(largeCfgA);
                    return snap.DesktopZones.IconGridPositions.Count + snap.Dock.PinnedApps.Count;
                },
                Verify = v => v == 1100
            },
            new()
            {
                Id = "CFG-03",
                Suite = "config",
                Name = "ConfigChangeClassifier.Classify (unchanged large)",
                TargetNote = "20x faster, 0 B/op",
                WarmupIterations = 5,
                MeasuredIterations = 30,
                BatchSize = 1,
                ZeroAllocTarget = false,
                Run = () => (long)ConfigChangeClassifier.Classify(largeCfgA, largeCfgEqual),
                Verify = v => v == (long)ConfigChangeDomains.None
            },
            new()
            {
                Id = "CFG-04",
                Suite = "config",
                Name = "ConfigChangeClassifier.Classify (theme-only mutation)",
                TargetNote = "10x faster",
                WarmupIterations = 5,
                MeasuredIterations = 30,
                BatchSize = 1,
                Run = () => (long)ConfigChangeClassifier.Classify(largeCfgA, largeCfgTheme),
                Verify = v => v == (long)ConfigChangeDomains.Theme
            },
            new()
            {
                Id = "CFG-05",
                Suite = "config",
                Name = "ConfigChangeClassifier.Classify (NotesSync-only mutation)",
                TargetNote = "10x faster",
                WarmupIterations = 5,
                MeasuredIterations = 30,
                BatchSize = 1,
                Run = () => (long)ConfigChangeClassifier.Classify(largeCfgA, largeCfgNotes),
                Verify = v => v == (long)ConfigChangeDomains.NotesSync
            },
            new()
            {
                Id = "CFG-06",
                Suite = "config",
                Name = "ConfigChangeClassifier.Classify (last grid pos changed)",
                TargetNote = "5x faster",
                WarmupIterations = 5,
                MeasuredIterations = 30,
                BatchSize = 1,
                Run = () => (long)ConfigChangeClassifier.Classify(largeCfgA, largeCfgGrid),
                Verify = v => v == (long)ConfigChangeDomains.DesktopZones
            },
            new()
            {
                Id = "CFG-07",
                Suite = "config",
                Name = "ConfigService.Update (real temp-file durable write)",
                TargetNote = "2x faster",
                WarmupIterations = 3,
                MeasuredIterations = 20,
                BatchSize = 1,
                Setup = () =>
                {
                    tempDir = Path.Combine(Path.GetTempPath(), $"TaoViewPerf_Cfg_{seed}_{Guid.NewGuid():N}");
                    configService = new ConfigService(tempDir);
                    updateCounter = 0;
                },
                Run = () =>
                {
                    int n = ++updateCounter;
                    configService!.Update(c => c.NotesSync.LastSyncLatencyMs = n);
                    return configService.Current.NotesSync.LastSyncLatencyMs;
                },
                Verify = v => v > 0,
                Teardown = () =>
                {
                    BenchmarkFixtures.SafeDeleteDirectory(tempDir);
                    tempDir = null;
                    configService = null;
                }
            }
        };
    }
}
