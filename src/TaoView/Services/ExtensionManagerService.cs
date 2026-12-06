using System.Collections.Immutable;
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
    bool LaunchToolExtension(string extensionId, string? arguments = null);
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
        ReloadInstalled();
    }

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
            if (!apiRes.Ok)
            {
                string msg = apiRes.StatusCode == HttpStatusCode.NotFound
                    ? "发布仓库尚未创建扩展目录（extensions）"
                    : (apiRes.Error ?? $"获取扩展目录失败 (HTTP {(int)apiRes.StatusCode})");
                PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Error, msg, 0.0, RouteDisplayName: apiRes.RouteDisplayName, UpdatedAtUtc: DateTimeOffset.UtcNow));
                return _catalog;
            }

            var (catalogAssetUrl, catalogApiPath, sumsAssetUrl, sumsApiPath) = ExtractCatalogAndChecksumUrls(apiRes.Body);
            string? catalogJson = null;
            if (!string.IsNullOrWhiteSpace(catalogAssetUrl))
            {
                var catRes = await _gitHub.GetPublicTextAssetAsync(_config.Current.NotesSync, catalogAssetUrl, catalogApiPath, ct: ct).ConfigureAwait(false);
                if (catRes.Ok) catalogJson = catRes.Body;
            }

            var checksumsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(sumsAssetUrl))
            {
                var sumRes = await _gitHub.GetPublicTextAssetAsync(_config.Current.NotesSync, sumsAssetUrl, sumsApiPath, maxBytes: 512 * 1024, ct: ct).ConfigureAwait(false);
                if (sumRes.Ok) checksumsMap = ParseSha256Sums(sumRes.Body);
            }

            var parsed = ParseReleaseAndCatalog(apiRes.Body, catalogJson, checksumsMap);
            lock (_stateLock)
            {
                _releaseChecksums = checksumsMap;
                _catalog = parsed.ToImmutableArray();
            }

            CatalogChanged?.Invoke(_catalog);
            string routeLabel = string.IsNullOrWhiteSpace(apiRes.RouteDisplayName) ? "默认通道" : apiRes.RouteDisplayName;
            PublishStatus(new ExtensionStatusSnapshot(
                ExtensionOperationState.Ready,
                $"已获取 {_catalog.Length} 个可用扩展 · {routeLabel}",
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
        if (item is null || string.IsNullOrWhiteSpace(item.DownloadUrl))
            return new ExtensionOperationResult(false, $"扩展目录中未找到 {extensionId}");

        if (!IsCompatibleWithCurrentApp(item.MinAppVersion, item.Arch, out string? compatErr))
            return new ExtensionOperationResult(false, compatErr ?? "当前版本不兼容该扩展");

        await _opGate.WaitAsync(ct).ConfigureAwait(false);
        string stageRoot = Path.Combine(ExtensionsDirectory, "_staging", $"{item.Id}-{Guid.NewGuid():N}");
        string zipPartPath = Path.Combine(stageRoot, item.AssetName + ".part");
        try
        {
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
                zipPartPath,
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

            string actualHash = await ComputeSha256HexAsync(zipPartPath, ct).ConfigureAwait(false);
            if (!string.Equals(actualHash, expectedHash.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Error, "SHA-256 校验不匹配，已删除损坏文件", 0.0, item.Id, dl.RouteDisplayName, DateTimeOffset.UtcNow));
                return new ExtensionOperationResult(false, "扩展包 SHA-256 校验失败，已删除损坏文件");
            }

            PublishStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Installing, $"正在安装 {item.Name}…", 0.97, item.Id, dl.RouteDisplayName, DateTimeOffset.UtcNow));
            var installRes = InstallFromZipInternal(zipPartPath, enableAfterInstall);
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

        try
        {
            if (Directory.Exists(targetDir))
                Directory.Move(targetDir, backupDir);
            Directory.Move(stagedDir, targetDir);
            TryDeleteDirectorySafe(backupDir);
        }
        catch (Exception ex)
        {
            if (!Directory.Exists(targetDir) && Directory.Exists(backupDir))
            {
                try { Directory.Move(backupDir, targetDir); } catch { }
            }
            return new ExtensionOperationResult(false, $"写入扩展目录失败：{ex.Message}");
        }

        if (enableAfterInstall)
        {
            ApplyEnabledStateInConfig(manifest.Id, manifest.Kind, enabled: true);
        }
        else
        {
            ReloadInstalled();
        }

        var installed = _installed.FirstOrDefault(e => e.Manifest.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase));
        return new ExtensionOperationResult(true, $"已安装 {manifest.Name} v{manifest.Version}", installed);
    }

    public bool SetExtensionEnabled(string extensionId, bool enabled)
    {
        if (!IsValidExtensionId(extensionId)) return false;
        var ext = _installed.FirstOrDefault(e => e.Manifest.Id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        if (ext is null) return false;
        ApplyEnabledStateInConfig(ext.Manifest.Id, ext.Manifest.Kind, enabled);
        return true;
    }

    public bool UninstallExtension(string extensionId)
    {
        if (!IsValidExtensionId(extensionId)) return false;
        var ext = _installed.FirstOrDefault(e => e.Manifest.Id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        if (ext is null) return false;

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

        TryDeleteDirectorySafe(ext.InstallDirectory);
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

    public bool TryLaunchCapabilityTool(string capability, string? arguments = null)
    {
        var tool = ResolveEnabledToolByCapability(capability);
        return tool is not null && LaunchToolInternal(tool, arguments);
    }

    public bool LaunchToolExtension(string extensionId, string? arguments = null)
    {
        var tool = _installed.FirstOrDefault(e =>
            e.Manifest.Id.Equals(extensionId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase));
        return tool is not null && LaunchToolInternal(tool, arguments);
    }

    private static bool LaunchToolInternal(InstalledExtensionInfo tool, string? arguments)
    {
        if (string.IsNullOrWhiteSpace(tool.ResolvedEntryPointPath) || !File.Exists(tool.ResolvedEntryPointPath))
            return false;
        try
        {
            var psi = new ProcessStartInfo(tool.ResolvedEntryPointPath)
            {
                WorkingDirectory = tool.InstallDirectory,
                UseShellExecute = true
            };
            if (!string.IsNullOrWhiteSpace(arguments))
                psi.Arguments = arguments;
            else if (tool.Manifest.DefaultArgs.Count > 0)
                psi.Arguments = string.Join(" ", tool.Manifest.DefaultArgs);
            Process.Start(psi);
            return true;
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
