using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Extracts crisp icons from Windows SHIL_JUMBO (256px) downscaled cleanly to target size,
/// resolves .lnk shortcuts via COM IShellLinkW, extracts Windows 11 native Settings icon,
/// and computes opaque-bounding-box fillRatio (&lt; 0.72 -&gt; optical glass backplate in Dock).
/// </summary>
public sealed class IconExtractor : IIconExtractor
{
    private const int MaxCacheEntries = 256;
    private const uint SHGFI_SYSICONINDEX = 0x000004000;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    private const uint SHGFI_PIDL = 0x000000008;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const int ILD_TRANSPARENT = 0x00000001;
    private const int ILD_IMAGE = 0x00000020;

    private const int WM_GETICON = 0x007F;
    private static readonly nint ICON_BIG = 1;
    private static readonly nint ICON_SMALL2 = 2;
    private const int GCLP_HICON = -14;
    private const uint SIGDN_NORMALDISPLAY = 0x00000000;
    private const uint SIIGBF_RESIZETOFIT = 0x00000000;
    private const uint SIIGBF_BIGGERSIZEOK = 0x00000001;
    private const uint SIIGBF_ICONONLY = 0x00000004;
    private const uint DIB_RGB_COLORS = 0;

    private static readonly Guid IID_IImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");
    private static readonly Guid IID_IShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    private readonly object _cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, ImageSource Image)>> _cacheMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, ImageSource Image)> _lruList = new();
    private readonly Dictionary<string, string?> _aumidNameCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _aumidIconMissCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<ImageSource, StrongBox<double>> _fillRatioCache = new();
    private Func<IconPackLookupRequest, IconPackResolvedIcon?>? _iconPackResolver;

    public void SetIconPackResolver(Func<IconPackLookupRequest, IconPackResolvedIcon?>? resolver)
    {
        _iconPackResolver = resolver;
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFOW
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [ComImport]
    [Guid("46EB5926-582E-4017-9FDF-E8998DAA0950")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        int Add(nint hbmImage, nint hbmMask, ref int pi);
        int ReplaceIcon(int i, nint hicon, ref int pi);
        int SetOverlayImage(int iImage, int iOverlay);
        int Replace(int i, nint hbmImage, nint hbmMask);
        int AddMasked(nint hbmImage, int crMask, ref int pi);
        int Draw(nint pimldp);
        int Remove(int i);
        int GetIcon(int i, int flags, out nint picon);
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, nint pfd, uint fFlags);
        void GetIDList(out nint ppidl);
        void SetIDList(nint pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(nint hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref SHFILEINFOW psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW")]
    private static extern nint SHGetFileInfoPidl(nint pidl, uint dwFileAttributes, ref SHFILEINFOW psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", EntryPoint = "#727")]
    private static extern int SHGetImageList(int iImageList, ref Guid riid, out IImageList ppv);

    [DllImport("shell32.dll")]
    private static extern int SHGetSpecialFolderLocation(nint hwndOwner, int nFolder, out nint ppidl);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(nint pv);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeoutW(nint hWnd, int msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public nint bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out nint ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, uint flags, out nint phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        nint pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIconsW(
        string szFileName,
        int nIconIndex,
        int cxIcon,
        int cyIcon,
        nint[] phicon,
        uint[] piconid,
        uint nIcons,
        uint flags);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetObjectW(nint hgdiobj, int cbBuffer, out BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        nint hdc,
        nint hbm,
        uint start,
        uint cLines,
        [Out] byte[] lpvBits,
        ref BITMAPINFO lpbmi,
        uint usage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    private static extern nint GetClassLongPtrW(nint hWnd, int nIndex);

    public ImageSource? ExtractIcon(string filePath, int preferredSize = 96)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;

        int targetPx = Math.Clamp(preferredSize, 32, 256);
        string lookupPath = filePath;
        bool isFile = File.Exists(lookupPath);
        bool isDir = !isFile && Directory.Exists(lookupPath);
        long fileLength = -1;
        string cacheKey = $"{targetPx}|{filePath}";

        if (isFile)
        {
            try
            {
                var fi = new FileInfo(lookupPath);
                fileLength = fi.Length;
                cacheKey = $"{targetPx}|{filePath}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            }
            catch
            {
                fileLength = -1;
            }
        }

        if (TryGetCache(cacheKey, out var cached)) return cached;

        try
        {
            // Icon pack override (resolves .lnk targets/AUMID/folder/extension before native shell extraction)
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
                {
                    PutCache(cacheKey, packImg);
                    return packImg;
                }
            }

            // Bypass stale Explorer SHIL_JUMBO cache for non-empty .exe installers/binaries via direct PE icon extraction
            if (isFile && fileLength > 0 && lookupPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                int peReqPx = Math.Max(targetPx, 128);
                var peIcons = new nint[1];
                var peIds = new uint[1];
                uint extracted = PrivateExtractIconsW(lookupPath, 0, peReqPx, peReqPx, peIcons, peIds, 1, 0);
                if (extracted > 0 && peIcons[0] != 0)
                {
                    var peRaw = ConvertHIconToFrozenBitmapSource(peIcons[0], destroyAfter: true, targetPx: 0);
                    if (peRaw is not null)
                    {
                        ImageSource peImg = IconCompositor.Composite(peRaw, targetPx, isDock: targetPx >= 112);
                        PutCache(cacheKey, peImg);
                        return peImg;
                    }
                }
            }

            var shfi = new SHFILEINFOW();
            uint flags = SHGFI_SYSICONINDEX;
            uint attrs = 0;

            if (!isFile && !isDir)
            {
                flags |= SHGFI_USEFILEATTRIBUTES;
                attrs = FILE_ATTRIBUTE_NORMAL;
            }
            else if (isDir)
            {
                attrs = FILE_ATTRIBUTE_DIRECTORY;
            }

            nint res = SHGetFileInfoW(lookupPath, attrs, ref shfi, (uint)Marshal.SizeOf<SHFILEINFOW>(), flags);
            if (res == 0) return null;

            int listType = targetPx >= 64 ? Win32Constants.SHIL_JUMBO : Win32Constants.SHIL_EXTRALARGE;
            var rawImg = ExtractFromSystemImageList(shfi.iIcon, listType, 0)
                         ?? ExtractFromSystemImageList(shfi.iIcon, Win32Constants.SHIL_EXTRALARGE, 0)
                         ?? ExtractFromSystemImageList(shfi.iIcon, Win32Constants.SHIL_LARGE, 0);

            ImageSource? img = rawImg is BitmapSource rawBs
                ? IconCompositor.Composite(rawBs, targetPx, isDock: targetPx >= 112)
                : rawImg;

            bool skipCacheForZeroBytePayload = isFile && fileLength == 0 &&
                (lookupPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                 lookupPath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
                 lookupPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
                 lookupPath.EndsWith(".ico", StringComparison.OrdinalIgnoreCase));

            if (img is not null && !skipCacheForZeroBytePayload)
            {
                PutCache(cacheKey, img);
            }
            return img;
        }
        catch
        {
            return null;
        }
    }

    public ImageSource? ExtractWindowsSettingsIcon()
    {
        const string key = "SYS_WIN11_SETTINGS";
        var packImg = TryResolveFromIconPack(new IconPackLookupRequest(
            Kind: PinnedItemKind.WindowsSettings,
            Uri: "ms-settings:"), 128);
        if (packImg is not null) return packImg;
        if (TryGetCache(key, out var cached)) return cached;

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
                    var composited = IconCompositor.Composite(bi, 128, isDock: true);
                    PutCache(key, composited);
                    return composited;
                }
                catch { }
            }
            else
            {
                var img = ExtractIcon(path, 128);
                if (img is not null)
                {
                    PutCache(key, img);
                    return img;
                }
            }
        }
        return null;
    }

    public ImageSource? ExtractShellFolderIcon(PinnedItemKind kind)
    {
        if (kind == PinnedItemKind.WindowsSettings)
            return ExtractWindowsSettingsIcon();

        var packImg = TryResolveFromIconPack(new IconPackLookupRequest(Kind: kind), 128);
        if (packImg is not null) return packImg;

        string key = "SHELL_KIND|" + kind;
        if (TryGetCache(key, out var cached)) return cached;

        int csidl = kind switch
        {
            PinnedItemKind.ThisPC => 0x0011,       // CSIDL_DRIVES
            PinnedItemKind.RecycleBin => 0x000A,   // CSIDL_BITBUCKET
            PinnedItemKind.Folder => 0x0005,       // CSIDL_PERSONAL
            _ => -1
        };

        if (csidl < 0) return null;

        nint pidl = 0;
        try
        {
            if (SHGetSpecialFolderLocation(0, csidl, out pidl) != 0 || pidl == 0) return null;

            var shfi = new SHFILEINFOW();
            nint res = SHGetFileInfoPidl(pidl, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFOW>(), SHGFI_PIDL | SHGFI_SYSICONINDEX);
            if (res == 0) return null;

            var rawImg = ExtractFromSystemImageList(shfi.iIcon, Win32Constants.SHIL_JUMBO, 0)
                         ?? ExtractFromSystemImageList(shfi.iIcon, Win32Constants.SHIL_EXTRALARGE, 0);

            ImageSource? img = rawImg is BitmapSource rawBs
                ? IconCompositor.Composite(rawBs, 128, isDock: true)
                : rawImg;

            if (img is not null) PutCache(key, img);
            return img;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pidl != 0) CoTaskMemFree(pidl);
        }
    }

    public ImageSource? ExtractFromWindow(
        nint hwnd,
        string? fallbackExePath = null,
        string? appUserModelId = null,
        string? relaunchIconResource = null,
        bool isStandaloneApp = false)
    {
        // For standalone apps (Win11 MSIX Edge PWAs like Muse, classic --app-id= PWAs, UWP apps):
        // NEVER let fallbackExePath (e.g. msedge.exe) shadow the app's own dedicated icon!
        var packWinImg = TryResolveFromIconPack(new IconPackLookupRequest(
            ExePath: fallbackExePath,
            AppUserModelId: appUserModelId,
            IsStandaloneApp: isStandaloneApp), 128);
        if (packWinImg is not null) return packWinImg;

        if (isStandaloneApp)
        {
            // 1. Explicit RelaunchIconResource (classic --app-id= / msedge_proxy.exe PWAs)
            if (!string.IsNullOrWhiteSpace(relaunchIconResource))
            {
                var resIcon = ExtractIconFromResource(relaunchIconResource, 128);
                if (resIcon is not null) return resIcon;
            }

            // 2. shell:AppsFolder\<AUMID> via IShellItemImageFactory (Win11 MSIX Edge PWAs -> crisp 256px BGRA PNG!)
            if (!string.IsNullOrWhiteSpace(appUserModelId))
            {
                var aumidIcon = ExtractAppUserModelIcon(appUserModelId, 128);
                if (aumidIcon is not null) return aumidIcon;
            }

            // 3. Window's own live WM_GETICON(ICON_BIG / ICON_SMALL2) before falling back to parent browser exe
            var liveIcon = ExtractLiveWindowHIcon(hwnd, appUserModelId);
            if (liveIcon is not null) return liveIcon;
        }

        // Standard Win32 app: high-res SHIL_JUMBO from executable first, then live WM_GETICON fallback
        if (!string.IsNullOrWhiteSpace(fallbackExePath))
        {
            var exeIcon = ExtractIcon(fallbackExePath, 128);
            if (exeIcon is not null) return exeIcon;
        }

        return ExtractLiveWindowHIcon(hwnd, appUserModelId);
    }

    public ImageSource? ExtractAppUserModelIcon(string appUserModelId, int preferredSize = 128)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId)) return null;

        string aumid = appUserModelId.Trim();
        int targetPx = Math.Clamp(preferredSize, 32, 256);
        var packAumidImg = TryResolveFromIconPack(new IconPackLookupRequest(AppUserModelId: aumid), targetPx);
        if (packAumidImg is not null) return packAumidImg;

        string cacheKey = $"AUMID|{targetPx}|{aumid}";
        if (TryGetCache(cacheKey, out var cached)) return cached;

        lock (_cacheLock)
        {
            if (_aumidIconMissCache.Contains(cacheKey)) return null;
        }

        IShellItem? shellItem = null;
        nint hBitmap = 0;
        try
        {
            Guid iid = IID_IShellItem;
            int hr = SHCreateItemFromParsingName($"shell:AppsFolder\\{aumid}", 0, ref iid, out shellItem);
            if (hr != 0 || shellItem is null)
            {
                RecordAumidMiss(cacheKey);
                return null;
            }

            //Opportunistically cache display name on the same COM item (zero extra COM roundtrip!)
            CacheDisplayNameFromShellItem(aumid, shellItem);

            if (shellItem is not IShellItemImageFactory factory)
            {
                RecordAumidMiss(cacheKey);
                return null;
            }

            var reqSize = new SIZE { cx = 256, cy = 256 };
            hr = factory.GetImage(reqSize, SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK, out hBitmap);
            if (hr != 0 || hBitmap == 0)
            {
                hr = factory.GetImage(reqSize, SIIGBF_RESIZETOFIT | SIIGBF_BIGGERSIZEOK, out hBitmap);
            }

            if (hr != 0 || hBitmap == 0)
            {
                RecordAumidMiss(cacheKey);
                return null;
            }

            var rawBgra = ConvertHBitmapToFrozenBgraBitmapSource(hBitmap);
            if (rawBgra is null)
            {
                RecordAumidMiss(cacheKey);
                return null;
            }

            ImageSource composited = IconCompositor.Composite(rawBgra, targetPx, isDock: targetPx >= 112);
            PutCache(cacheKey, composited);
            return composited;
        }
        catch
        {
            RecordAumidMiss(cacheKey);
            return null;
        }
        finally
        {
            if (hBitmap != 0) DeleteObject(hBitmap);
            if (shellItem is not null)
            {
                try { Marshal.ReleaseComObject(shellItem); } catch { }
            }
        }
    }

    public string? GetAppUserModelDisplayName(string appUserModelId)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId)) return null;
        string aumid = appUserModelId.Trim();

        lock (_cacheLock)
        {
            if (_aumidNameCache.TryGetValue(aumid, out var cachedName))
                return cachedName;
        }

        IShellItem? shellItem = null;
        try
        {
            Guid iid = IID_IShellItem;
            int hr = SHCreateItemFromParsingName($"shell:AppsFolder\\{aumid}", 0, ref iid, out shellItem);
            if (hr == 0 && shellItem is not null)
            {
                return CacheDisplayNameFromShellItem(aumid, shellItem);
            }
        }
        catch { }
        finally
        {
            if (shellItem is not null)
            {
                try { Marshal.ReleaseComObject(shellItem); } catch { }
            }
        }

        lock (_cacheLock)
        {
            if (_aumidNameCache.Count > 256) _aumidNameCache.Clear();
            _aumidNameCache[aumid] = null;
        }
        return null;
    }

    public ImageSource? ExtractIconFromResource(string iconResource, int preferredSize = 128)
    {
        if (string.IsNullOrWhiteSpace(iconResource)) return null;

        int targetPx = Math.Clamp(preferredSize, 32, 256);
        string cacheKey = $"RES|{targetPx}|{iconResource.Trim()}";
        if (TryGetCache(cacheKey, out var cached)) return cached;

        if (!TryParseIconResourceSpec(iconResource, out string filePath, out int iconIndex))
            return null;
        if (!File.Exists(filePath)) return null;

        try
        {
            BitmapSource? raw = null;
            string ext = Path.GetExtension(filePath);

            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.DecodePixelWidth = Math.Max(targetPx, 128);
                bi.UriSource = new Uri(filePath, UriKind.Absolute);
                bi.EndInit();
                bi.Freeze();
                raw = bi;
            }
            else if (ext.Equals(".ico", StringComparison.OrdinalIgnoreCase) && iconIndex == 0)
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var decoder = new IconBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var bestFrame = decoder.Frames
                    .OrderByDescending(f => f.PixelWidth)
                    .ThenByDescending(f => f.Format.BitsPerPixel)
                    .FirstOrDefault();
                if (bestFrame is not null)
                {
                    if (bestFrame.CanFreeze) bestFrame.Freeze();
                    raw = bestFrame;
                }
            }

            if (raw is null)
            {
                var icons = new nint[1];
                var ids = new uint[1];
                uint extracted = PrivateExtractIconsW(filePath, iconIndex, 256, 256, icons, ids, 1, 0);
                if (extracted > 0 && icons[0] != 0)
                {
                    raw = ConvertHIconToFrozenBitmapSource(icons[0], destroyAfter: true, targetPx: 0);
                }
            }

            if (raw is null) return null;

            ImageSource composited = IconCompositor.Composite(raw, targetPx, isDock: targetPx >= 112);
            PutCache(cacheKey, composited);
            return composited;
        }
        catch
        {
            return null;
        }
    }

    internal static bool TryParseIconResourceSpec(string rawSpec, out string filePath, out int iconIndex)
    {
        filePath = string.Empty;
        iconIndex = 0;
        if (string.IsNullOrWhiteSpace(rawSpec)) return false;

        string s = rawSpec.Trim();
        int lastComma = s.LastIndexOf(',');
        if (lastComma > 0)
        {
            string idxPart = s[(lastComma + 1)..].Trim();
            if (int.TryParse(idxPart, out int parsedIdx))
            {
                iconIndex = parsedIdx;
                s = s[..lastComma].Trim();
            }
        }

        s = s.Trim('"').Trim();
        if (s.StartsWith('@')) s = s[1..].Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(s)) return false;
        filePath = Environment.ExpandEnvironmentVariables(s);
        return !string.IsNullOrWhiteSpace(filePath);
    }

    private ImageSource? ExtractLiveWindowHIcon(nint hwnd, string? appUserModelId)
    {
        if (hwnd == 0) return null;
        try
        {
            nint hIcon = 0;
            SendMessageTimeoutW(hwnd, WM_GETICON, ICON_BIG, 0, 0x0002, 120, out hIcon);
            if (hIcon == 0)
            {
                SendMessageTimeoutW(hwnd, WM_GETICON, ICON_SMALL2, 0, 0x0002, 120, out hIcon);
            }
            if (hIcon == 0)
            {
                hIcon = GetClassLongPtrW(hwnd, GCLP_HICON);
            }

            if (hIcon != 0)
            {
                string key = string.IsNullOrEmpty(appUserModelId)
                    ? $"HICON|{hIcon}"
                    : $"HICON|{appUserModelId}|{hIcon}";
                if (TryGetCache(key, out var cached)) return cached;
                var raw = ConvertHIconToFrozenBitmapSource(hIcon, destroyAfter: false, targetPx: 0);
                ImageSource? img = raw is not null ? IconCompositor.Composite(raw, 128, isDock: true) : null;
                if (img is not null) PutCache(key, img);
                return img;
            }
        }
        catch
        {
            // Ignore unresponsive windows
        }
        return null;
    }

    private string? CacheDisplayNameFromShellItem(string aumid, IShellItem shellItem)
    {
        nint namePtr = 0;
        try
        {
            if (shellItem.GetDisplayName(SIGDN_NORMALDISPLAY, out namePtr) == 0 && namePtr != 0)
            {
                string? name = Marshal.PtrToStringUni(namePtr)?.Trim();
                if (!string.IsNullOrEmpty(name))
                {
                    lock (_cacheLock)
                    {
                        if (_aumidNameCache.Count > 256) _aumidNameCache.Clear();
                        _aumidNameCache[aumid] = name;
                    }
                    return name;
                }
            }
        }
        catch { }
        finally
        {
            if (namePtr != 0) CoTaskMemFree(namePtr);
        }
        return null;
    }

    private void RecordAumidMiss(string cacheKey)
    {
        lock (_cacheLock)
        {
            if (_aumidIconMissCache.Count > 256) _aumidIconMissCache.Clear();
            _aumidIconMissCache.Add(cacheKey);
        }
    }

    /// <summary>
    /// Converts a 32-bit ARGB HBITMAP from IShellItemImageFactory to a frozen BGRA32 BitmapSource via GetDIBits,
    /// preserving full alpha transparency (avoiding Imaging.CreateBitmapSourceFromHBitmap's black-background alpha drop!).
    /// </summary>
    private static BitmapSource? ConvertHBitmapToFrozenBgraBitmapSource(nint hBitmap)
    {
        if (hBitmap == 0) return null;
        nint hdc = 0;
        try
        {
            if (GetObjectW(hBitmap, Marshal.SizeOf<BITMAP>(), out var bm) == 0)
                return null;
            int width = bm.bmWidth;
            int height = Math.Abs(bm.bmHeight);
            if (width <= 0 || height <= 0 || width > 1024 || height > 1024)
                return null;

            int stride = width * 4;
            byte[] pixels = new byte[stride * height];
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0   // BI_RGB
                }
            };

            hdc = GetDC(0);
            int scanLines = GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref bmi, DIB_RGB_COLORS);
            if (scanLines == 0) return null;

            // Detect whether alpha channel contains real transparency or is all-zero (legacy opaque bitmap)
            bool hasAlpha = false;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0)
                {
                    hasAlpha = true;
                    break;
                }
            }

            var fmt = hasAlpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32;
            var bs = BitmapSource.Create(width, height, 96, 96, fmt, null, pixels, stride);
            if (bs.CanFreeze) bs.Freeze();
            return bs;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hdc != 0) ReleaseDC(0, hdc);
        }
    }

    /// <summary>
    /// Computes the non-transparent bounding-box fill ratio of an icon (0.0..1.0).
    /// Modern full-bleed Win11/Electron icons score &gt;= 0.72 (rendered bare at 48 DIP);
    /// legacy small/irregular Win32 icons score &lt; 0.72 (placed on a 48 DIP rounded optical glass backplate).
    /// Cached per ImageSource instance via ConditionalWeakTable (zero repeated work).
    /// </summary>
    public double MeasureIconFillRatio(ImageSource? icon)
    {
        if (icon is not BitmapSource bs) return 1.0;

        if (_fillRatioCache.TryGetValue(icon, out var cached))
            return cached.Value;

        double ratio = 1.0;
        try
        {
            BitmapSource bgra = bs.Format == PixelFormats.Bgra32 || bs.Format == PixelFormats.Pbgra32
                ? bs
                : new FormatConvertedBitmap(bs, PixelFormats.Bgra32, null, 0);

            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            if (w >= 8 && h >= 8 && w <= 512 && h <= 512)
            {
                int stride = w * 4;
                byte[] pixels = new byte[stride * h];
                bgra.CopyPixels(pixels, stride, 0);

                int minX = w, maxX = -1, minY = h, maxY = -1;
                int step = w >= 96 ? 2 : 1;

                for (int y = 0; y < h; y += step)
                {
                    int rowOffset = y * stride;
                    for (int x = 0; x < w; x += step)
                    {
                        byte alpha = pixels[rowOffset + x * 4 + 3];
                        if (alpha > 20)
                        {
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                }

                if (maxX >= minX && maxY >= minY)
                {
                    double bw = (maxX - minX + step) / (double)w;
                    double bh = (maxY - minY + step) / (double)h;
                    ratio = Math.Clamp(Math.Sqrt(bw * bh), 0.0, 1.0);
                }
                else
                {
                    ratio = 0.0;
                }
            }
        }
        catch
        {
            ratio = 1.0;
        }

        _fillRatioCache.AddOrUpdate(icon, new StrongBox<double>(ratio));
        return ratio;
    }

    public (string? TargetPath, string? IconLocation)? ResolveShortcut(string lnkPath)
    {
        var detailed = ResolveShortcutDetailed(lnkPath);
        return detailed is null ? null : (detailed.Value.TargetPath, detailed.Value.IconLocation);
    }

    public (string? TargetPath, string? Arguments, string? IconLocation, string? AppUserModelId)? ResolveShortcutDetailed(string lnkPath)
    {
        if (string.IsNullOrWhiteSpace(lnkPath) || !File.Exists(lnkPath)) return null;
        if (!lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;

        object? shellObj = null;
        try
        {
            shellObj = new ShellLink();
            var link = (IShellLinkW)shellObj;
            var file = (IPersistFile)shellObj;
            file.Load(lnkPath, 0);

            var targetSb = new StringBuilder(520);
            link.GetPath(targetSb, targetSb.Capacity, 0, 0);

            var argsSb = new StringBuilder(1024);
            link.GetArguments(argsSb, argsSb.Capacity);

            var iconSb = new StringBuilder(520);
            link.GetIconLocation(iconSb, iconSb.Capacity, out int iconIndex);

            string? aumid = null;
            if (shellObj is WindowIdentityHelper.IPropertyStore propStore)
            {
                aumid = WindowIdentityHelper.ReadAppUserModelIdFromPropertyStore(propStore);
            }

            string? target = targetSb.Length > 0 ? targetSb.ToString() : null;
            string? args = argsSb.Length > 0 ? argsSb.ToString().Trim() : null;
            string? iconLoc = iconSb.Length > 0
                ? (iconIndex != 0 ? $"{iconSb},{iconIndex}" : iconSb.ToString())
                : null;
            return (target, args, iconLoc, aumid);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (shellObj is not null) Marshal.FinalReleaseComObject(shellObj);
        }
    }

    public void InvalidateShellFolderIcon(PinnedItemKind kind)
    {
        string key = "SHELL_KIND|" + kind;
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var node))
            {
                _lruList.Remove(node);
                _cacheMap.Remove(key);
            }
        }
    }

    public void ClearCache()
    {
        lock (_cacheLock)
        {
            _cacheMap.Clear();
            _lruList.Clear();
            _aumidNameCache.Clear();
            _aumidIconMissCache.Clear();
        }
    }

    private static ImageSource? ExtractFromSystemImageList(int iconIndex, int shilType, int targetPx)
    {
        IImageList? imgList = null;
        nint hIcon = 0;
        try
        {
            Guid iid = IID_IImageList;
            int hr = SHGetImageList(shilType, ref iid, out imgList);
            if (hr != 0 || imgList is null) return null;

            hr = imgList.GetIcon(iconIndex, ILD_TRANSPARENT | ILD_IMAGE, out hIcon);
            if (hr != 0 || hIcon == 0) return null;

            return ConvertHIconToFrozenBitmapSource(hIcon, destroyAfter: true, targetPx: targetPx);
        }
        catch
        {
            if (hIcon != 0) DestroyIcon(hIcon);
            return null;
        }
        finally
        {
            if (imgList is not null) Marshal.ReleaseComObject(imgList);
        }
    }

    private static BitmapSource? ConvertHIconToFrozenBitmapSource(nint hIcon, bool destroyAfter, int targetPx)
    {
        try
        {
            var sizeOpts = targetPx > 0
                ? BitmapSizeOptions.FromWidthAndHeight(targetPx, targetPx)
                : BitmapSizeOptions.FromEmptyOptions();

            var src = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                sizeOpts);
            if (src.CanFreeze) src.Freeze();
            return src;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (destroyAfter && hIcon != 0) DestroyIcon(hIcon);
        }
    }

    private bool TryGetCache(string key, out ImageSource? image)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var node))
            {
                _lruList.Remove(node);
                _lruList.AddFirst(node);
                image = node.Value.Image;
                return true;
            }
            image = null;
            return false;
        }
    }

    private void PutCache(string key, ImageSource image)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var existing))
            {
                _lruList.Remove(existing);
                _cacheMap.Remove(key);
            }

            var node = new LinkedListNode<(string, ImageSource)>((key, image));
            _lruList.AddFirst(node);
            _cacheMap[key] = node;

            while (_lruList.Count > MaxCacheEntries && _lruList.Last is not null)
            {
                var oldest = _lruList.Last;
                _lruList.RemoveLast();
                _cacheMap.Remove(oldest.Value.Key);
            }
        }
    }
}
