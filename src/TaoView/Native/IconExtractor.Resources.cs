using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Models;

namespace TaoView.Native;

public sealed partial class IconExtractor
{
    private readonly record struct ShortcutCacheEntry(
        long RevisionHash,
        (string? TargetPath, string? Arguments, string? IconLocation, string? AppUserModelId)? Value);

    public ImageSource? ExtractAppUserModelIcon(string appUserModelId, int preferredSize = 128)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId)) return null;

        string aumid = appUserModelId.Trim();
        int targetPx = Math.Clamp(preferredSize, 32, 256);
        bool isDock = targetPx >= 112;

        var key = new RenderedIconKey(
            RenderedIconKind.Aumid,
            aumid,
            0,
            targetPx,
            _packRevision,
            IconCompositor.StyleRevision,
            isDock);

        if (_renderedCache.TryGet(in key, out var cached))
            return cached;

        return _renderedCache.GetOrAdd(in key, () =>
        {
            var packAumidImg = TryResolveFromIconPack(new IconPackLookupRequest(AppUserModelId: aumid), targetPx);
            if (packAumidImg is not null) return packAumidImg;

            string missKey = $"{targetPx}|{aumid}";
            lock (_auxLock)
            {
                if (_aumidIconMissCache.Contains(missKey)) return null;
            }

            IconExtractorInterop.IShellItem? shellItem = null;
            nint hBitmap = 0;
            try
            {
                Guid iid = IconExtractorInterop.IID_IShellItem;
                int hr = IconExtractorInterop.SHCreateItemFromParsingName($"shell:AppsFolder\\{aumid}", 0, ref iid, out shellItem);
                if (hr != 0 || shellItem is null)
                {
                    RecordAumidMiss(missKey);
                    return null;
                }

                CacheDisplayNameFromShellItem(aumid, shellItem);

                if (shellItem is not IconExtractorInterop.IShellItemImageFactory factory)
                {
                    RecordAumidMiss(missKey);
                    return null;
                }

                var reqSize = new IconExtractorInterop.SIZE { cx = 256, cy = 256 };
                hr = factory.GetImage(reqSize, IconExtractorInterop.SIIGBF_ICONONLY | IconExtractorInterop.SIIGBF_BIGGERSIZEOK, out hBitmap);
                if (hr != 0 || hBitmap == 0)
                {
                    hr = factory.GetImage(reqSize, IconExtractorInterop.SIIGBF_RESIZETOFIT | IconExtractorInterop.SIIGBF_BIGGERSIZEOK, out hBitmap);
                }

                if (hr != 0 || hBitmap == 0)
                {
                    RecordAumidMiss(missKey);
                    return null;
                }

                var rawBgra = IconExtractorInterop.ConvertHBitmapToFrozenBgraBitmapSource(hBitmap);
                if (rawBgra is null)
                {
                    RecordAumidMiss(missKey);
                    return null;
                }

                return IconCompositor.Composite(rawBgra, targetPx, isDock: isDock);
            }
            catch
            {
                RecordAumidMiss(missKey);
                return null;
            }
            finally
            {
                if (hBitmap != 0) IconExtractorInterop.DeleteObject(hBitmap);
                if (shellItem is not null)
                {
                    try { Marshal.ReleaseComObject(shellItem); } catch { }
                }
            }
        });
    }

    public string? GetAppUserModelDisplayName(string appUserModelId)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId)) return null;
        string aumid = appUserModelId.Trim();

        lock (_auxLock)
        {
            if (_aumidNameCache.TryGetValue(aumid, out var cachedName))
                return cachedName;
        }

        IconExtractorInterop.IShellItem? shellItem = null;
        try
        {
            Guid iid = IconExtractorInterop.IID_IShellItem;
            int hr = IconExtractorInterop.SHCreateItemFromParsingName($"shell:AppsFolder\\{aumid}", 0, ref iid, out shellItem);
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

        lock (_auxLock)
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
        bool isDock = targetPx >= 112;
        string trimmedSpec = iconResource.Trim();

        var key = new RenderedIconKey(
            RenderedIconKind.Resource,
            trimmedSpec,
            0,
            targetPx,
            _packRevision,
            IconCompositor.StyleRevision,
            isDock);

        if (_renderedCache.TryGet(in key, out var cached))
            return cached;

        return _renderedCache.GetOrAdd(in key, () =>
        {
            if (!TryParseIconResourceSpec(trimmedSpec, out string filePath, out int iconIndex))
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
                    BitmapFrame? bestFrame = null;
                    foreach (var f in decoder.Frames)
                    {
                        if (bestFrame is null ||
                            f.PixelWidth > bestFrame.PixelWidth ||
                            (f.PixelWidth == bestFrame.PixelWidth && f.Format.BitsPerPixel > bestFrame.Format.BitsPerPixel))
                        {
                            bestFrame = f;
                        }
                    }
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
                    uint extracted = IconExtractorInterop.PrivateExtractIconsW(filePath, iconIndex, 256, 256, icons, ids, 1, 0);
                    if (extracted > 0 && icons[0] != 0)
                    {
                        raw = IconExtractorInterop.ConvertHIconToFrozenBitmapSource(icons[0], destroyAfter: true, targetPx: 0);
                    }
                }

                if (raw is null) return null;
                return IconCompositor.Composite(raw, targetPx, isDock: isDock);
            }
            catch
            {
                return null;
            }
        });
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
            IconExtractorInterop.SendMessageTimeoutW(hwnd, IconExtractorInterop.WM_GETICON, IconExtractorInterop.ICON_BIG, 0, 0x0002, 120, out hIcon);
            if (hIcon == 0)
            {
                IconExtractorInterop.SendMessageTimeoutW(hwnd, IconExtractorInterop.WM_GETICON, IconExtractorInterop.ICON_SMALL2, 0, 0x0002, 120, out hIcon);
            }
            if (hIcon == 0)
            {
                hIcon = IconExtractorInterop.GetClassLongPtrW(hwnd, IconExtractorInterop.GCLP_HICON);
            }

            if (hIcon != 0)
            {
                // Borrowed window/class HICON must never be destroyed
                var key = new RenderedIconKey(
                    RenderedIconKind.LiveHIcon,
                    appUserModelId ?? string.Empty,
                    hIcon.ToInt64(),
                    128,
                    _packRevision,
                    IconCompositor.StyleRevision,
                    IsDock: true);

                return _renderedCache.GetOrAdd(in key, () =>
                {
                    var raw = IconExtractorInterop.ConvertHIconToFrozenBitmapSource(hIcon, destroyAfter: false, targetPx: 0);
                    return raw is not null ? IconCompositor.Composite(raw, 128, isDock: true) : null;
                });
            }
        }
        catch
        {
            // Ignore unresponsive windows
        }
        return null;
    }

    private string? CacheDisplayNameFromShellItem(string aumid, IconExtractorInterop.IShellItem shellItem)
    {
        nint namePtr = 0;
        try
        {
            if (shellItem.GetDisplayName(IconExtractorInterop.SIGDN_NORMALDISPLAY, out namePtr) == 0 && namePtr != 0)
            {
                string? name = Marshal.PtrToStringUni(namePtr)?.Trim();
                if (!string.IsNullOrEmpty(name))
                {
                    lock (_auxLock)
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
            if (namePtr != 0) IconExtractorInterop.CoTaskMemFree(namePtr);
        }
        return null;
    }

    private void RecordAumidMiss(string missKey)
    {
        lock (_auxLock)
        {
            if (_aumidIconMissCache.Count > 256) _aumidIconMissCache.Clear();
            _aumidIconMissCache.Add(missKey);
        }
    }

    /// <summary>
    /// Computes the non-transparent bounding-box fill ratio of an icon (0.0..1.0) using
    /// pooled pixel scratch buffers and per-instance weak caching.
    /// </summary>
    public double MeasureIconFillRatio(ImageSource? icon)
    {
        if (icon is not BitmapSource bs) return 1.0;

        if (_fillRatioCache.TryGetValue(icon, out var cached))
            return cached.Value;

        double ratio = 1.0;
        byte[]? rented = null;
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
                int totalBytes = stride * h;
                rented = ArrayPool<byte>.Shared.Rent(totalBytes);
                bgra.CopyPixels(rented, stride, 0);

                int minX = w, maxX = -1, minY = h, maxY = -1;
                int step = w >= 96 ? 2 : 1;

                for (int y = 0; y < h; y += step)
                {
                    int rowOffset = y * stride;
                    for (int x = 0; x < w; x += step)
                    {
                        byte alpha = rented[rowOffset + (x << 2) + 3];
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
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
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
        if (string.IsNullOrWhiteSpace(lnkPath) || !lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            return null;

        var stat = ProbeFileStat(lnkPath);
        if (!stat.IsFile) return null;

        lock (_auxLock)
        {
            if (_shortcutCache.TryGetValue(lnkPath, out var cached) &&
                cached.RevisionHash == stat.RevisionHash)
            {
                return cached.Value;
            }
        }

        object? shellObj = null;
        try
        {
            shellObj = new IconExtractorInterop.ShellLink();
            var link = (IconExtractorInterop.IShellLinkW)shellObj;
            var file = (IconExtractorInterop.IPersistFile)shellObj;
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

            (string?, string?, string?, string?)? resolved = (target, args, iconLoc, aumid);
            lock (_auxLock)
            {
                if (_shortcutCache.Count > 512) _shortcutCache.Clear();
                _shortcutCache[lnkPath] = new ShortcutCacheEntry(stat.RevisionHash, resolved);
            }
            return resolved;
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
}
