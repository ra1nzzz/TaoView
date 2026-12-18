using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public interface IIconPackService
{
    int Revision { get; }
    InstalledExtensionInfo? ActivePack { get; }
    bool IsIconPackEnabled { get; }
    string EffectiveIconStyle { get; }
    bool HasPackFallbackFrameOverride { get; }
    event Action? ActivePackChanged;

    IconPackResolvedIcon? ResolveIcon(IconPackLookupRequest request);
    ImageSource? TryGetStartMenuIcon();
    IReadOnlyList<ImageSource> GetPreviewIcons(string packId, int maxCount = 6);

    Task<ExtensionOperationResult> EnableOrDownloadDefaultPackAsync(string? packId = null, CancellationToken ct = default);
    void DisableIconPack();
}

public sealed class IconPackService : IIconPackService, IDisposable
{
    public const string DefaultIconPackId = "tao-obsidian";
    private const int MaxDecodedPngEntries = 256;
    private const long MaxDecodedPngBytes = 32L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IConfigService _config;
    private readonly IExtensionManagerService _extensions;
    private readonly IIconExtractor _iconExtractor;
    private readonly Action _refreshWindowsAndDesktop;
    private readonly ConcurrentDictionary<string, ImageSource> _imageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _imageCacheLock = new();
    private readonly object _compileLock = new();

    private volatile IconPackIndex _index = IconPackIndex.Empty;
    private string _lastStateKey = string.Empty;
    private int _revision;
    private string _effectiveIconStyle = IconRenderStyles.LiquidGlass;
    private bool _hasPackFallbackOverride;
    private long _cachedImageBytes;
    private bool _disposed;

    public int Revision => Volatile.Read(ref _revision);
    public InstalledExtensionInfo? ActivePack => _index.ActivePackInfo;
    public bool IsIconPackEnabled => _index.HasActivePack;
    public string EffectiveIconStyle => _effectiveIconStyle;
    public bool HasPackFallbackFrameOverride => _hasPackFallbackOverride;
    public event Action? ActivePackChanged;

    public IconPackService(
        IConfigService config,
        IExtensionManagerService extensions,
        IIconExtractor iconExtractor,
        Action? refreshWindowsAndDesktop = null)
    {
        _config = config;
        _extensions = extensions;
        _iconExtractor = iconExtractor;
        _refreshWindowsAndDesktop = refreshWindowsAndDesktop ?? (() => { });

        _extensions.ExtensionsChanged += OnExtensionsChanged;
        _config.ConfigChanged += OnConfigChanged;
        RecompileActivePack(notify: false);
    }

    private void OnExtensionsChanged(ImmutableArray<InstalledExtensionInfo> _)
    {
        if (!_disposed) RecompileActivePack(notify: true);
    }

    private void OnConfigChanged(TaoViewConfig _)
    {
        if (!_disposed) RecompileActivePack(notify: true);
    }

    private void RecompileActivePack(bool notify)
    {
        string iconStyle = IconRenderStyles.Normalize(_config.Current.General.IconStyle);
        IconCompositor.SetActiveStyle(iconStyle);

        var installed = _extensions.Installed;
        var cfg = _config.Current.Extensions ?? new ExtensionsSettings();
        InstalledExtensionInfo? active = cfg.IconPackEnabled && !string.IsNullOrWhiteSpace(cfg.ActiveIconPackId)
            ? installed.FirstOrDefault(e =>
                string.Equals(e.Manifest.Kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Manifest.Id, cfg.ActiveIconPackId, StringComparison.OrdinalIgnoreCase) &&
                e.IsEnabled)
            : null;

        string candidateKey = BuildStateKey(iconStyle, active, installed);

        lock (_compileLock)
        {
            if (string.Equals(candidateKey, _lastStateKey, StringComparison.Ordinal))
                return;
        }

        // Compile immutable index outside the publication lock
        IconPackIndex compiled = CompileIndex(active, installed, iconStyle, LoadFrozenPngNoLock);

        bool changed = false;
        lock (_compileLock)
        {
            if (string.Equals(candidateKey, _lastStateKey, StringComparison.Ordinal))
                return;

            lock (_imageCacheLock)
            {
                _imageCache.Clear();
                _cachedImageBytes = 0;
            }

            string? fallbackOverride = compiled.FallbackStyle;
            BitmapSource? customFrame = compiled.FallbackFrameImage;
            string effectiveStyle = fallbackOverride ?? iconStyle;

            IconCompositor.SetPackFallback(fallbackOverride, customFrame, compiled.FallbackFramePath);

            _lastStateKey = candidateKey;
            _index = compiled;
            _effectiveIconStyle = effectiveStyle;
            _hasPackFallbackOverride = customFrame is not null ||
                (!string.IsNullOrEmpty(fallbackOverride) && !string.Equals(fallbackOverride, iconStyle, StringComparison.Ordinal));
            Interlocked.Increment(ref _revision);
            changed = true;
        }

        if (changed && notify)
        {
            _iconExtractor.ClearCache();
            _refreshWindowsAndDesktop();
            ActivePackChanged?.Invoke();
        }
    }

    private static string BuildStateKey(
        string iconStyle,
        InstalledExtensionInfo? active,
        ImmutableArray<InstalledExtensionInfo> installed)
    {
        var sb = new StringBuilder(128);
        sb.Append(iconStyle).Append('|');
        if (active is null)
        {
            sb.Append("NONE");
        }
        else
        {
            sb.Append(active.Manifest.Id).Append('|')
              .Append(active.Manifest.Version).Append('|')
              .Append(active.InstallDirectory);
        }

        if (!installed.IsDefaultOrEmpty)
        {
            for (int i = 0; i < installed.Length; i++)
            {
                var ext = installed[i];
                if (!ext.IsEnabled ||
                    !string.Equals(ext.Manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(ext.Manifest.IconPath) ||
                    string.IsNullOrWhiteSpace(ext.ResolvedEntryPointPath))
                {
                    continue;
                }
                sb.Append(";T:").Append(ext.Manifest.Id).Append('=').Append(ext.ResolvedEntryPointPath);
            }
        }

        return sb.ToString();
    }

    internal static string? ResolvePackFallbackStyle(IconPackManifest manifest, string userIconStyle)
    {
        if (!string.IsNullOrWhiteSpace(manifest.FallbackStyle) &&
            !manifest.FallbackStyle.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return IconRenderStyles.Normalize(manifest.FallbackStyle);
        }

        if (!manifest.CompositeWithGlassTile)
        {
            if (manifest.Id.Contains("obsidian", StringComparison.OrdinalIgnoreCase) ||
                manifest.Id.Contains("dark", StringComparison.OrdinalIgnoreCase))
            {
                return IconRenderStyles.DarkObsidian;
            }

            if (string.Equals(userIconStyle, IconRenderStyles.NativeBare, StringComparison.Ordinal))
            {
                return IconRenderStyles.LiquidGlass;
            }

            return userIconStyle;
        }

        return null;
    }

    public IconPackResolvedIcon? ResolveIcon(IconPackLookupRequest request)
    {
        IconPackIndex index = _index;
        if (!index.TryResolveIconPath(request, out string? iconFullPath, out bool compositeWithGlassTile) ||
            string.IsNullOrEmpty(iconFullPath))
        {
            return null;
        }

        var img = LoadFrozenPngNoLock(iconFullPath);
        return img is null ? null : new IconPackResolvedIcon(img, compositeWithGlassTile);
    }

    public ImageSource? TryGetStartMenuIcon()
    {
        return ResolveIcon(new IconPackLookupRequest(Kind: PinnedItemKind.StartMenu))?.Image;
    }

    public IReadOnlyList<ImageSource> GetPreviewIcons(string packId, int maxCount = 6)
    {
        var ext = _extensions.Installed.FirstOrDefault(e =>
            string.Equals(e.Manifest.Kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Manifest.Id, packId, StringComparison.OrdinalIgnoreCase));
        if (ext is null) return Array.Empty<ImageSource>();

        try
        {
            string rel = string.IsNullOrWhiteSpace(ext.Manifest.IconPackManifestPath) ? "manifest.json" : ext.Manifest.IconPackManifestPath;
            if (!ExtensionManagerService.TryResolveContainedPath(ext.InstallDirectory, rel, out string manPath) || !File.Exists(manPath))
                return Array.Empty<ImageSource>();

            var pack = JsonSerializer.Deserialize<IconPackManifest>(File.ReadAllText(manPath), JsonOptions);
            if (pack is null) return Array.Empty<ImageSource>();

            var candidates = pack.PreviewIcons.Count > 0
                ? pack.PreviewIcons
                : pack.Rules.Select(r => r.IconFile).Take(maxCount).ToList();

            var result = new List<ImageSource>(Math.Min(maxCount, candidates.Count));
            foreach (string relIcon in candidates)
            {
                if (result.Count >= maxCount) break;
                if (ExtensionManagerService.TryResolveContainedPath(ext.InstallDirectory, relIcon, out string full) && File.Exists(full))
                {
                    var img = LoadFrozenPngNoLock(full);
                    if (img is not null) result.Add(img);
                }
            }
            return result;
        }
        catch
        {
            return Array.Empty<ImageSource>();
        }
    }

    public async Task<ExtensionOperationResult> EnableOrDownloadDefaultPackAsync(string? packId = null, CancellationToken ct = default)
    {
        string targetId = string.IsNullOrWhiteSpace(packId)
            ? (_config.Current.Extensions?.ActiveIconPackId is { Length: > 0 } cur ? cur : DefaultIconPackId)
            : packId.Trim();

        var existing = _extensions.Installed.FirstOrDefault(e =>
            string.Equals(e.Manifest.Kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Manifest.Id, targetId, StringComparison.OrdinalIgnoreCase));

        if (existing is null && string.IsNullOrWhiteSpace(packId))
        {
            existing = _extensions.Installed.FirstOrDefault(e =>
                string.Equals(e.Manifest.Kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase));
        }

        if (existing is not null)
        {
            _extensions.SetExtensionEnabled(existing.Manifest.Id, true);
            return new ExtensionOperationResult(true, $"已启用图标包 {existing.Manifest.Name}", existing);
        }

        return await _extensions.DownloadAndInstallAsync(targetId, enableAfterInstall: true, ct).ConfigureAwait(false);
    }

    public void DisableIconPack()
    {
        _config.Update(cfg =>
        {
            cfg.Extensions ??= new ExtensionsSettings();
            cfg.Extensions.IconPackEnabled = false;
        });
    }

    private ImageSource? LoadFrozenPngNoLock(string filePath)
    {
        if (_imageCache.TryGetValue(filePath, out var cached))
            return cached;

        try
        {
            if (!File.Exists(filePath)) return null;
            byte[] bytes = File.ReadAllBytes(filePath);
            using var ms = new MemoryStream(bytes, writable: false);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bi.DecodePixelWidth = 256;
            bi.StreamSource = ms;
            bi.EndInit();
            bi.Freeze();

            long estBytes = RenderedIconCache.EstimateBytes(bi);
            lock (_imageCacheLock)
            {
                if (_imageCache.TryGetValue(filePath, out var existing))
                    return existing;

                if (_imageCache.Count >= MaxDecodedPngEntries ||
                    _cachedImageBytes + estBytes > MaxDecodedPngBytes)
                {
                    _imageCache.Clear();
                    _cachedImageBytes = 0;
                }

                if (_imageCache.TryAdd(filePath, bi))
                {
                    _cachedImageBytes += estBytes;
                }
            }
            return bi;
        }
        catch
        {
            return null;
        }
    }

    private static IconPackIndex CompileIndex(
        InstalledExtensionInfo? active,
        ImmutableArray<InstalledExtensionInfo> installed,
        string userIconStyle,
        Func<string, ImageSource?> imageLoader)
    {
        var (toolsByPath, toolsByName) = IconPackIndex.BuildToolIndex(installed);
        if (active is null)
        {
            return new IconPackIndex
            {
                ToolIconByExePath = toolsByPath,
                ToolIconByExeName = toolsByName
            };
        }

        try
        {
            string rel = string.IsNullOrWhiteSpace(active.Manifest.IconPackManifestPath)
                ? "manifest.json"
                : active.Manifest.IconPackManifestPath;
            if (!ExtensionManagerService.TryResolveContainedPath(active.InstallDirectory, rel, out string manPath) ||
                !File.Exists(manPath))
            {
                return new IconPackIndex
                {
                    ToolIconByExePath = toolsByPath,
                    ToolIconByExeName = toolsByName
                };
            }

            var man = JsonSerializer.Deserialize<IconPackManifest>(File.ReadAllText(manPath), JsonOptions);
            if (man is null)
            {
                return new IconPackIndex
                {
                    ToolIconByExePath = toolsByPath,
                    ToolIconByExeName = toolsByName
                };
            }

            BitmapSource? fallbackFrameImage = null;
            string? fallbackFramePath = null;
            if (!string.IsNullOrWhiteSpace(man.FallbackFrameFile) &&
                ExtensionManagerService.TryResolveContainedPath(active.InstallDirectory, man.FallbackFrameFile, out string fullFramePath) &&
                File.Exists(fullFramePath))
            {
                fallbackFrameImage = imageLoader(fullFramePath) as BitmapSource;
                if (fallbackFrameImage is not null)
                    fallbackFramePath = fullFramePath;
            }

            string? fallbackStyle = ResolvePackFallbackStyle(man, userIconStyle);

            var byKind = new Dictionary<string, IconPackIndex.CompiledRule>(StringComparer.OrdinalIgnoreCase);
            var byUri = new Dictionary<string, IconPackIndex.CompiledRule>(StringComparer.OrdinalIgnoreCase);
            var byExe = new Dictionary<string, IconPackIndex.CompiledRule>(StringComparer.OrdinalIgnoreCase);
            var byExt = new Dictionary<string, IconPackIndex.CompiledRule>(StringComparer.OrdinalIgnoreCase);
            var byDisplayName = new Dictionary<string, IconPackIndex.CompiledRule>(StringComparer.OrdinalIgnoreCase);
            var byAumid = new List<(string Prefix, IconPackIndex.CompiledRule Rule)>();
            var existingIconPaths = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            int ruleOrder = 0;
            for (int i = 0; i < man.Rules.Count; i++)
            {
                var r = man.Rules[i];
                if (!existingIconPaths.TryGetValue(r.IconFile, out string? iconPath))
                {
                    if (ExtensionManagerService.TryResolveContainedPath(active.InstallDirectory, r.IconFile, out string resolved) &&
                        File.Exists(resolved))
                    {
                        iconPath = resolved;
                    }
                    existingIconPaths[r.IconFile] = iconPath;
                }

                if (iconPath is null) continue;

                var compiled = new IconPackIndex.CompiledRule
                {
                    IconFullPath = iconPath,
                    ExcludeStandalonePwa = r.ExcludeStandalonePwa,
                    RuleOrder = ruleOrder++
                };

                foreach (string k in r.Kinds) if (!string.IsNullOrWhiteSpace(k)) byKind.TryAdd(k.Trim(), compiled);
                foreach (string u in r.Uris) if (!string.IsNullOrWhiteSpace(u)) byUri.TryAdd(u.Trim(), compiled);
                foreach (string e in r.ExeNames) if (!string.IsNullOrWhiteSpace(e)) byExe.TryAdd(e.Trim(), compiled);
                foreach (string x in r.Extensions)
                {
                    if (string.IsNullOrWhiteSpace(x)) continue;
                    string trimmed = x.Trim();
                    string nx = trimmed.StartsWith('.') ? trimmed : "." + trimmed;
                    byExt.TryAdd(nx, compiled);
                }
                foreach (string d in r.DisplayNames) if (!string.IsNullOrWhiteSpace(d)) byDisplayName.TryAdd(d.Trim(), compiled);
                foreach (string a in r.AumidPrefixes) if (!string.IsNullOrWhiteSpace(a)) byAumid.Add((a.Trim(), compiled));
            }

            return new IconPackIndex
            {
                ActivePackInfo = active,
                CompositeWithGlassTile = man.CompositeWithGlassTile,
                FallbackStyle = fallbackStyle,
                FallbackFrameImage = fallbackFrameImage,
                FallbackFramePath = fallbackFramePath,
                ByKindEnum = IconPackIndex.BuildKindEnumTable(byKind),
                ByKind = byKind.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                ByUri = byUri.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                ByExe = byExe.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                ByExt = byExt.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                ByDisplayName = byDisplayName.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                ByAumidPrefix = IconPackIndex.AumidPrefixTrie.Build(byAumid),
                ToolIconByExePath = toolsByPath,
                ToolIconByExeName = toolsByName
            };
        }
        catch
        {
            return new IconPackIndex
            {
                ToolIconByExePath = toolsByPath,
                ToolIconByExeName = toolsByName
            };
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _extensions.ExtensionsChanged -= OnExtensionsChanged;
        _config.ConfigChanged -= OnConfigChanged;
        lock (_imageCacheLock)
        {
            _imageCache.Clear();
            _cachedImageBytes = 0;
        }
    }
}
