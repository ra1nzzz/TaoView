using System.Collections.Concurrent;
using System.IO;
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

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed class CompiledRule
    {
        public required string IconFullPath { get; init; }
        public required bool ExcludeStandalonePwa { get; init; }
    }

    private sealed class CompiledPack
    {
        public required InstalledExtensionInfo Info { get; init; }
        public required bool CompositeWithGlassTile { get; init; }
        public string? FallbackStyle { get; init; }
        public BitmapSource? FallbackFrameImage { get; init; }
        public string? FallbackFramePath { get; init; }
        public required Dictionary<string, CompiledRule> ByKind { get; init; }
        public required Dictionary<string, CompiledRule> ByUri { get; init; }
        public required Dictionary<string, CompiledRule> ByExe { get; init; }
        public required Dictionary<string, CompiledRule> ByExt { get; init; }
        public required Dictionary<string, CompiledRule> ByDisplayName { get; init; }
        public required List<(string Prefix, CompiledRule Rule)> ByAumidPrefix { get; init; }
    }

    private readonly IConfigService _config;
    private readonly IExtensionManagerService _extensions;
    private readonly IIconExtractor _iconExtractor;
    private readonly Action _refreshWindowsAndDesktop;
    private readonly ConcurrentDictionary<string, ImageSource> _imageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _compileLock = new();

    private CompiledPack? _compiled;
    private string _lastStateKey = string.Empty;
    private int _revision;
    private string _effectiveIconStyle = IconRenderStyles.LiquidGlass;
    private bool _hasPackFallbackOverride;
    private bool _disposed;

    public int Revision => _revision;
    public InstalledExtensionInfo? ActivePack => _compiled?.Info;
    public bool IsIconPackEnabled => _compiled is not null;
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

    private void OnExtensionsChanged(System.Collections.Immutable.ImmutableArray<InstalledExtensionInfo> _)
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

        var cfg = _config.Current.Extensions ?? new ExtensionsSettings();
        InstalledExtensionInfo? active = cfg.IconPackEnabled && !string.IsNullOrWhiteSpace(cfg.ActiveIconPackId)
            ? _extensions.Installed.FirstOrDefault(e =>
                string.Equals(e.Manifest.Kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Manifest.Id, cfg.ActiveIconPackId, StringComparison.OrdinalIgnoreCase) &&
                e.IsEnabled)
            : null;

        string candidateKey = active is null
            ? $"{iconStyle}|NONE"
            : $"{iconStyle}|{active.Manifest.Id}|{active.Manifest.Version}|{active.InstallDirectory}";

        bool changed;
        lock (_compileLock)
        {
            if (string.Equals(candidateKey, _lastStateKey, StringComparison.Ordinal))
                return;

            _imageCache.Clear();
            CompiledPack? compiled = active is null ? null : CompilePack(active, iconStyle, LoadFrozenPngNoLock);
            string? fallbackOverride = compiled?.FallbackStyle;
            BitmapSource? customFrame = compiled?.FallbackFrameImage;
            string effectiveStyle = fallbackOverride ?? iconStyle;

            IconCompositor.SetPackFallback(fallbackOverride, customFrame, compiled?.FallbackFramePath);

            _lastStateKey = candidateKey;
            _compiled = compiled;
            _effectiveIconStyle = effectiveStyle;
            _hasPackFallbackOverride = customFrame is not null ||
                (!string.IsNullOrEmpty(fallbackOverride) && !string.Equals(fallbackOverride, iconStyle, StringComparison.Ordinal));
            _revision++;
            changed = true;
        }

        if (changed && notify)
        {
            _iconExtractor.ClearCache();
            _refreshWindowsAndDesktop();
            ActivePackChanged?.Invoke();
        }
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
        CompiledPack? pack;
        lock (_compileLock)
        {
            pack = _compiled;
        }
        if (pack is null)
            return TryResolveToolExtensionIcon(request);

        CompiledRule? matched = null;

        // 1. Dynamic RecycleBin empty vs full probe
        if (request.Kind == PinnedItemKind.RecycleBin)
        {
            var rb = DiskCleaner.QueryRecycleBin();
            string rbKey = rb.Available && rb.ItemCount == 0 ? "RecycleBinEmpty" : "RecycleBinFull";
            if (!pack.ByKind.TryGetValue(rbKey, out matched))
                pack.ByKind.TryGetValue("RecycleBin", out matched);
        }

        // 2. Explicit Kind match
        if (matched is null && request.Kind.HasValue)
        {
            pack.ByKind.TryGetValue(request.Kind.Value.ToString(), out matched);
        }

        // 3. URI match (ms-settings:, shell:MyComputerFolder, etc.)
        if (matched is null && !string.IsNullOrWhiteSpace(request.Uri))
        {
            string trimmedUri = request.Uri.Trim();
            if (trimmedUri.Equals("shell:RecycleBinFolder", StringComparison.OrdinalIgnoreCase))
            {
                var rb = DiskCleaner.QueryRecycleBin();
                string rbKey = rb.Available && rb.ItemCount == 0 ? "RecycleBinEmpty" : "RecycleBinFull";
                pack.ByKind.TryGetValue(rbKey, out matched);
            }
            if (matched is null)
                pack.ByUri.TryGetValue(trimmedUri, out matched);
        }

        // 4. AUMID prefix match
        if (matched is null && !string.IsNullOrWhiteSpace(request.AppUserModelId))
        {
            string aumid = request.AppUserModelId.Trim();
            foreach (var (prefix, rule) in pack.ByAumidPrefix)
            {
                if (aumid.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    (!rule.ExcludeStandalonePwa || !request.IsStandaloneApp))
                {
                    matched = rule;
                    break;
                }
            }
        }

        // 5. Exe file name match (respecting ExcludeStandalonePwa so Edge/Chrome PWAs keep own icon!)
        if (matched is null && !string.IsNullOrWhiteSpace(request.ExePath))
        {
            string exeName = Path.GetFileName(request.ExePath.Trim());
            if (!string.IsNullOrWhiteSpace(exeName) &&
                pack.ByExe.TryGetValue(exeName, out var exeRule) &&
                (!exeRule.ExcludeStandalonePwa || !request.IsStandaloneApp))
            {
                matched = exeRule;
            }
        }

        // 6. Display name match (only for directories, apps, shortcuts, or shell URIs — never match a data file like "设置.pdf")
        if (matched is null && !string.IsNullOrWhiteSpace(request.DisplayName) && !request.IsStandaloneApp)
        {
            bool eligibleForDisplayMatch = request.IsDirectory ||
                string.IsNullOrWhiteSpace(request.Extension) ||
                request.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                request.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                request.Extension.Equals(".url", StringComparison.OrdinalIgnoreCase);
            if (eligibleForDisplayMatch)
            {
                pack.ByDisplayName.TryGetValue(request.DisplayName.Trim(), out matched);
            }
        }

        // 7. Directory or special Desktop/User folders
        if (matched is null && request.IsDirectory)
        {
            if (!string.IsNullOrWhiteSpace(request.Uri))
            {
                string normDir = request.Uri.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string downloadsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads").TrimEnd(Path.DirectorySeparatorChar);
                string docsDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments).TrimEnd(Path.DirectorySeparatorChar);
                if (string.Equals(normDir, downloadsDir, StringComparison.OrdinalIgnoreCase))
                    pack.ByKind.TryGetValue("DownloadsFolder", out matched);
                else if (string.Equals(normDir, docsDir, StringComparison.OrdinalIgnoreCase))
                    pack.ByKind.TryGetValue("DocumentsFolder", out matched);
            }
            if (matched is null) pack.ByKind.TryGetValue("Directory", out matched);
            if (matched is null) pack.ByKind.TryGetValue("Folder", out matched);
        }

        // 8. File extension match
        if (matched is null && !request.IsDirectory && !string.IsNullOrWhiteSpace(request.Extension))
        {
            string ext = request.Extension.Trim();
            if (!ext.StartsWith('.')) ext = "." + ext;
            pack.ByExt.TryGetValue(ext, out matched);
        }

        if (matched is null)
            return TryResolveToolExtensionIcon(request);

        var img = LoadFrozenPngNoLock(matched.IconFullPath);
        return img is null ? null : new IconPackResolvedIcon(img, pack.CompositeWithGlassTile);
    }

    private IconPackResolvedIcon? TryResolveToolExtensionIcon(IconPackLookupRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ExePath)) return null;
        string reqExePath = request.ExePath.Trim();
        string reqExeName = Path.GetFileName(reqExePath);

        foreach (var ext in _extensions.Installed)
        {
            if (!ext.IsEnabled ||
                !string.Equals(ext.Manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(ext.Manifest.IconPath) ||
                string.IsNullOrWhiteSpace(ext.ResolvedEntryPointPath))
            {
                continue;
            }

            string toolExeName = Path.GetFileName(ext.ResolvedEntryPointPath);
            if (!string.Equals(reqExePath, ext.ResolvedEntryPointPath, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(reqExeName, toolExeName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ExtensionManagerService.TryResolveContainedPath(ext.InstallDirectory, ext.Manifest.IconPath, out string fullIconPath) &&
                File.Exists(fullIconPath))
            {
                var img = LoadFrozenPngNoLock(fullIconPath);
                if (img is not null)
                    return new IconPackResolvedIcon(img, CompositeWithGlassTile: true);
            }
        }
        return null;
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
            _imageCache[filePath] = bi;
            return bi;
        }
        catch
        {
            return null;
        }
    }

    private static CompiledPack? CompilePack(
        InstalledExtensionInfo info,
        string userIconStyle,
        Func<string, ImageSource?> imageLoader)
    {
        try
        {
            string rel = string.IsNullOrWhiteSpace(info.Manifest.IconPackManifestPath) ? "manifest.json" : info.Manifest.IconPackManifestPath;
            if (!ExtensionManagerService.TryResolveContainedPath(info.InstallDirectory, rel, out string manPath) || !File.Exists(manPath))
                return null;

            var man = JsonSerializer.Deserialize<IconPackManifest>(File.ReadAllText(manPath), JsonOptions);
            if (man is null) return null;

            BitmapSource? fallbackFrameImage = null;
            string? fallbackFramePath = null;
            if (!string.IsNullOrWhiteSpace(man.FallbackFrameFile) &&
                ExtensionManagerService.TryResolveContainedPath(info.InstallDirectory, man.FallbackFrameFile, out string fullFramePath) &&
                File.Exists(fullFramePath))
            {
                fallbackFrameImage = imageLoader(fullFramePath) as BitmapSource;
                if (fallbackFrameImage is not null)
                    fallbackFramePath = fullFramePath;
            }

            string? fallbackStyle = ResolvePackFallbackStyle(man, userIconStyle);

            var byKind = new Dictionary<string, CompiledRule>(StringComparer.OrdinalIgnoreCase);
            var byUri = new Dictionary<string, CompiledRule>(StringComparer.OrdinalIgnoreCase);
            var byExe = new Dictionary<string, CompiledRule>(StringComparer.OrdinalIgnoreCase);
            var byExt = new Dictionary<string, CompiledRule>(StringComparer.OrdinalIgnoreCase);
            var byDisplayName = new Dictionary<string, CompiledRule>(StringComparer.OrdinalIgnoreCase);
            var byAumid = new List<(string Prefix, CompiledRule Rule)>();

            foreach (var r in man.Rules)
            {
                if (!ExtensionManagerService.TryResolveContainedPath(info.InstallDirectory, r.IconFile, out string iconPath) ||
                    !File.Exists(iconPath))
                    continue;

                var compiled = new CompiledRule
                {
                    IconFullPath = iconPath,
                    ExcludeStandalonePwa = r.ExcludeStandalonePwa
                };

                foreach (string k in r.Kinds) if (!string.IsNullOrWhiteSpace(k)) byKind.TryAdd(k.Trim(), compiled);
                foreach (string u in r.Uris) if (!string.IsNullOrWhiteSpace(u)) byUri.TryAdd(u.Trim(), compiled);
                foreach (string e in r.ExeNames) if (!string.IsNullOrWhiteSpace(e)) byExe.TryAdd(e.Trim(), compiled);
                foreach (string x in r.Extensions)
                {
                    if (string.IsNullOrWhiteSpace(x)) continue;
                    string nx = x.Trim().StartsWith('.') ? x.Trim() : "." + x.Trim();
                    byExt.TryAdd(nx, compiled);
                }
                foreach (string d in r.DisplayNames) if (!string.IsNullOrWhiteSpace(d)) byDisplayName.TryAdd(d.Trim(), compiled);
                foreach (string a in r.AumidPrefixes) if (!string.IsNullOrWhiteSpace(a)) byAumid.Add((a.Trim(), compiled));
            }

            return new CompiledPack
            {
                Info = info,
                CompositeWithGlassTile = man.CompositeWithGlassTile,
                FallbackStyle = fallbackStyle,
                FallbackFrameImage = fallbackFrameImage,
                FallbackFramePath = fallbackFramePath,
                ByKind = byKind,
                ByUri = byUri,
                ByExe = byExe,
                ByExt = byExt,
                ByDisplayName = byDisplayName,
                ByAumidPrefix = byAumid
            };
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _extensions.ExtensionsChanged -= OnExtensionsChanged;
        _config.ConfigChanged -= OnConfigChanged;
        _imageCache.Clear();
    }
}
