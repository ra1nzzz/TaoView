using System.Reflection;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;

namespace TaoView.Perf;

internal static class WindowDesktopBenchmarks
{
    private static readonly Func<IReadOnlyList<WindowItem>, string> BuildFingerprintDelegate =
        CreateBuildFingerprintDelegate();

    public static IReadOnlyList<BenchmarkCase> CreateCases(int seed)
    {
        var (win20, pin10) = BenchmarkFixtures.CreateWindowsAndPins(seed, windowCount: 20, pinCount: 10);
        var (win200, pin100) = BenchmarkFixtures.CreateWindowsAndPins(seed, windowCount: 200, pinCount: 100);
        var (dskItems, dskSettings) = BenchmarkFixtures.CreateDesktopItemsAndSettings(seed, fileCount: 1000, zoneCount: 32);

        var customCardPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overflowPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 20; i++)
        {
            customCardPaths.Add(dskItems[i].FullPath);
            overflowPaths.Add(dskItems[20 + i].FullPath);
        }

        // Prebuild synthetic identity inputs for WIN-03
        var identityInputs = new (string Proc, string Exe, string? Aumid, string? Cmd, string? Icon, string? Display)[200];
        for (int i = 0; i < identityInputs.Length; i++)
        {
            int m = i % 4;
            identityInputs[i] = m switch
            {
                0 => ("msedge", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                      $"Contoso.App{i}_abc!App", null, null, $"PWA {i}"),
                1 => ("chrome_proxy", @"C:\Program Files\Google\Chrome\Application\chrome_proxy.exe",
                      null, $"\"chrome_proxy.exe\" --profile-directory=Default --app-id=crxid{i:D5}", null, $"Crx {i}"),
                2 => ("msedge", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                      "MSEdge.UserData.Default", null, null, "Microsoft Edge"),
                _ => ($"app{i}", $@"C:\Apps\Suite\app{i}.exe", null, null, null, $"App {i}")
            };
        }

        // Prebuild mutable config copy for DSK-02 rewrite + single-item reconciliation
        DesktopZonesSettings? rewriteSettings = null;
        string targetPathA = dskItems[10].FullPath;
        string targetPathB = @"C:\Users\Bench\Desktop\Renamed_0010.lnk";
        bool toggleName = false;

        return new List<BenchmarkCase>
        {
            new()
            {
                Id = "WIN-01",
                Suite = "window",
                Name = "WindowIdentityHelper.IsPinnedAppMatch (20w x 10p)",
                TargetNote = "3x faster",
                WarmupIterations = 25,
                MeasuredIterations = 150,
                BatchSize = 2,
                Run = () => MatchAllWindowsToPins(win20, pin10),
                Verify = v => v > 0
            },
            new()
            {
                Id = "WIN-02",
                Suite = "window",
                Name = "WindowIdentityHelper.IsPinnedAppMatch (200w x 100p)",
                TargetNote = "20x faster",
                WarmupIterations = 5,
                MeasuredIterations = 30,
                BatchSize = 1,
                Run = () => MatchAllWindowsToPins(win200, pin100),
                Verify = v => v > 0
            },
            new()
            {
                Id = "WIN-03",
                Suite = "window",
                Name = "WindowIdentityHelper.ClassifyIdentity (200 windows)",
                TargetNote = "Reduced regex/alloc overhead",
                WarmupIterations = 15,
                MeasuredIterations = 100,
                BatchSize = 1,
                Run = () =>
                {
                    long standaloneCount = 0;
                    for (int i = 0; i < identityInputs.Length; i++)
                    {
                        var inp = identityInputs[i];
                        var id = WindowIdentityHelper.ClassifyIdentity(
                            inp.Proc, inp.Exe, inp.Aumid, inp.Cmd, inp.Icon, inp.Display);
                        if (id.IsStandaloneApp) standaloneCount++;
                    }
                    return standaloneCount;
                },
                Verify = v => v == 100
            },
            new()
            {
                Id = "WIN-04",
                Suite = "window",
                Name = "WindowTrackerService.BuildFingerprint (200 windows)",
                TargetNote = "10x faster, 0 B/op",
                WarmupIterations = 20,
                MeasuredIterations = 150,
                BatchSize = 2,
                Run = () =>
                {
                    string fp = BuildFingerprintDelegate(win200);
                    return fp.Length;
                },
                Verify = v => v > 1000
            },
            new()
            {
                Id = "DSK-01",
                Suite = "desktop",
                Name = "DesktopItemsService.OrderLooseDesktopItems (1,000 items, 32 zones)",
                TargetNote = "5x faster",
                WarmupIterations = 10,
                MeasuredIterations = 80,
                BatchSize = 1,
                Run = () =>
                {
                    var ordered = DesktopItemsService.OrderLooseDesktopItems(
                        dskItems, dskSettings, customCardPaths, overflowPaths);
                    return ordered.Count;
                },
                Verify = v => v == 960
            },
            new()
            {
                Id = "DSK-02",
                Suite = "desktop",
                Name = "DesktopItemsService.RewritePathReferences + Sort (1,000 items)",
                TargetNote = "30x faster incremental reconciliation",
                WarmupIterations = 10,
                MeasuredIterations = 80,
                BatchSize = 1,
                Setup = () =>
                {
                    var (_, freshSettings) = BenchmarkFixtures.CreateDesktopItemsAndSettings(seed, 1000, 32);
                    rewriteSettings = freshSettings;
                    toggleName = false;
                },
                Run = () =>
                {
                    toggleName = !toggleName;
                    string from = toggleName ? targetPathA : targetPathB;
                    string to = toggleName ? targetPathB : targetPathA;
                    DesktopItemsService.RewritePathReferencesInConfig(rewriteSettings!, from, to);
                    var ordered = DesktopItemsService.OrderLooseDesktopItems(
                        dskItems, rewriteSettings!, customCardPaths, overflowPaths);
                    return ordered.Count;
                },
                Verify = v => v == 960,
                Teardown = () => rewriteSettings = null
            }
        };
    }

    private static long MatchAllWindowsToPins(IReadOnlyList<WindowItem> windows, IReadOnlyList<PinnedAppItem> pins)
    {
        long matches = 0;
        for (int w = 0; w < windows.Count; w++)
        {
            var win = windows[w];
            for (int p = 0; p < pins.Count; p++)
            {
                if (WindowIdentityHelper.IsPinnedAppMatch(pins[p], win))
                {
                    matches++;
                    break;
                }
            }
        }
        return matches;
    }

    private static Func<IReadOnlyList<WindowItem>, string> CreateBuildFingerprintDelegate()
    {
        var method = typeof(WindowTrackerService).GetMethod(
            "BuildFingerprint",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
            binder: null,
            types: new[] { typeof(IReadOnlyList<WindowItem>) },
            modifiers: null);
        if (method is null)
        {
            throw new MissingMethodException(nameof(WindowTrackerService), "BuildFingerprint");
        }
        return method.CreateDelegate<Func<IReadOnlyList<WindowItem>, string>>();
    }
}
