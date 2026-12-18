using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;

namespace TaoView.Perf;

internal static class IconBenchmarks
{
    public static IReadOnlyList<BenchmarkCase> CreateCases(int seed)
    {
        var rawRound256 = BenchmarkFixtures.CreateSyntheticIconBitmap(seed, 256, hardSquare: false);
        var rawSquare256 = BenchmarkFixtures.CreateSyntheticIconBitmap(seed + 1, 256, hardSquare: true);
        var customFrame256 = BenchmarkFixtures.CreateSyntheticIconBitmap(seed + 2, 256, hardSquare: false);

        var workingSet = new BitmapSource[64];
        for (int i = 0; i < workingSet.Length; i++)
        {
            workingSet[i] = BenchmarkFixtures.CreateSyntheticIconBitmap(seed + 100 + i, 128, hardSquare: (i & 1) == 0);
        }

        string? ico01TempDir = null;
        string? ico01FilePath = null;
        IconExtractor? ico01Extractor = null;

        string? ico06TempDir = null;
        IconPackService? ico06PackService = null;
        IconPackLookupRequest[]? ico06Requests = null;
        int ico06Cursor = 0;

        IconExtractor? fillRatioExtractor = null;

        return new List<BenchmarkCase>
        {
            new()
            {
                Id = "ICO-01",
                Suite = "icon",
                Name = "IconExtractor.ExtractIcon (warm cached 128px hit)",
                TargetNote = "20x faster",
                WarmupIterations = 20,
                MeasuredIterations = 150,
                BatchSize = 5,
                Setup = () =>
                {
                    ico01TempDir = Path.Combine(Path.GetTempPath(), $"TaoViewPerf_Ico01_{seed}_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(ico01TempDir);
                    ico01FilePath = Path.Combine(ico01TempDir, "sample.txt");
                    File.WriteAllText(ico01FilePath, "icon cache target", Encoding.UTF8);
                    ico01Extractor = new IconExtractor();
                    ico01Extractor.SetIconPackResolver(_ => new IconPackResolvedIcon(rawRound256, CompositeWithGlassTile: true));
                    _ = ico01Extractor.ExtractIcon(ico01FilePath, 128);
                },
                Run = () =>
                {
                    var img = ico01Extractor!.ExtractIcon(ico01FilePath!, 128);
                    return img is BitmapSource bs ? bs.PixelWidth : 0;
                },
                Verify = v => v == 128,
                Teardown = () =>
                {
                    ico01Extractor?.ClearCache();
                    ico01Extractor = null;
                    BenchmarkFixtures.SafeDeleteDirectory(ico01TempDir);
                    ico01TempDir = null;
                }
            },
            new()
            {
                Id = "ICO-02",
                Suite = "icon",
                Name = "IconCompositor.Composite (96px LiquidGlass)",
                TargetNote = "1.5x faster, >=95% lower temp alloc",
                WarmupIterations = 8,
                MeasuredIterations = 50,
                BatchSize = 1,
                Run = () =>
                {
                    var bmp = IconCompositor.Composite(rawRound256, 96, isDock: false, IconRenderStyles.LiquidGlass);
                    return bmp.PixelWidth * bmp.PixelHeight;
                },
                Verify = v => v == 96 * 96
            },
            new()
            {
                Id = "ICO-03",
                Suite = "icon",
                Name = "IconCompositor.Composite (128px DarkObsidian)",
                TargetNote = "2x faster, >=95% lower temp alloc",
                WarmupIterations = 8,
                MeasuredIterations = 40,
                BatchSize = 1,
                Run = () =>
                {
                    var bmp = IconCompositor.Composite(rawSquare256, 128, isDock: true, IconRenderStyles.DarkObsidian);
                    return bmp.PixelWidth * bmp.PixelHeight;
                },
                Verify = v => v == 128 * 128
            },
            new()
            {
                Id = "ICO-04",
                Suite = "icon",
                Name = "IconCompositor.CompositeWithCustomFrame (256px)",
                TargetNote = "2x faster",
                WarmupIterations = 3,
                MeasuredIterations = 15,
                BatchSize = 1,
                Run = () =>
                {
                    var bmp = IconCompositor.CompositeWithCustomFrame(rawRound256, customFrame256, 256, isDock: true);
                    return bmp.PixelWidth * bmp.PixelHeight;
                },
                Verify = v => v == 256 * 256
            },
            new()
            {
                Id = "ICO-05",
                Suite = "icon",
                Name = "IconExtractor.MeasureIconFillRatio (64-icon working set)",
                TargetNote = ">=95% warm hits, pooled pixel scan",
                WarmupIterations = 5,
                MeasuredIterations = 100,
                BatchSize = 1,
                Setup = () => fillRatioExtractor = new IconExtractor(),
                Run = () =>
                {
                    long sum = 0;
                    for (int i = 0; i < workingSet.Length; i++)
                    {
                        double ratio = fillRatioExtractor!.MeasureIconFillRatio(workingSet[i]);
                        sum += (long)(ratio * 1000.0);
                    }
                    return sum;
                },
                Verify = v => v > 0,
                Teardown = () => fillRatioExtractor = null
            },
            new()
            {
                Id = "ICO-06",
                Suite = "icon",
                Name = "IconPackService.ResolveIcon (1,000 rules, 100 prefixes, 200 tools)",
                TargetNote = "5x faster rule matching",
                WarmupIterations = 20,
                MeasuredIterations = 150,
                BatchSize = 10,
                Setup = () =>
                {
                    (ico06TempDir, ico06PackService, ico06Requests) = CreateLargeIconPackFixture(seed, rawRound256);
                    ico06Cursor = 0;
                },
                Run = () =>
                {
                    var req = ico06Requests![(ico06Cursor++) % ico06Requests.Length];
                    var resolved = ico06PackService!.ResolveIcon(req);
                    return resolved is not null ? 1 : 0;
                },
                Verify = v => v >= 0,
                Teardown = () =>
                {
                    ico06PackService?.Dispose();
                    ico06PackService = null;
                    ico06Requests = null;
                    IconCompositor.SetPackFallback(null, null, null);
                    IconCompositor.SetActiveStyle(IconRenderStyles.LiquidGlass);
                    BenchmarkFixtures.SafeDeleteDirectory(ico06TempDir);
                    ico06TempDir = null;
                }
            }
        };
    }

    private static (string TempDir, IconPackService Service, IconPackLookupRequest[] Requests)
        CreateLargeIconPackFixture(int seed, BitmapSource sampleIcon)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"TaoViewPerf_Pack_{seed}_{Guid.NewGuid():N}");
        string packDir = Path.Combine(tempDir, "pack");
        string iconsDir = Path.Combine(packDir, "icons");
        Directory.CreateDirectory(iconsDir);

        string iconRel = "icons/base.png";
        string iconFull = Path.Combine(packDir, "icons", "base.png");
        BenchmarkFixtures.SaveBitmapAsPng(sampleIcon, iconFull);

        var rules = new List<IconPackRule>(1000);
        for (int i = 0; i < 900; i++)
        {
            rules.Add(new IconPackRule
            {
                IconFile = iconRel,
                ExeNames = new List<string> { $"app_{i:D4}.exe" },
                Extensions = i < 50 ? new List<string> { $".ext{i:D2}" } : new List<string>(),
                DisplayNames = new List<string> { $"BenchApp {i:D4}" }
            });
        }
        for (int p = 0; p < 100; p++)
        {
            rules.Add(new IconPackRule
            {
                IconFile = iconRel,
                AumidPrefixes = new List<string> { $"Vendor{p:D3}.Suite." },
                ExcludeStandalonePwa = (p & 1) == 0
            });
        }

        var manifest = new IconPackManifest
        {
            Id = "bench-pack",
            Name = "Bench Pack",
            Version = "1.0.0",
            CompositeWithGlassTile = false,
            Rules = rules
        };
        File.WriteAllText(
            Path.Combine(packDir, "manifest.json"),
            JsonSerializer.Serialize(manifest),
            new UTF8Encoding(false));

        var installedBuilder = ImmutableArray.CreateBuilder<InstalledExtensionInfo>(201);
        installedBuilder.Add(new InstalledExtensionInfo
        {
            Manifest = new ExtensionManifest
            {
                Id = "bench-pack",
                Kind = ExtensionKinds.IconPack,
                Name = "Bench Pack",
                Version = "1.0.0",
                IconPackManifestPath = "manifest.json"
            },
            InstallDirectory = packDir,
            IsEnabled = true
        });

        for (int t = 0; t < 200; t++)
        {
            installedBuilder.Add(new InstalledExtensionInfo
            {
                Manifest = new ExtensionManifest
                {
                    Id = $"bench-tool-{t:D3}",
                    Kind = ExtensionKinds.NativeTool,
                    Name = $"Bench Tool {t:D3}",
                    IconPath = iconRel
                },
                InstallDirectory = packDir,
                IsEnabled = true,
                ResolvedEntryPointPath = $@"C:\Tools\BenchTool{t:D3}\tool_{t:D3}.exe"
            });
        }

        var cfg = DefaultConfigFactory.CreateDefault();
        cfg.Extensions.IconPackEnabled = true;
        cfg.Extensions.ActiveIconPackId = "bench-pack";

        var stubConfig = new StubConfigService(cfg, tempDir);
        var stubExt = new StubExtensionManagerService(tempDir, installedBuilder.ToImmutable());
        var stubExtractor = new IconExtractor();
        var service = new IconPackService(stubConfig, stubExt, stubExtractor);

        // Mix of exe hits, late AUMID prefix hits, native tool hits, and misses
        var requests = new IconPackLookupRequest[]
        {
            new(ExePath: @"C:\Apps\app_0450.exe", DisplayName: "BenchApp 0450"),
            new(AppUserModelId: "Vendor095.Suite.MainApp!App", ExePath: @"C:\Apps\unknown.exe"),
            new(AppUserModelId: "Unmatched.Vendor.App!App", ExePath: @"C:\Tools\BenchTool195\tool_195.exe"),
            new(AppUserModelId: "Miss.Vendor.App!App", ExePath: @"C:\Apps\totally_missing.exe", Extension: ".unknown")
        };

        return (tempDir, service, requests);
    }

    private sealed class StubConfigService : IConfigService
    {
        public TaoViewConfig Current { get; }
        public string DataDirectory { get; }
        public string BackupFilePath { get; }
        public event Action<TaoViewConfig>? ConfigChanged;

        public StubConfigService(TaoViewConfig current, string dir)
        {
            Current = current;
            DataDirectory = dir;
            BackupFilePath = Path.Combine(dir, "backup.json");
        }

        public void Update(Action<TaoViewConfig> mutate)
        {
            mutate(Current);
            ConfigChanged?.Invoke(Current);
        }

        public void ResetToDefaults() { }
        public string LoadQuickNotes() => string.Empty;
        public void SaveQuickNotes(string content) { }
    }

    private sealed class StubExtensionManagerService : IExtensionManagerService
    {
        public string ExtensionsDirectory { get; }
        public ImmutableArray<InstalledExtensionInfo> Installed { get; }
        public ImmutableArray<ExtensionCatalogItem> Catalog => ImmutableArray<ExtensionCatalogItem>.Empty;
        public ExtensionStatusSnapshot Status => new(ExtensionOperationState.Ready);

        public event Action<ImmutableArray<InstalledExtensionInfo>>? ExtensionsChanged;
        public event Action<ImmutableArray<ExtensionCatalogItem>>? CatalogChanged;
        public event Action<ExtensionStatusSnapshot>? StatusChanged;

        public StubExtensionManagerService(string dir, ImmutableArray<InstalledExtensionInfo> installed)
        {
            ExtensionsDirectory = dir;
            Installed = installed;
        }

        public void ReloadInstalled() => ExtensionsChanged?.Invoke(Installed);
        public Task<ImmutableArray<ExtensionCatalogItem>> RefreshCatalogAsync(CancellationToken ct = default)
        {
            CatalogChanged?.Invoke(Catalog);
            return Task.FromResult(Catalog);
        }
        public Task<ExtensionOperationResult> DownloadAndInstallAsync(string extensionId, bool enableAfterInstall = true, CancellationToken ct = default)
            => Task.FromResult(new ExtensionOperationResult(false, "stub"));
        public Task<ExtensionOperationResult> InstallFromLocalPathAsync(string localPath, bool enableAfterInstall = true)
            => Task.FromResult(new ExtensionOperationResult(false, "stub"));
        public bool SetExtensionEnabled(string extensionId, bool enabled)
        {
            StatusChanged?.Invoke(Status);
            return true;
        }
        public bool UninstallExtension(string extensionId) => false;
        public InstalledExtensionInfo? ResolveEnabledToolByCapability(string capability) => null;
        public bool TryLaunchCapabilityTool(string capability, string? arguments = null) => false;
        public bool TryInvokeCapabilityAction(string capability, string action = ExtensionActions.Open, IReadOnlyDictionary<string, string>? variables = null) => false;
        public bool LaunchToolExtension(string extensionId, string? arguments = null) => false;
        public void SetWindowProxy(Func<string, string, bool>? windowProxy) { }
        public void SetBridgeHost(IExtensionBridgeService? bridge) { }
        public void OpenExtensionsFolder() { }
    }
}
