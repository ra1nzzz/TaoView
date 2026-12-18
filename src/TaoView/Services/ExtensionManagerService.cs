using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

public interface IExtensionManagerService
{
    string ExtensionsDirectory { get; }
    ImmutableArray<InstalledExtensionInfo> Installed { get; }
    ImmutableArray<ExtensionCatalogItem> Catalog { get; }
    ExtensionStatusSnapshot Status { get; }

    event Action<ImmutableArray<InstalledExtensionInfo>>? ExtensionsChanged;
    event Action<ImmutableArray<ExtensionCatalogItem>>? CatalogChanged;
    event Action<ExtensionStatusSnapshot>? StatusChanged;

    void ReloadInstalled();
    Task<ImmutableArray<ExtensionCatalogItem>> RefreshCatalogAsync(CancellationToken ct = default);
    Task<ExtensionOperationResult> DownloadAndInstallAsync(string extensionId, bool enableAfterInstall = true, CancellationToken ct = default);
    Task<ExtensionOperationResult> InstallFromLocalPathAsync(string localPath, bool enableAfterInstall = true);
    bool SetExtensionEnabled(string extensionId, bool enabled);
    bool UninstallExtension(string extensionId);

    InstalledExtensionInfo? ResolveEnabledToolByCapability(string capability);
    bool TryLaunchCapabilityTool(string capability, string? arguments = null);
    bool TryInvokeCapabilityAction(string capability, string action = ExtensionActions.Open, IReadOnlyDictionary<string, string>? variables = null);
    bool LaunchToolExtension(string extensionId, string? arguments = null);
    void SetWindowProxy(Func<string, string, bool>? windowProxy);
    void SetBridgeHost(IExtensionBridgeService? bridge);
    void OpenExtensionsFolder();
}

public sealed class ExtensionManagerService : IExtensionManagerService, IDisposable
{
    public const string ExtensionsReleaseTag = "extensions";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly IConfigService _config;
    private readonly GitHubNotesSyncService _gitHub;
    private readonly SemaphoreSlim _opGate = new(1, 1);
    private readonly object _stateLock = new();

    private ImmutableArray<InstalledExtensionInfo> _installed = ImmutableArray<InstalledExtensionInfo>.Empty;
    private ImmutableArray<ExtensionCatalogItem> _catalog = ImmutableArray<ExtensionCatalogItem>.Empty;
    private Dictionary<string, string> _releaseChecksums = new(StringComparer.OrdinalIgnoreCase);
    private ExtensionStatusSnapshot _status = new(ExtensionOperationState.Idle, "扩展中心就绪");
    private Func<string, string, bool>? _windowProxy;
    private IExtensionBridgeService? _bridge;
    private bool _disposed;

    public string ExtensionsDirectory { get; }
    public ImmutableArray<InstalledExtensionInfo> Installed => _installed;
    public ImmutableArray<ExtensionCatalogItem> Catalog => _catalog;
    public ExtensionStatusSnapshot Status => _status;

    public event Action<ImmutableArray<InstalledExtensionInfo>>? ExtensionsChanged;
    public event Action<ImmutableArray<ExtensionCatalogItem>>? CatalogChanged;
    public event Action<ExtensionStatusSnapshot>? StatusChanged;

    public ExtensionManagerService(IConfigService config, GitHubNotesSyncService gitHub)
    {
        _config = config;
        _gitHub = gitHub;
        ExtensionsDirectory = Path.Combine(_config.DataDirectory, "extensions");
        Directory.CreateDirectory(ExtensionsDirectory);
        _config.ConfigChanged += OnConfigChanged;
        _catalog = CreateBuiltInCuratedCatalog().ToImmutableArray();
        ReloadInstalled();
    }

    internal static List<ExtensionCatalogItem> CreateBuiltInCuratedCatalog() => new()
    {
        new ExtensionCatalogItem
        {
            Id = "argus-taskmgr",
            Kind = ExtensionKinds.NativeTool,
            Name = "Argus 现代任务管理器",
            Version = "0.7.0",
            Author = "Ray-lea",
            RepositoryUrl = "https://github.com/Ray-lea/Argus",
            License = "AGPL-3.0",
            SourceRepository = "Ray-lea/Argus",
            AssetPattern = "Argus_*_x64.exe",
            InstallFormat = "portable-exe",
            TargetExecutableName = "Argus.exe",
            ActivationMode = ExtensionActivationModes.Toggle,
            Description = "由 Ray-lea 开源的 Rust + GPUI 原生现代 Windows 任务管理器（AGPL-3.0）。启用后点击顶栏系统状态或桌面 CPU/GPU 卡片将自动启动 Argus，未安装或停用时自动回退系统任务管理器。",
            MinAppVersion = "2.4.14",
            Arch = "win-x64",
            Capabilities = new List<string> { ExtensionCapabilities.TaskManager },
            AssetName = "Argus_0.7.0_x64.exe",
            SizeBytes = 32_303_104
        },
        new ExtensionCatalogItem
        {
            Id = "velofiles-explorer",
            Kind = ExtensionKinds.NativeTool,
            Name = "VeloFiles 现代文件管理器",
            Version = "0.4.3",
            Author = "shixiaozhong",
            RepositoryUrl = "https://github.com/shixiaozhong/VeloFiles",
            License = "MIT",
            SourceRepository = "shixiaozhong/VeloFiles",
            AssetPattern = "VeloFiles-*-windows-x86_64.zip",
            InstallFormat = "portable-zip",
            TargetExecutableName = "VeloFiles.exe",
            ActivationMode = ExtensionActivationModes.FocusOrLaunch,
            ArgsTemplates = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [ExtensionActions.Open] = new() { "{path}" },
                [ExtensionActions.Reveal] = new() { "--select", "{path}" }
            },
            IconPath = "nsh/assets/assets/icon.png",
            Description = "由 shixiaozhong 开源的 Rust + NSH 原生现代 Windows 文件管理器（MIT），支持多标签、双栏、文件暂存架、Git 状态角标、空格快速预览（3D/PDF/代码）、虚拟压缩包与磁盘分析。启用后桌面文件夹、定位文件及文件资源管理器入口将优先路由至 VeloFiles，停用或卸载后自动回退系统资源管理器。",
            MinAppVersion = "2.5.0",
            Arch = "win-x64",
            Capabilities = new List<string> { ExtensionCapabilities.FileManager },
            AssetName = "VeloFiles-0.4.3-windows-x86_64.zip",
            SizeBytes = 38_508_996
        }
    };

    private void OnConfigChanged(TaoViewConfig _)
    {
        if (_disposed) return;
        ReloadInstalled();
    }

    public void ReloadInstalled()
    {
        var cfg = _config.Current.Extensions ?? new ExtensionsSettings();
        var enabledSet = new HashSet<string>(cfg.EnabledExtensionIds, StringComparer.OrdinalIgnoreCase);
        var list = new List<InstalledExtensionInfo>();

        ScanKindDirectory(Path.Combine(ExtensionsDirectory, "icon-packs"), ExtensionKinds.IconPack, cfg, enabledSet, list);
        ScanKindDirectory(Path.Combine(ExtensionsDirectory, "native-tools"), ExtensionKinds.NativeTool, cfg, enabledSet, list);

        _installed = list
            .OrderBy(e => e.Manifest.Kind, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Manifest.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToImmutableArray();
        ExtensionsChanged?.Invoke(_installed);
    }

    private static void ScanKindDirectory(
        string kindDir,
        string expectedKind,
        ExtensionsSettings cfg,
        HashSet<string> enabledSet,
        List<InstalledExtensionInfo> target)
    {
        if (!Directory.Exists(kindDir)) return;
        foreach (string dir in Directory.EnumerateDirectories(kindDir))
        {
            try
            {
                string extManifestPath = Path.Combine(dir, "extension.json");
                if (!File.Exists(extManifestPath)) continue;

                var manifest = JsonSerializer.Deserialize<ExtensionManifest>(File.ReadAllText(extManifestPath), JsonOptions);
                if (manifest is null || !IsValidExtensionId(manifest.Id)) continue;
                if (string.IsNullOrWhiteSpace(manifest.Kind)) manifest.Kind = expectedKind;
                if (!string.Equals(manifest.Kind, expectedKind, StringComparison.OrdinalIgnoreCase)) continue;

                string? resolvedEntry = null;
                if (string.Equals(manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryResolveContainedPath(dir, manifest.EntryPoint, out string entryFull) || !File.Exists(entryFull))
                        continue;
                    resolvedEntry = entryFull;
                }

                int iconCount = 0;
                if (string.Equals(manifest.Kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase))
                {
                    string packRel = string.IsNullOrWhiteSpace(manifest.IconPackManifestPath) ? "manifest.json" : manifest.IconPackManifestPath;
                    if (TryResolveContainedPath(dir, packRel, out string packPath) && File.Exists(packPath))
                    {
                        var pack = JsonSerializer.Deserialize<IconPackManifest>(File.ReadAllText(packPath), JsonOptions);
                        iconCount = pack?.Rules?.Count ?? 0;
                    }
                }

                bool isEnabled = string.Equals(manifest.Kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase)
                    ? cfg.IconPackEnabled && string.Equals(cfg.ActiveIconPackId, manifest.Id, StringComparison.OrdinalIgnoreCase)
                    : enabledSet.Contains(manifest.Id);

                target.Add(new InstalledExtensionInfo
                {
                    Manifest = manifest,
                    InstallDirectory = dir,
                    IsEnabled = isEnabled,
                    ResolvedEntryPointPath = resolvedEntry,
                    IconCount = iconCount,
                    DiskSizeBytes = ComputeDirectorySizeSafe(dir)
                });
            }
            catch { }
        }
    }

    public async Task<ImmutableArray<ExtensionCatalogItem>> RefreshCatalogAsync(CancellationToken ct = default)
    {
        if (_disposed) return _catalog;
        await _opGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.RefreshingCatalog, "正在通过 GitHub 加速通道获取扩展目录…", 0.0, UpdatedAtUtc: DateTimeOffset.UtcNow));

            string apiPath = $"/repos/{AppVersionInfo.DefaultRepository}/releases/tags/{ExtensionsReleaseTag}";
            var apiRes = await _gitHub.GetPublicApiJsonAsync(_config.Current.NotesSync, apiPath, ct).ConfigureAwait(false);
            var checksumsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var parsed = new List<ExtensionCatalogItem>();

            if (apiRes.Ok)
            {
                var (catalogAssetUrl, catalogApiPath, sumsAssetUrl, sumsApiPath) = ExtractCatalogAndChecksumUrls(apiRes.Body);
                string? catalogJson = null;
                if (!string.IsNullOrWhiteSpace(catalogAssetUrl))
                {
                    var catRes = await _gitHub.GetPublicTextAssetAsync(_config.Current.NotesSync, catalogAssetUrl, catalogApiPath, ct: ct).ConfigureAwait(false);
                    if (catRes.Ok) catalogJson = catRes.Body;
                }

                if (!string.IsNullOrWhiteSpace(sumsAssetUrl))
                {
                    var sumRes = await _gitHub.GetPublicTextAssetAsync(_config.Current.NotesSync, sumsAssetUrl, sumsApiPath, maxBytes: 512 * 1024, ct: ct).ConfigureAwait(false);
                    if (sumRes.Ok) checksumsMap = ParseSha256Sums(sumRes.Body);
                }

                parsed = ParseReleaseAndCatalog(apiRes.Body, catalogJson, checksumsMap);
            }

            foreach (var curated in CreateBuiltInCuratedCatalog())
            {
                if (!parsed.Any(p => p.Id.Equals(curated.Id, StringComparison.OrdinalIgnoreCase)))
                    parsed.Add(curated);
            }

            for (int i = 0; i < parsed.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(parsed[i].SourceRepository))
                {
                    var resolved = await ResolveUpstreamCatalogItemAsync(parsed[i], ct).ConfigureAwait(false);
                    if (resolved.Item is not null)
                        parsed[i] = resolved.Item;
                }
            }

            lock (_stateLock)
            {
                _releaseChecksums = checksumsMap;
                _catalog = parsed.ToImmutableArray();
            }

            CatalogChanged?.Invoke(_catalog);
            string routeLabel = string.IsNullOrWhiteSpace(apiRes.RouteDisplayName) ? "默认通道" : apiRes.RouteDisplayName;
            string statusMsg = apiRes.Ok
                ? $"已获取 {_catalog.Length} 个可用扩展 · {routeLabel}"
                : $"已加载 {_catalog.Length} 个内置/上游扩展（主仓库暂不可达：HTTP {(int)apiRes.StatusCode}）";
            PublishStatus(new ExtensionStatusSnapshot(
                apiRes.Ok ? ExtensionOperationState.Ready : ExtensionOperationState.Ready,
                statusMsg,
                1.0,
                RouteDisplayName: routeLabel,
                UpdatedAtUtc: DateTimeOffset.UtcNow));
            return _catalog;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Error, $"刷新扩展目录失败：{ex.Message}", 0.0, UpdatedAtUtc: DateTimeOffset.UtcNow));
            return _catalog;
        }
        finally
        {
            _opGate.Release();
        }
    }

    public async Task<ExtensionOperationResult> DownloadAndInstallAsync(
        string extensionId,
        bool enableAfterInstall = true,
        CancellationToken ct = default)
    {
        if (!IsValidExtensionId(extensionId))
            return new ExtensionOperationResult(false, "扩展 ID 格式无效");

        if (_catalog.IsDefaultOrEmpty || !_catalog.Any(c => c.Id.Equals(extensionId, StringComparison.OrdinalIgnoreCase)))
        {
            await RefreshCatalogAsync(ct).ConfigureAwait(false);
        }

        var item = _catalog.FirstOrDefault(c => c.Id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        if (item is null)
            return new ExtensionOperationResult(false, $"扩展目录中未找到 {extensionId}");

        if (string.IsNullOrWhiteSpace(item.SourceRepository) && string.IsNullOrWhiteSpace(item.DownloadUrl))
            return new ExtensionOperationResult(false, $"扩展目录中未找到 {extensionId} 的下载地址");

        if (!IsCompatibleWithCurrentApp(item.MinAppVersion, item.Arch, out string? compatErr))
            return new ExtensionOperationResult(false, compatErr ?? "当前版本不兼容该扩展");

        await _opGate.WaitAsync(ct).ConfigureAwait(false);
        string stageRoot = Path.Combine(ExtensionsDirectory, "_staging", $"{item.Id}-{Guid.NewGuid():N}");
        string dlPartPath = string.Empty;
        try
        {
            if (!string.IsNullOrWhiteSpace(item.SourceRepository) &&
                (string.IsNullOrWhiteSpace(item.DownloadUrl) || string.IsNullOrWhiteSpace(item.Sha256)))
            {
                PublishStatus(new ExtensionStatusSnapshot(
                    ExtensionOperationState.RefreshingCatalog,
                    $"正在从 {item.SourceRepository} 获取最新发布信息…",
                    0.0,
                    ActiveExtensionId: item.Id,
                    UpdatedAtUtc: DateTimeOffset.UtcNow));

                var resolved = await ResolveUpstreamCatalogItemAsync(item, ct).ConfigureAwait(false);
                if (resolved.Item is null || string.IsNullOrWhiteSpace(resolved.Item.DownloadUrl))
                {
                    string err = resolved.Error ?? $"未能从 {item.SourceRepository} 获取兼容的可执行文件资源";
                    PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Error, err, 0.0, item.Id, resolved.RouteDisplayName, DateTimeOffset.UtcNow));
                    return new ExtensionOperationResult(false, err);
                }
                item = resolved.Item;
                UpdateCatalogItemInCache(item);
            }

            if (string.IsNullOrWhiteSpace(item.DownloadUrl))
                return new ExtensionOperationResult(false, $"扩展 {item.Name} 缺少有效的下载地址");

            dlPartPath = Path.Combine(stageRoot, item.AssetName + ".part");
            Directory.CreateDirectory(stageRoot);
            PublishStatus(new ExtensionStatusSnapshot(
                ExtensionOperationState.Downloading,
                $"正在下载 {item.Name} v{item.Version}…",
                0.0,
                ActiveExtensionId: item.Id,
                UpdatedAtUtc: DateTimeOffset.UtcNow));

            var progress = new Progress<(long ReceivedBytes, long TotalBytes)>(p =>
            {
                double frac = p.TotalBytes > 0 ? Math.Clamp((double)p.ReceivedBytes / p.TotalBytes, 0.0, 0.92) : 0.1;
                PublishStatus(new ExtensionStatusSnapshot(
                    ExtensionOperationState.Downloading,
                    p.TotalBytes > 0
                        ? $"正在下载 {item.Name} ({frac * 100:0}% · {p.ReceivedBytes / (1024.0 * 1024.0):F1} MB)"
                        : $"正在下载 {item.Name} ({p.ReceivedBytes / (1024.0 * 1024.0):F1} MB)",
                    frac,
                    ActiveExtensionId: item.Id,
                    UpdatedAtUtc: DateTimeOffset.UtcNow));
            });

            var dl = await _gitHub.DownloadPublicAssetToFileAsync(
                _config.Current.NotesSync,
                item.DownloadUrl,
                item.ApiAssetPath,
                dlPartPath,
                item.SizeBytes,
                progress,
                ct).ConfigureAwait(false);

            if (!dl.Ok)
            {
                PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Error, dl.Error ?? "下载失败", 0.0, item.Id, dl.RouteDisplayName, DateTimeOffset.UtcNow));
                return new ExtensionOperationResult(false, dl.Error ?? "下载扩展包失败");
            }

            PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Verifying, $"正在校验 {item.Name} SHA-256 完整性…", 0.94, item.Id, dl.RouteDisplayName, DateTimeOffset.UtcNow));

            string? expectedHash = !string.IsNullOrWhiteSpace(item.Sha256) ? item.Sha256 : null;
            if (string.IsNullOrWhiteSpace(expectedHash))
            {
                lock (_stateLock)
                {
                    _releaseChecksums.TryGetValue(item.AssetName, out expectedHash);
                }
            }

            if (string.IsNullOrWhiteSpace(expectedHash))
            {
                PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Error, "缺少 SHA-256 校验摘要，已拒绝安装", 0.0, item.Id, dl.RouteDisplayName, DateTimeOffset.UtcNow));
                return new ExtensionOperationResult(false, "扩展包缺少 SHA-256 校验摘要，已拒绝安装");
            }

            string actualHash = await ComputeSha256HexAsync(dlPartPath, ct).ConfigureAwait(false);
            if (!string.Equals(actualHash, expectedHash.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Error, "SHA-256 校验不匹配，已删除损坏文件", 0.0, item.Id, dl.RouteDisplayName, DateTimeOffset.UtcNow));
                return new ExtensionOperationResult(false, "扩展包 SHA-256 校验失败，已删除损坏文件");
            }

            PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Installing, $"正在安装 {item.Name}…", 0.97, item.Id, dl.RouteDisplayName, DateTimeOffset.UtcNow));
            var installRes = (item.InstallFormat ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "portable-exe" => InstallFromPortableExeInternal(dlPartPath, item, enableAfterInstall),
                "portable-zip" => InstallFromPortableZipInternal(dlPartPath, item, enableAfterInstall),
                _ => InstallFromZipInternal(dlPartPath, enableAfterInstall)
            };
            PublishStatus(new ExtensionStatusSnapshot(
                installRes.Succeeded ? ExtensionOperationState.Ready : ExtensionOperationState.Error,
                installRes.Message,
                installRes.Succeeded ? 1.0 : 0.0,
                item.Id,
                dl.RouteDisplayName,
                DateTimeOffset.UtcNow));
            return installRes;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Error, $"安装失败：{ex.Message}", 0.0, item.Id, UpdatedAtUtc: DateTimeOffset.UtcNow));
            return new ExtensionOperationResult(false, $"下载安装失败：{ex.Message}");
        }
        finally
        {
            TryDeleteDirectorySafe(stageRoot);
            _opGate.Release();
        }
    }

    public Task<ExtensionOperationResult> InstallFromLocalPathAsync(string localPath, bool enableAfterInstall = true)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
            return Task.FromResult(new ExtensionOperationResult(false, "请选择有效的本地扩展文件（.zip / extension.json / manifest.json）"));

        _opGate.Wait();
        try
        {
            string ext = Path.GetExtension(localPath);
            ExtensionOperationResult res = ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
                ? InstallFromZipInternal(localPath, enableAfterInstall)
                : InstallFromManifestFileInternal(localPath, enableAfterInstall);

            PublishStatus(new ExtensionStatusSnapshot(
                res.Succeeded ? ExtensionOperationState.Ready : ExtensionOperationState.Error,
                res.Message,
                res.Succeeded ? 1.0 : 0.0,
                res.Extension?.Manifest.Id,
                "本地安装",
                DateTimeOffset.UtcNow));
            return Task.FromResult(res);
        }
        catch (Exception ex)
        {
            PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Error, $"本地安装失败：{ex.Message}", 0.0, UpdatedAtUtc: DateTimeOffset.UtcNow));
            return Task.FromResult(new ExtensionOperationResult(false, $"本地安装失败：{ex.Message}"));
        }
        finally
        {
            _opGate.Release();
        }
    }

    private ExtensionOperationResult InstallFromZipInternal(string zipPath, bool enableAfterInstall)
    {
        string extractDir = Path.Combine(ExtensionsDirectory, "_staging", "extract-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(extractDir);
            ExtractArchiveSafely(zipPath, extractDir);
            return CommitStagedDirectory(extractDir, enableAfterInstall);
        }
        finally
        {
            TryDeleteDirectorySafe(extractDir);
        }
    }

    private ExtensionOperationResult InstallFromPortableExeInternal(
        string downloadedExePath,
        ExtensionCatalogItem item,
        bool enableAfterInstall)
    {
        string exeName = string.IsNullOrWhiteSpace(item.TargetExecutableName)
            ? Path.GetFileName(item.AssetName)
            : Path.GetFileName(item.TargetExecutableName.Trim());
        if (string.IsNullOrWhiteSpace(exeName) ||
            exeName.Contains('\\') ||
            exeName.Contains('/') ||
            !exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return new ExtensionOperationResult(false, "扩展可执行文件名无效");
        }

        string stageDir = Path.Combine(ExtensionsDirectory, "_staging", "exe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stageDir);
            string destExePath = Path.Combine(stageDir, exeName);
            File.Copy(downloadedExePath, destExePath, overwrite: true);

            var manifest = new ExtensionManifest
            {
                SchemaVersion = 1,
                Id = item.Id,
                Kind = string.IsNullOrWhiteSpace(item.Kind) ? ExtensionKinds.NativeTool : item.Kind,
                Name = string.IsNullOrWhiteSpace(item.Name) ? item.Id : item.Name,
                Version = string.IsNullOrWhiteSpace(item.Version) ? "1.0.0" : item.Version,
                Author = item.Author ?? string.Empty,
                RepositoryUrl = item.RepositoryUrl ?? string.Empty,
                License = item.License ?? string.Empty,
                Description = item.Description ?? string.Empty,
                MinAppVersion = string.IsNullOrWhiteSpace(item.MinAppVersion) ? "2.4.14" : item.MinAppVersion,
                Arch = string.IsNullOrWhiteSpace(item.Arch) ? "win-x64" : item.Arch,
                Capabilities = item.Capabilities?.ToList() ?? new List<string>(),
                EntryPoint = exeName,
                ActivationMode = ExtensionActivationModes.Normalize(item.ActivationMode),
                ArgsTemplates = item.ArgsTemplates is { Count: > 0 }
                    ? new Dictionary<string, List<string>>(item.ArgsTemplates, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase),
                IconPath = item.IconPath,
                Permissions = item.Permissions?.ToList() ?? new List<string>()
            };

            File.WriteAllText(Path.Combine(stageDir, "extension.json"), JsonSerializer.Serialize(manifest, JsonOptions));
            return CommitStagedDirectory(stageDir, enableAfterInstall);
        }
        finally
        {
            TryDeleteDirectorySafe(stageDir);
        }
    }

    internal ExtensionOperationResult InstallFromPortableZipInternal(
        string downloadedZipPath,
        ExtensionCatalogItem item,
        bool enableAfterInstall)
    {
        string rawExe = (item.TargetExecutableName ?? string.Empty).Trim();
        string exeRelPath = rawExe.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(rawExe) ||
            Path.IsPathRooted(rawExe) ||
            rawExe.StartsWith('\\') ||
            rawExe.StartsWith('/') ||
            exeRelPath.Split('/').Any(seg => seg == "..") ||
            !exeRelPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return new ExtensionOperationResult(false, "扩展目标可执行文件路径无效");
        }

        string stageDir = Path.Combine(ExtensionsDirectory, "_staging", "pzip-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stageDir);
            ExtractArchiveSafely(downloadedZipPath, stageDir, maxEntries: 1024, maxTotalBytes: 256L * 1024 * 1024);

            string extJsonPath = Path.Combine(stageDir, "extension.json");
            if (!File.Exists(extJsonPath) &&
                (!TryResolveContainedPath(stageDir, exeRelPath, out string directExe) || !File.Exists(directExe)))
            {
                var topFiles = Directory.GetFiles(stageDir);
                var subDirs = Directory.GetDirectories(stageDir);
                if (topFiles.Length == 0 &&
                    subDirs.Length == 1 &&
                    TryResolveContainedPath(subDirs[0], exeRelPath, out string nestedExe) &&
                    File.Exists(nestedExe))
                {
                    string nested = subDirs[0];
                    foreach (string file in Directory.GetFiles(nested))
                        File.Move(file, Path.Combine(stageDir, Path.GetFileName(file)), overwrite: true);
                    foreach (string dir in Directory.GetDirectories(nested))
                        Directory.Move(dir, Path.Combine(stageDir, Path.GetFileName(dir)));
                    Directory.Delete(nested, recursive: true);
                }
            }

            if (!TryResolveContainedPath(stageDir, exeRelPath, out string resolvedExe) || !File.Exists(resolvedExe))
                return new ExtensionOperationResult(false, $"扩展包中未找到目标可执行文件：{exeRelPath}");

            if (!File.Exists(extJsonPath))
            {
                string? resolvedIconPath = !string.IsNullOrWhiteSpace(item.IconPath) &&
                                           TryResolveContainedPath(stageDir, item.IconPath, out string resolvedIcon) &&
                                           File.Exists(resolvedIcon)
                    ? item.IconPath
                    : null;

                var manifest = new ExtensionManifest
                {
                    SchemaVersion = 1,
                    Id = item.Id,
                    Kind = string.IsNullOrWhiteSpace(item.Kind) ? ExtensionKinds.NativeTool : item.Kind,
                    Name = string.IsNullOrWhiteSpace(item.Name) ? item.Id : item.Name,
                    Version = string.IsNullOrWhiteSpace(item.Version) ? "1.0.0" : item.Version,
                    Author = item.Author ?? string.Empty,
                    RepositoryUrl = item.RepositoryUrl ?? string.Empty,
                    License = item.License ?? string.Empty,
                    Description = item.Description ?? string.Empty,
                    MinAppVersion = string.IsNullOrWhiteSpace(item.MinAppVersion) ? "2.4.14" : item.MinAppVersion,
                    Arch = string.IsNullOrWhiteSpace(item.Arch) ? "win-x64" : item.Arch,
                    Capabilities = item.Capabilities?.ToList() ?? new List<string>(),
                    EntryPoint = exeRelPath,
                    ActivationMode = ExtensionActivationModes.Normalize(item.ActivationMode),
                    ArgsTemplates = item.ArgsTemplates is { Count: > 0 }
                        ? item.ArgsTemplates.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase),
                    IconPath = resolvedIconPath,
                    Permissions = item.Permissions?.ToList() ?? new List<string>()
                };

                File.WriteAllText(extJsonPath, JsonSerializer.Serialize(manifest, JsonOptions));
            }

            return CommitStagedDirectory(stageDir, enableAfterInstall);
        }
        finally
        {
            TryDeleteDirectorySafe(stageDir);
        }
    }

    private ExtensionOperationResult InstallFromManifestFileInternal(string manifestFilePath, bool enableAfterInstall)
    {
        string? srcDir = Path.GetDirectoryName(Path.GetFullPath(manifestFilePath));
        if (string.IsNullOrWhiteSpace(srcDir) || !Directory.Exists(srcDir))
            return new ExtensionOperationResult(false, "无效的扩展清单目录");

        string stageDir = Path.Combine(ExtensionsDirectory, "_staging", "local-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectoryRecursive(srcDir, stageDir);
            string extJsonPath = Path.Combine(stageDir, "extension.json");
            if (!File.Exists(extJsonPath))
            {
                string manPath = Path.Combine(stageDir, "manifest.json");
                if (!File.Exists(manPath))
                    return new ExtensionOperationResult(false, "所选目录缺少 extension.json 或 manifest.json");

                var pack = JsonSerializer.Deserialize<IconPackManifest>(File.ReadAllText(manPath), JsonOptions);
                if (pack is null || !IsValidExtensionId(pack.Id))
                    return new ExtensionOperationResult(false, "manifest.json 中缺少有效的扩展 id");

                var synth = new ExtensionManifest
                {
                    SchemaVersion = 1,
                    Id = pack.Id,
                    Kind = ExtensionKinds.IconPack,
                    Name = string.IsNullOrWhiteSpace(pack.Name) ? pack.Id : pack.Name,
                    Version = string.IsNullOrWhiteSpace(pack.Version) ? "1.0.0" : pack.Version,
                    Author = pack.Author ?? string.Empty,
                    Capabilities = new List<string> { ExtensionCapabilities.IconPack },
                    IconPackManifestPath = "manifest.json"
                };
                File.WriteAllText(extJsonPath, JsonSerializer.Serialize(synth, JsonOptions));
            }
            return CommitStagedDirectory(stageDir, enableAfterInstall);
        }
        finally
        {
            TryDeleteDirectorySafe(stageDir);
        }
    }

    private ExtensionOperationResult CommitStagedDirectory(string stagedDir, bool enableAfterInstall)
    {
        string extPath = Path.Combine(stagedDir, "extension.json");
        if (!File.Exists(extPath))
            return new ExtensionOperationResult(false, "扩展包根目录缺少 extension.json");

        var manifest = JsonSerializer.Deserialize<ExtensionManifest>(File.ReadAllText(extPath), JsonOptions);
        if (manifest is null || !IsValidExtensionId(manifest.Id))
            return new ExtensionOperationResult(false, "extension.json 中的扩展 ID 无效");

        if (string.IsNullOrWhiteSpace(manifest.Kind))
            manifest.Kind = ExtensionKinds.IconPack;

        if (!string.Equals(manifest.Kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase))
            return new ExtensionOperationResult(false, $"不支持的扩展类型：{manifest.Kind}");

        if (!IsCompatibleWithCurrentApp(manifest.MinAppVersion, manifest.Arch, out string? compatErr))
            return new ExtensionOperationResult(false, compatErr ?? "当前版本不兼容该扩展");

        if (string.Equals(manifest.Kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase))
        {
            string packRel = string.IsNullOrWhiteSpace(manifest.IconPackManifestPath) ? "manifest.json" : manifest.IconPackManifestPath;
            if (!TryResolveContainedPath(stagedDir, packRel, out string packPath) || !File.Exists(packPath))
                return new ExtensionOperationResult(false, "图标包缺少 manifest.json");
            var pack = JsonSerializer.Deserialize<IconPackManifest>(File.ReadAllText(packPath), JsonOptions);
            if (pack is null || pack.Rules is null || pack.Rules.Count == 0)
                return new ExtensionOperationResult(false, "图标包 manifest.json 未定义任何图标规则");
        }
        else if (string.Equals(manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase))
        {
            if (!TryResolveContainedPath(stagedDir, manifest.EntryPoint, out string entryFull) || !File.Exists(entryFull))
                return new ExtensionOperationResult(false, "原生扩展工具 entryPoint 无效或文件不存在");
        }

        string kindFolder = string.Equals(manifest.Kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase)
            ? "icon-packs"
            : "native-tools";
        string targetParent = Path.Combine(ExtensionsDirectory, kindFolder);
        Directory.CreateDirectory(targetParent);
        string targetDir = Path.Combine(targetParent, manifest.Id);
        string backupDir = Path.Combine(ExtensionsDirectory, "_staging", $"bak-{manifest.Id}-{Guid.NewGuid():N}");

        bool hadBackup = false;
        try
        {
            if (string.Equals(manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase) && _bridge is not null)
            {
                try { _bridge.RequestExtensionShutdownAsync(manifest.Id, 1200).GetAwaiter().GetResult(); } catch { }
            }
            if (Directory.Exists(targetDir))
            {
                Directory.Move(targetDir, backupDir);
                hadBackup = true;
            }
            Directory.Move(stagedDir, targetDir);
        }
        catch (Exception ex)
        {
            if (!Directory.Exists(targetDir) && hadBackup && Directory.Exists(backupDir))
            {
                try { Directory.Move(backupDir, targetDir); } catch { }
            }
            return new ExtensionOperationResult(false, $"写入扩展目录失败：{ex.Message}");
        }

        try
        {
            if (enableAfterInstall)
            {
                ApplyEnabledStateInConfig(manifest.Id, manifest.Kind, enabled: true);
            }
            else
            {
                ReloadInstalled();
            }
        }
        catch (Exception ex)
        {
            TryDeleteDirectorySafe(targetDir);
            if (hadBackup && Directory.Exists(backupDir))
            {
                try { Directory.Move(backupDir, targetDir); } catch { }
            }
            ReloadInstalled();
            return new ExtensionOperationResult(false, $"提交扩展配置失败，已恢复旧版本：{ex.Message}");
        }

        if (hadBackup)
        {
            TryDeleteDirectorySafe(backupDir);
        }

        var installed = _installed.FirstOrDefault(e => e.Manifest.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase));
        return new ExtensionOperationResult(true, $"已安装 {manifest.Name} v{manifest.Version}", installed);
    }

    public bool SetExtensionEnabled(string extensionId, bool enabled)
    {
        if (!IsValidExtensionId(extensionId)) return false;
        var ext = _installed.FirstOrDefault(e => e.Manifest.Id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        if (ext is null) return false;
        if (!enabled && string.Equals(ext.Manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase) && _bridge is not null)
        {
            try { _bridge.RequestExtensionShutdownAsync(ext.Manifest.Id, 1200).GetAwaiter().GetResult(); } catch { }
        }
        ApplyEnabledStateInConfig(ext.Manifest.Id, ext.Manifest.Kind, enabled);
        return true;
    }

    public bool UninstallExtension(string extensionId)
    {
        if (!IsValidExtensionId(extensionId)) return false;
        var ext = _installed.FirstOrDefault(e => e.Manifest.Id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        if (ext is null) return false;
        if (string.Equals(ext.Manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase) && _bridge is not null)
        {
            try { _bridge.RequestExtensionShutdownAsync(ext.Manifest.Id, 1200).GetAwaiter().GetResult(); } catch { }
        }

        if (!TryDeleteDirectoryVerified(ext.InstallDirectory, Path.Combine(ExtensionsDirectory, "_staging"), out string? delErr))
        {
            // Keep extension disabled so it cannot auto-start while files remain locked; allow retry
            _config.Update(cfg =>
            {
                cfg.Extensions ??= new ExtensionsSettings();
                if (string.Equals(cfg.Extensions.ActiveIconPackId, extensionId, StringComparison.OrdinalIgnoreCase))
                {
                    cfg.Extensions.IconPackEnabled = false;
                }
                cfg.Extensions.EnabledExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
            });
            ReloadInstalled();
            PublishStatus(new ExtensionStatusSnapshot(
                ExtensionOperationState.Error,
                $"未能完全删除扩展目录（可能被占用），已停用，请关闭占用后重试：{delErr}",
                ActiveExtensionId: extensionId));
            return false;
        }

        _config.Update(cfg =>
        {
            cfg.Extensions ??= new ExtensionsSettings();
            if (string.Equals(cfg.Extensions.ActiveIconPackId, extensionId, StringComparison.OrdinalIgnoreCase))
            {
                cfg.Extensions.ActiveIconPackId = string.Empty;
                cfg.Extensions.IconPackEnabled = false;
            }
            cfg.Extensions.EnabledExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        });

        ReloadInstalled();
        return true;
    }

    private void ApplyEnabledStateInConfig(string extensionId, string kind, bool enabled)
    {
        _config.Update(cfg =>
        {
            cfg.Extensions ??= new ExtensionsSettings();
            if (string.Equals(kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase))
            {
                if (enabled)
                {
                    cfg.Extensions.ActiveIconPackId = extensionId;
                    cfg.Extensions.IconPackEnabled = true;
                }
                else if (string.Equals(cfg.Extensions.ActiveIconPackId, extensionId, StringComparison.OrdinalIgnoreCase))
                {
                    cfg.Extensions.IconPackEnabled = false;
                }
            }
            else
            {
                cfg.Extensions.EnabledExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
                if (enabled)
                    cfg.Extensions.EnabledExtensionIds.Add(extensionId);
            }
        });
    }

    public InstalledExtensionInfo? ResolveEnabledToolByCapability(string capability)
    {
        if (string.IsNullOrWhiteSpace(capability)) return null;
        return _installed.FirstOrDefault(e =>
            e.IsEnabled &&
            string.Equals(e.Manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(e.ResolvedEntryPointPath) &&
            File.Exists(e.ResolvedEntryPointPath) &&
            e.Manifest.Capabilities.Any(c => c.Equals(capability, StringComparison.OrdinalIgnoreCase)));
    }

    public void SetWindowProxy(Func<string, string, bool>? windowProxy) => _windowProxy = windowProxy;
    public void SetBridgeHost(IExtensionBridgeService? bridge) => _bridge = bridge;

    public bool TryLaunchCapabilityTool(string capability, string? arguments = null)
    {
        var tool = ResolveEnabledToolByCapability(capability);
        return tool is not null && LaunchToolInternal(tool, ExtensionActions.Open, null, arguments);
    }

    public bool TryInvokeCapabilityAction(
        string capability,
        string action = ExtensionActions.Open,
        IReadOnlyDictionary<string, string>? variables = null)
    {
        var tool = ResolveEnabledToolByCapability(capability);
        if (tool is null) return false;

        string normAction = string.IsNullOrWhiteSpace(action) ? ExtensionActions.Open : action.Trim().ToLowerInvariant();
        if (!string.Equals(normAction, ExtensionActions.Open, StringComparison.OrdinalIgnoreCase))
        {
            bool hasExplicitTemplate = tool.Manifest.ArgsTemplates is { Count: > 0 } &&
                                       tool.Manifest.ArgsTemplates.ContainsKey(normAction);
            bool hasIpc = string.Equals(ExtensionActivationModes.Normalize(tool.Manifest.ActivationMode), ExtensionActivationModes.IpcCommand, StringComparison.Ordinal) &&
                          _bridge?.IsExtensionConnected(tool.Manifest.Id) == true;
            if (!hasExplicitTemplate && !hasIpc)
                return false;
        }

        return LaunchToolInternal(tool, normAction, variables, null);
    }

    public bool LaunchToolExtension(string extensionId, string? arguments = null)
    {
        var tool = _installed.FirstOrDefault(e =>
            e.Manifest.Id.Equals(extensionId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase));
        return tool is not null && LaunchToolInternal(tool, ExtensionActions.Open, null, arguments);
    }

    internal static List<string> ExpandArgTemplates(
        ExtensionManifest manifest,
        string action,
        IReadOnlyDictionary<string, string>? variables,
        string? legacyArgs)
    {
        var args = new List<string>();
        List<string>? template = null;
        if (manifest.ArgsTemplates is { Count: > 0 } &&
            manifest.ArgsTemplates.TryGetValue(action, out var matched) &&
            matched is { Count: > 0 })
        {
            template = matched;
        }
        else if (string.Equals(action, ExtensionActions.Open, StringComparison.OrdinalIgnoreCase) &&
                 manifest.DefaultArgs is { Count: > 0 })
        {
            template = manifest.DefaultArgs;
        }

        if (template is not null)
        {
            string pathVal = variables is not null && variables.TryGetValue("path", out var p) ? p : string.Empty;
            string dirVal = variables is not null && variables.TryGetValue("dir", out var d) ? d : string.Empty;
            string fileVal = variables is not null && variables.TryGetValue("file", out var f) ? f : string.Empty;

            foreach (string rawTok in template)
            {
                if (string.IsNullOrEmpty(rawTok)) continue;
                string expanded = rawTok
                    .Replace("{path}", pathVal, StringComparison.OrdinalIgnoreCase)
                    .Replace("{dir}", dirVal, StringComparison.OrdinalIgnoreCase)
                    .Replace("{file}", fileVal, StringComparison.OrdinalIgnoreCase)
                    .Replace("{action}", action, StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(expanded))
                    args.Add(expanded);
            }
            return args;
        }

        if (variables is not null && variables.TryGetValue("path", out var directPath) && !string.IsNullOrWhiteSpace(directPath))
            args.Add(directPath);
        if (!string.IsNullOrWhiteSpace(legacyArgs))
            args.Add(legacyArgs);
        return args;
    }

    private bool LaunchToolInternal(
        InstalledExtensionInfo tool,
        string action,
        IReadOnlyDictionary<string, string>? variables,
        string? legacyArgs)
    {
        if (string.IsNullOrWhiteSpace(tool.ResolvedEntryPointPath) || !File.Exists(tool.ResolvedEntryPointPath))
            return false;

        string mode = ExtensionActivationModes.Normalize(tool.Manifest.ActivationMode);
        if (mode == ExtensionActivationModes.IpcCommand &&
            _bridge?.TrySendIntent(tool.Manifest.Id, action, variables) == true)
        {
            return true;
        }

        bool hasExplicitArgs = (variables is { Count: > 0 }) || !string.IsNullOrWhiteSpace(legacyArgs);
        if (string.Equals(action, ExtensionActions.Open, StringComparison.OrdinalIgnoreCase) &&
            !hasExplicitArgs &&
            mode is ExtensionActivationModes.FocusOrLaunch or ExtensionActivationModes.Toggle &&
            _windowProxy?.Invoke(tool.ResolvedEntryPointPath, mode) == true)
        {
            return true;
        }

        var argTokens = ExpandArgTemplates(tool.Manifest, action, variables, legacyArgs);
        try
        {
            var psi = new ProcessStartInfo(tool.ResolvedEntryPointPath)
            {
                WorkingDirectory = tool.InstallDirectory,
                UseShellExecute = false
            };
            foreach (string tok in argTokens)
                psi.ArgumentList.Add(tok);

            if (_bridge is not null)
            {
                foreach (var kv in _bridge.BuildColdStartEnvironment(tool.Manifest.Id))
                    psi.Environment[kv.Key] = kv.Value;
            }

            Process.Start(psi);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 740)
        {
            // UAC elevation required: retry via ShellExecute (ArgumentList/Environment unsupported with ShellExecute=true)
            try
            {
                var shellPsi = new ProcessStartInfo(tool.ResolvedEntryPointPath)
                {
                    WorkingDirectory = tool.InstallDirectory,
                    UseShellExecute = true,
                    Arguments = string.Join(" ", argTokens.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))
                };
                Process.Start(shellPsi);
                return true;
            }
            catch
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    public void OpenExtensionsFolder()
    {
        try
        {
            Directory.CreateDirectory(ExtensionsDirectory);
            Process.Start(new ProcessStartInfo(ExtensionsDirectory) { UseShellExecute = true });
        }
        catch { }
    }

    // ==================== Pure Static Helpers (Unit-Tested) ====================

    internal static bool IsValidExtensionId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string s = id.Trim();
        if (s.Length < 2 || s.Length > 48) return false;
        foreach (char c in s)
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
            if (!ok) return false;
        }
        return s[0] != '-' && s[0] != '_';
    }

    internal static bool TryResolveContainedPath(string rootDir, string? relativePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(relativePath))
            return false;
        string rel = relativePath.Trim();
        if (Path.IsPathRooted(rel) || rel.StartsWith('\\') || rel.StartsWith('/'))
            return false;

        try
        {
            string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(fullRoot, rel));
            if (!candidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                return false;
            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void ExtractArchiveSafely(
        string zipPath,
        string destinationDir,
        int maxEntries = 512,
        long maxTotalBytes = 128L * 1024 * 1024)
    {
        Directory.CreateDirectory(destinationDir);
        string fullRoot = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > maxEntries)
            throw new InvalidOperationException($"Archive exceeds max entry limit ({maxEntries}).");

        long totalUncompressed = 0;
        foreach (var entry in archive.Entries)
        {
            string entryName = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(entryName)) continue;

            string destPath = Path.GetFullPath(Path.Combine(fullRoot, entryName));
            if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Blocked unsafe zip entry path: {entry.FullName}");

            if (entryName.EndsWith('/'))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            totalUncompressed += Math.Max(0, entry.Length);
            if (totalUncompressed > maxTotalBytes)
                throw new InvalidOperationException("Archive uncompressed size exceeds limit.");

            string? parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);

            using var src = entry.Open();
            using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            byte[] buf = new byte[65536];
            long copied = 0;
            int read;
            while ((read = src.Read(buf, 0, buf.Length)) > 0)
            {
                copied += read;
                if (copied > maxTotalBytes)
                    throw new InvalidOperationException("Archive entry exceeds limit.");
                dst.Write(buf, 0, read);
            }
        }

        // Unwrap single nested root directory if extension.json sits one level deep
        if (!File.Exists(Path.Combine(destinationDir, "extension.json")))
        {
            var subDirs = Directory.GetDirectories(destinationDir);
            var topFiles = Directory.GetFiles(destinationDir);
            if (topFiles.Length == 0 && subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "extension.json")))
            {
                string nested = subDirs[0];
                foreach (string file in Directory.GetFiles(nested))
                    File.Move(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
                foreach (string dir in Directory.GetDirectories(nested))
                    Directory.Move(dir, Path.Combine(destinationDir, Path.GetFileName(dir)));
                Directory.Delete(nested, recursive: true);
            }
        }
    }

    internal static (string? CatalogUrl, string? CatalogApiPath, string? ChecksumsUrl, string? ChecksumsApiPath) ExtractCatalogAndChecksumUrls(string releaseJson)
    {
        string? catUrl = null, catApi = null, sumUrl = null, sumApi = null;
        try
        {
            using var doc = JsonDocument.Parse(releaseJson);
            if (!doc.RootElement.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                return (null, null, null, null);

            foreach (var asset in assetsEl.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                string dl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;
                string apiUrl = asset.TryGetProperty("url", out var uEl) ? (uEl.GetString() ?? string.Empty) : string.Empty;
                string? apiPath = TryExtractGitHubApiPath(apiUrl);
                if (!GitHubNotesSyncService.IsTrustedPublicGitHubUrl(dl)) continue;

                if (name.Equals("extensions-catalog.json", StringComparison.OrdinalIgnoreCase))
                {
                    catUrl = dl;
                    catApi = apiPath;
                }
                else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    sumUrl = dl;
                    sumApi = apiPath;
                }
            }
        }
        catch { }
        return (catUrl, catApi, sumUrl, sumApi);
    }

    internal static List<ExtensionCatalogItem> ParseReleaseAndCatalog(
        string releaseJson,
        string? catalogJson,
        IReadOnlyDictionary<string, string>? checksums = null)
    {
        var assetByName = new Dictionary<string, (string DownloadUrl, string? ApiPath, long Size)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var relDoc = JsonDocument.Parse(releaseJson);
            if (relDoc.RootElement.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                    string dl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;
                    string apiUrl = asset.TryGetProperty("url", out var uEl) ? (uEl.GetString() ?? string.Empty) : string.Empty;
                    long sz = asset.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long v) ? v : 0;
                    if (!string.IsNullOrWhiteSpace(name) && GitHubNotesSyncService.IsTrustedPublicGitHubUrl(dl))
                    {
                        assetByName[name] = (dl, TryExtractGitHubApiPath(apiUrl), sz);
                    }
                }
            }
        }
        catch { }

        var items = new List<ExtensionCatalogItem>();
        if (!string.IsNullOrWhiteSpace(catalogJson))
        {
            try
            {
                var catDoc = JsonSerializer.Deserialize<ExtensionCatalogDocument>(catalogJson, JsonOptions);
                if (catDoc?.Extensions is not null)
                {
                    foreach (var ext in catDoc.Extensions)
                    {
                        if (!IsValidExtensionId(ext.Id) || string.IsNullOrWhiteSpace(ext.AssetName)) continue;
                        if (assetByName.TryGetValue(ext.AssetName, out var asset))
                        {
                            ext.DownloadUrl = asset.DownloadUrl;
                            ext.ApiAssetPath = asset.ApiPath;
                            if (ext.SizeBytes <= 0) ext.SizeBytes = asset.Size;
                        }
                        if (string.IsNullOrWhiteSpace(ext.Sha256) && checksums is not null && checksums.TryGetValue(ext.AssetName, out var sha))
                        {
                            ext.Sha256 = sha;
                        }
                        if (!string.IsNullOrWhiteSpace(ext.DownloadUrl))
                            items.Add(ext);
                    }
                }
            }
            catch { }
        }

        return items;
    }

    private async Task<(ExtensionCatalogItem? Item, string? RouteDisplayName, string? Error)> ResolveUpstreamCatalogItemAsync(
        ExtensionCatalogItem template,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(template.SourceRepository))
            return (template, null, null);

        string apiPath = $"/repos/{template.SourceRepository.Trim('/')}/releases/latest";
        var apiRes = await _gitHub.GetPublicApiJsonAsync(_config.Current.NotesSync, apiPath, ct).ConfigureAwait(false);
        if (!apiRes.Ok)
        {
            return (null, apiRes.RouteDisplayName, apiRes.Error ?? $"无法连接 {template.SourceRepository} (HTTP {(int)apiRes.StatusCode})");
        }

        var (_, _, sumsUrl, sumsApiPath) = ExtractCatalogAndChecksumUrls(apiRes.Body);
        Dictionary<string, string>? checksums = null;
        if (!string.IsNullOrWhiteSpace(sumsUrl))
        {
            var sumRes = await _gitHub.GetPublicTextAssetAsync(_config.Current.NotesSync, sumsUrl, sumsApiPath, maxBytes: 512 * 1024, ct: ct).ConfigureAwait(false);
            if (sumRes.Ok) checksums = ParseSha256Sums(sumRes.Body);
        }

        if (!TryParseUpstreamReleaseAsset(
                apiRes.Body,
                template.AssetPattern,
                checksums,
                out string version,
                out string assetName,
                out string downloadUrl,
                out string? assetApiPath,
                out long sizeBytes,
                out string sha256))
        {
            return (null, apiRes.RouteDisplayName, $"未在 {template.SourceRepository} 最新版本中找到匹配 {template.AssetPattern} 的资源");
        }

        var resolved = new ExtensionCatalogItem
        {
            Id = template.Id,
            Kind = template.Kind,
            Name = template.Name,
            Version = string.IsNullOrWhiteSpace(version) ? template.Version : version,
            Author = template.Author,
            RepositoryUrl = template.RepositoryUrl,
            License = template.License,
            SourceRepository = template.SourceRepository,
            AssetPattern = template.AssetPattern,
            InstallFormat = template.InstallFormat,
            TargetExecutableName = template.TargetExecutableName,
            ActivationMode = template.ActivationMode,
            ArgsTemplates = template.ArgsTemplates is { Count: > 0 }
                ? template.ArgsTemplates.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase),
            IconPath = template.IconPath,
            Permissions = template.Permissions?.ToList() ?? new List<string>(),
            Description = template.Description,
            MinAppVersion = template.MinAppVersion,
            Arch = template.Arch,
            Capabilities = template.Capabilities.ToList(),
            AssetName = assetName,
            SizeBytes = sizeBytes > 0 ? sizeBytes : template.SizeBytes,
            Sha256 = sha256,
            IconCount = template.IconCount,
            DownloadUrl = downloadUrl,
            ApiAssetPath = assetApiPath
        };
        return (resolved, apiRes.RouteDisplayName, null);
    }

    private void UpdateCatalogItemInCache(ExtensionCatalogItem updated)
    {
        lock (_stateLock)
        {
            var list = _catalog.ToList();
            int idx = list.FindIndex(c => c.Id.Equals(updated.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) list[idx] = updated;
            else list.Add(updated);
            _catalog = list.ToImmutableArray();
        }
        CatalogChanged?.Invoke(_catalog);
    }

    internal static bool TryParseUpstreamReleaseAsset(
        string releaseJson,
        string assetPattern,
        IReadOnlyDictionary<string, string>? checksums,
        out string version,
        out string assetName,
        out string downloadUrl,
        out string? apiAssetPath,
        out long sizeBytes,
        out string sha256)
    {
        version = string.Empty;
        assetName = string.Empty;
        downloadUrl = string.Empty;
        apiAssetPath = null;
        sizeBytes = 0;
        sha256 = string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(releaseJson);
            if (doc.RootElement.TryGetProperty("tag_name", out var tagEl))
            {
                version = (tagEl.GetString() ?? string.Empty).Trim().TrimStart('v', 'V');
            }
            if (!doc.RootElement.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var asset in assetsEl.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!WildcardMatchIgnoreCase(name, assetPattern)) continue;
                if (name.Contains("-setup", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith("setup.exe", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("arm64", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string dl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;
                if (!GitHubNotesSyncService.IsTrustedPublicGitHubUrl(dl)) continue;

                string apiUrl = asset.TryGetProperty("url", out var uEl) ? (uEl.GetString() ?? string.Empty) : string.Empty;
                long sz = asset.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long v) ? v : 0;

                assetName = name;
                downloadUrl = dl;
                apiAssetPath = TryExtractGitHubApiPath(apiUrl);
                sizeBytes = sz;
                if (checksums is not null && checksums.TryGetValue(name, out var sum))
                    sha256 = sum;
                return true;
            }
        }
        catch { }
        return false;
    }

    internal static bool WildcardMatchIgnoreCase(string text, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern == "*") return true;
        int ti = 0, pi = 0, starIdx = -1, matchIdx = 0;
        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || char.ToLowerInvariant(pattern[pi]) == char.ToLowerInvariant(text[ti])))
            {
                ti++;
                pi++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                starIdx = pi++;
                matchIdx = ti;
            }
            else if (starIdx != -1)
            {
                pi = starIdx + 1;
                ti = ++matchIdx;
            }
            else
            {
                return false;
            }
        }
        while (pi < pattern.Length && pattern[pi] == '*') pi++;
        return pi == pattern.Length;
    }

    private static Dictionary<string, string> ParseSha256Sums(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            int sep = line.IndexOfAny(new[] { ' ', '\t' });
            if (sep != 64) continue;
            string hash = line[..64];
            string file = Path.GetFileName(line[(sep + 1)..].Trim().TrimStart('*'));
            if (!string.IsNullOrWhiteSpace(file))
                map[file] = hash.ToLowerInvariant();
        }
        return map;
    }

    private static string? TryExtractGitHubApiPath(string? apiUrl)
    {
        if (string.IsNullOrWhiteSpace(apiUrl)) return null;
        if (Uri.TryCreate(apiUrl, UriKind.Absolute, out var uri) &&
            uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsolutePath;
        }
        return null;
    }

    private static bool IsCompatibleWithCurrentApp(string? minAppVersion, string? arch, out string? error)
    {
        error = null;
        if (!string.IsNullOrWhiteSpace(arch) &&
            !arch.Equals("any", StringComparison.OrdinalIgnoreCase) &&
            !arch.Equals("win-x64", StringComparison.OrdinalIgnoreCase))
        {
            error = $"架构不兼容（需要 {arch}）";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(minAppVersion) &&
            UpdateService.CompareSemVer(AppVersionInfo.CurrentVersion, minAppVersion) < 0)
        {
            error = $"需要 TaoView v{minAppVersion} 或更高版本（当前 v{AppVersionInfo.CurrentVersion}）";
            return false;
        }
        return true;
    }

    private static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static long ComputeDirectorySizeSafe(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Sum(f => new FileInfo(f).Length);
        }
        catch { return 0; }
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
        foreach (string sub in Directory.GetDirectories(srcDir))
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
    }

    private static bool TryDeleteDirectoryVerified(string? path, string stagingDir, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return true;
        string trashDir = Path.Combine(stagingDir, $".trash-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(stagingDir);
            // Atomic move fails immediately on Windows if any handle inside is locked,
            // preserving extension.json so the user can retry uninstall after closing the app.
            Directory.Move(path, trashDir);
            TryDeleteDirectorySafe(trashDir);
            return !Directory.Exists(path);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void TryDeleteDirectorySafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private void PublishStatus(ExtensionStatusSnapshot snap)
    {
        _status = snap;
        StatusChanged?.Invoke(snap);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _config.ConfigChanged -= OnConfigChanged;
        _opGate.Dispose();
    }
}
