using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Extracts crisp icons from Windows SHIL_JUMBO (256px) or direct PE resources,
/// resolves .lnk shortcuts via COM IShellLinkW, extracts Windows 11 native Settings icon,
/// and caches final rendered frozen images in <see cref="RenderedIconCache"/> with
/// bounded byte/entry LRU and single-flight miss deduplication.
/// </summary>
public sealed partial class IconExtractor : IIconExtractor
{
    private const long FileStatFreshnessMs = 250;
    private const int MaxFileStatEntries = 512;

    private readonly record struct FileStatSnapshot(
        bool IsFile,
        bool IsDir,
        long FileLength,
        long RevisionHash,
        long CheckedTickMs);

    private readonly RenderedIconCache _renderedCache = new();
    private readonly object _auxLock = new();
    private readonly Dictionary<string, FileStatSnapshot> _fileStatCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _aumidNameCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _aumidIconMissCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ShortcutCacheEntry> _shortcutCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<ImageSource, StrongBox<double>> _fillRatioCache = new();

    private volatile Func<IconPackLookupRequest, IconPackResolvedIcon?>? _iconPackResolver;
    private int _packRevision;

    internal RenderedIconCache Cache => _renderedCache;

    public void SetIconPackResolver(Func<IconPackLookupRequest, IconPackResolvedIcon?>? resolver)
    {
        _iconPackResolver = resolver;
        Interlocked.Increment(ref _packRevision);
    }

    private ImageSource? TryResolveFromIconPack(IconPackLookupRequest request, int targetPx)
    {
        var resolver = _iconPackResolver;
        if (resolver is null) return null;
        try
        {
            var resolved = resolver(request);
            if (resolved is null) return null;
            if (resolved.CompositeWithGlassTile && resolved.Image is BitmapSource bs)
            {
                return IconCompositor.Composite(bs, targetPx, isDock: targetPx >= 112);
            }
            return resolved.Image;
        }
        catch
        {
            return null;
        }
    }

    public ImageSource? ExtractIcon(string filePath, int preferredSize = 96)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;

        int targetPx = Math.Clamp(preferredSize, 32, 256);
        bool isDock = targetPx >= 112;
        var stat = ProbeFileStat(filePath);

        var key = new RenderedIconKey(
            RenderedIconKind.File,
            filePath,
            stat.RevisionHash,
            targetPx,
            _packRevision,
            IconCompositor.StyleRevision,
            isDock);

        if (_renderedCache.TryGet(in key, out var cached))
            return cached;

        bool skipCacheForZeroBytePayload = stat.IsFile && stat.FileLength == 0 &&
            (filePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
             filePath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
             filePath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
             filePath.EndsWith(".ico", StringComparison.OrdinalIgnoreCase));

        return _renderedCache.GetOrAdd(
            in key,
            () => ExtractIconUncached(filePath, stat, targetPx, isDock),
            cacheResult: !skipCacheForZeroBytePayload);
    }

    private ImageSource? ExtractIconUncached(string lookupPath, FileStatSnapshot stat, int targetPx, bool isDock)
    {
        bool isFile = stat.IsFile;
        bool isDir = stat.IsDir;
        long fileLength = stat.FileLength;

        try
        {
            if (_iconPackResolver is not null)
            {
                string? targetExe = null;
                string? aumid = null;
                string? ext = isDir ? null : Path.GetExtension(lookupPath);
                string? displayName = isDir ? Path.GetFileName(lookupPath) : Path.GetFileNameWithoutExtension(lookupPath);
                bool isStandalone = false;

                if (isFile && string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    var shortcut = ResolveShortcutDetailed(lookupPath);
                    if (shortcut is not null)
                    {
                        targetExe = shortcut.Value.TargetPath;
                        aumid = shortcut.Value.AppUserModelId;
                        if (!string.IsNullOrWhiteSpace(shortcut.Value.Arguments) &&
                            (shortcut.Value.Arguments.Contains("--app-id=", StringComparison.OrdinalIgnoreCase) ||
                             shortcut.Value.Arguments.Contains("--app=", StringComparison.OrdinalIgnoreCase)))
                        {
                            isStandalone = true;
                        }
                        if (!string.IsNullOrWhiteSpace(targetExe))
                        {
                            if (Directory.Exists(targetExe))
                            {
                                isDir = true;
                                ext = null;
                            }
                            else
                            {
                                ext = Path.GetExtension(targetExe);
                            }
                        }
                    }
                }
                else if (!isDir && string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    targetExe = lookupPath;
                }

                var packImg = TryResolveFromIconPack(new IconPackLookupRequest(
                    Uri: lookupPath,
                    ExePath: targetExe,
                    AppUserModelId: aumid,
                    Extension: ext,
                    DisplayName: displayName,
                    IsDirectory: isDir,
                    IsStandaloneApp: isStandalone), targetPx);
                if (packImg is not null)
                    return packImg;
            }

            // Direct PE icon extraction for non-empty .exe binaries
            if (isFile && fileLength > 0 && lookupPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                int peReqPx = Math.Max(targetPx, 128);
                var peIcons = new nint[1];
                var peIds = new uint[1];
                uint extracted = IconExtractorInterop.PrivateExtractIconsW(lookupPath, 0, peReqPx, peReqPx, peIcons, peIds, 1, 0);
                if (extracted > 0 && peIcons[0] != 0)
                {
                    var peRaw = IconExtractorInterop.ConvertHIconToFrozenBitmapSource(peIcons[0], destroyAfter: true, targetPx: 0);
                    if (peRaw is not null)
                    {
                        return IconCompositor.Composite(peRaw, targetPx, isDock: isDock);
                    }
                }
            }

            var shfi = new IconExtractorInterop.SHFILEINFOW();
            uint flags = IconExtractorInterop.SHGFI_SYSICONINDEX;
            uint attrs = 0;

            if (!isFile && !isDir)
            {
                flags |= IconExtractorInterop.SHGFI_USEFILEATTRIBUTES;
                attrs = IconExtractorInterop.FILE_ATTRIBUTE_NORMAL;
            }
            else if (isDir)
            {
                attrs = IconExtractorInterop.FILE_ATTRIBUTE_DIRECTORY;
            }

            nint res = IconExtractorInterop.SHGetFileInfoW(lookupPath, attrs, ref shfi, (uint)Marshal.SizeOf<IconExtractorInterop.SHFILEINFOW>(), flags);
            if (res == 0) return null;

            int listType = targetPx >= 64 ? Win32Constants.SHIL_JUMBO : Win32Constants.SHIL_EXTRALARGE;
            var rawImg = IconExtractorInterop.ExtractFromSystemImageList(shfi.iIcon, listType, 0)
                         ?? IconExtractorInterop.ExtractFromSystemImageList(shfi.iIcon, Win32Constants.SHIL_EXTRALARGE, 0)
                         ?? IconExtractorInterop.ExtractFromSystemImageList(shfi.iIcon, Win32Constants.SHIL_LARGE, 0);

            return rawImg is BitmapSource rawBs
                ? IconCompositor.Composite(rawBs, targetPx, isDock: isDock)
                : rawImg;
        }
        catch
        {
            return null;
        }
    }

    public ImageSource? ExtractWindowsSettingsIcon()
    {
        var key = new RenderedIconKey(
            RenderedIconKind.WindowsSettings,
            "SYS_WIN11_SETTINGS",
            0,
            128,
            _packRevision,
            IconCompositor.StyleRevision,
            IsDock: true);

        if (_renderedCache.TryGet(in key, out var cached))
            return cached;

        return _renderedCache.GetOrAdd(in key, () =>
        {
            var packImg = TryResolveFromIconPack(new IconPackLookupRequest(
                Kind: PinnedItemKind.WindowsSettings,
                Uri: "ms-settings:"), 128);
            if (packImg is not null) return packImg;

            var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string[] candidates =
            {
                Path.Combine(windir, @"ImmersiveControlPanel\images\logo.scale-200.png"),
                Path.Combine(windir, @"ImmersiveControlPanel\images\logo.scale-150.png"),
                Path.Combine(windir, @"ImmersiveControlPanel\images\logo.scale-100.png"),
                Path.Combine(windir, @"ImmersiveControlPanel\SystemSettings.exe"),
                Path.Combine(windir, @"System32\control.exe")
            };

            foreach (string path in candidates)
            {
                if (!File.Exists(path)) continue;
                if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.DecodePixelWidth = 128;
                        bi.UriSource = new Uri(path, UriKind.Absolute);
                        bi.EndInit();
                        bi.Freeze();
                        return IconCompositor.Composite(bi, 128, isDock: true);
                    }
                    catch { }
                }
                else
                {
                    var img = ExtractIcon(path, 128);
                    if (img is not null) return img;
                }
            }
            return null;
        });
    }

    public ImageSource? ExtractShellFolderIcon(PinnedItemKind kind)
    {
        if (kind == PinnedItemKind.WindowsSettings)
            return ExtractWindowsSettingsIcon();

        // RecycleBin icon can switch dynamically between Empty/Full; pack lookup still benefits from rendered cache on non-RecycleBin kinds
        if (kind == PinnedItemKind.RecycleBin)
        {
            var packRb = TryResolveFromIconPack(new IconPackLookupRequest(Kind: kind), 128);
            if (packRb is not null) return packRb;
        }

        string id = kind.ToString();
        var key = new RenderedIconKey(
            RenderedIconKind.ShellKind,
            id,
            0,
            128,
            _packRevision,
            IconCompositor.StyleRevision,
            IsDock: true);

        if (_renderedCache.TryGet(in key, out var cached))
            return cached;

        return _renderedCache.GetOrAdd(in key, () =>
        {
            if (kind != PinnedItemKind.RecycleBin)
            {
                var packImg = TryResolveFromIconPack(new IconPackLookupRequest(Kind: kind), 128);
                if (packImg is not null) return packImg;
            }

            int csidl = kind switch
            {
                PinnedItemKind.ThisPC => 0x0011,
                PinnedItemKind.RecycleBin => 0x000A,
                PinnedItemKind.Folder => 0x0005,
                _ => -1
            };
            if (csidl < 0) return null;

            nint pidl = 0;
            try
            {
                if (IconExtractorInterop.SHGetSpecialFolderLocation(0, csidl, out pidl) != 0 || pidl == 0)
                    return null;

                var shfi = new IconExtractorInterop.SHFILEINFOW();
                nint res = IconExtractorInterop.SHGetFileInfoPidl(
                    pidl,
                    0,
                    ref shfi,
                    (uint)Marshal.SizeOf<IconExtractorInterop.SHFILEINFOW>(),
                    IconExtractorInterop.SHGFI_PIDL | IconExtractorInterop.SHGFI_SYSICONINDEX);
                if (res == 0) return null;

                var rawImg = IconExtractorInterop.ExtractFromSystemImageList(shfi.iIcon, Win32Constants.SHIL_JUMBO, 0)
                             ?? IconExtractorInterop.ExtractFromSystemImageList(shfi.iIcon, Win32Constants.SHIL_EXTRALARGE, 0);

                return rawImg is BitmapSource rawBs
                    ? IconCompositor.Composite(rawBs, 128, isDock: true)
                    : rawImg;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (pidl != 0) IconExtractorInterop.CoTaskMemFree(pidl);
            }
        });
    }

    public ImageSource? ExtractFromWindow(
        nint hwnd,
        string? fallbackExePath = null,
        string? appUserModelId = null,
        string? relaunchIconResource = null,
        bool isStandaloneApp = false)
    {
        if (_iconPackResolver is not null)
        {
            string packKeyId = !string.IsNullOrEmpty(appUserModelId)
                ? appUserModelId
                : (fallbackExePath ?? string.Empty);

            if (packKeyId.Length > 0)
            {
                var packKey = new RenderedIconKey(
                    RenderedIconKind.WindowPack,
                    packKeyId,
                    isStandaloneApp ? 1L : 0L,
                    128,
                    _packRevision,
                    IconCompositor.StyleRevision,
                    IsDock: true);

                if (_renderedCache.TryGet(in packKey, out var cachedPack))
                    return cachedPack;

                var packWinImg = TryResolveFromIconPack(new IconPackLookupRequest(
                    ExePath: fallbackExePath,
                    AppUserModelId: appUserModelId,
                    IsStandaloneApp: isStandaloneApp), 128);
                if (packWinImg is not null)
                {
                    _renderedCache.Put(in packKey, packWinImg);
                    return packWinImg;
                }
            }
        }

        if (isStandaloneApp)
        {
            if (!string.IsNullOrWhiteSpace(relaunchIconResource))
            {
                var resIcon = ExtractIconFromResource(relaunchIconResource, 128);
                if (resIcon is not null) return resIcon;
            }

            if (!string.IsNullOrWhiteSpace(appUserModelId))
            {
                var aumidIcon = ExtractAppUserModelIcon(appUserModelId, 128);
                if (aumidIcon is not null) return aumidIcon;
            }

            var liveIcon = ExtractLiveWindowHIcon(hwnd, appUserModelId);
            if (liveIcon is not null) return liveIcon;
        }

        if (!string.IsNullOrWhiteSpace(fallbackExePath))
        {
            var exeIcon = ExtractIcon(fallbackExePath, 128);
            if (exeIcon is not null) return exeIcon;
        }

        return ExtractLiveWindowHIcon(hwnd, appUserModelId);
    }

    public void InvalidateShellFolderIcon(PinnedItemKind kind)
    {
        _renderedCache.RemoveByKindAndIdentity(RenderedIconKind.ShellKind, kind.ToString());
        if (kind == PinnedItemKind.WindowsSettings)
        {
            _renderedCache.RemoveByKindAndIdentity(RenderedIconKind.WindowsSettings, "SYS_WIN11_SETTINGS");
        }
    }

    public void ClearCache()
    {
        Interlocked.Increment(ref _packRevision);
        _renderedCache.Clear();
        lock (_auxLock)
        {
            _fileStatCache.Clear();
            _aumidNameCache.Clear();
            _aumidIconMissCache.Clear();
            _shortcutCache.Clear();
        }
    }

    private FileStatSnapshot ProbeFileStat(string path)
    {
        long now = Environment.TickCount64;
        lock (_auxLock)
        {
            if (_fileStatCache.TryGetValue(path, out var cached) &&
                (now - cached.CheckedTickMs) <= FileStatFreshnessMs)
            {
                return cached;
            }
        }

        FileStatSnapshot fresh;
        if (IconExtractorInterop.GetFileAttributesExW(path, 0, out var data))
        {
            bool isDir = (data.dwFileAttributes & IconExtractorInterop.FILE_ATTRIBUTE_DIRECTORY) != 0;
            bool isFile = !isDir;
            long len = isFile ? data.FileSize : -1L;
            long rev = isFile
                ? unchecked((data.LastWriteTimeFileTime * 397L) ^ len)
                : unchecked(data.LastWriteTimeFileTime ^ -1L);
            fresh = new FileStatSnapshot(isFile, isDir, len, rev, now);
        }
        else
        {
            fresh = new FileStatSnapshot(false, false, -1L, 0L, now);
        }

        lock (_auxLock)
        {
            if (_fileStatCache.Count >= MaxFileStatEntries)
                _fileStatCache.Clear();
            _fileStatCache[path] = fresh;
        }
        return fresh;
    }
}
