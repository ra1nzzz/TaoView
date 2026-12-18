using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaoView.Native;

/// <summary>
/// Win32 / COM interop declarations and deterministic native-handle conversion helpers
/// for <see cref="IconExtractor"/>. Guarantees exact single-destroy ownership for
/// extracted HICONs/HBITMAPs and pooled byte buffers for GetDIBits reads.
/// </summary>
internal static class IconExtractorInterop
{
    public const uint SHGFI_SYSICONINDEX = 0x000004000;
    public const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    public const uint SHGFI_PIDL = 0x000000008;
    public const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    public const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    public const int ILD_TRANSPARENT = 0x00000001;
    public const int ILD_IMAGE = 0x00000020;

    public const int WM_GETICON = 0x007F;
    public static readonly nint ICON_BIG = 1;
    public static readonly nint ICON_SMALL2 = 2;
    public const int GCLP_HICON = -14;
    public const uint SIGDN_NORMALDISPLAY = 0x00000000;
    public const uint SIIGBF_RESIZETOFIT = 0x00000000;
    public const uint SIIGBF_BIGGERSIZEOK = 0x00000001;
    public const uint SIIGBF_ICONONLY = 0x00000004;
    public const uint DIB_RGB_COLORS = 0;

    public static readonly Guid IID_IImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");
    public static readonly Guid IID_IShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    [StructLayout(LayoutKind.Sequential)]
    public struct WIN32_FILE_ATTRIBUTE_DATA
    {
        public uint dwFileAttributes;
        public uint ftCreationTimeLow;
        public uint ftCreationTimeHigh;
        public uint ftLastAccessTimeLow;
        public uint ftLastAccessTimeHigh;
        public uint ftLastWriteTimeLow;
        public uint ftLastWriteTimeHigh;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;

        public long FileSize => ((long)nFileSizeHigh << 32) | nFileSizeLow;
        public long LastWriteTimeFileTime => ((long)ftLastWriteTimeHigh << 32) | ftLastWriteTimeLow;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEINFOW
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAP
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
    public struct BITMAPINFOHEADER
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
    public struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [ComImport]
    [Guid("46EB5926-582E-4017-9FDF-E8998DAA0950")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IImageList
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
    public class ShellLink { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    public interface IShellLinkW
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
    public interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItem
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
    public interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, uint flags, out nint phbm);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetFileAttributesExW(string lpFileName, int fInfoLevelId, out WIN32_FILE_ATTRIBUTE_DATA lpFileInformation);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern nint SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref SHFILEINFOW psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW")]
    public static extern nint SHGetFileInfoPidl(nint pidl, uint dwFileAttributes, ref SHFILEINFOW psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", EntryPoint = "#727")]
    public static extern int SHGetImageList(int iImageList, ref Guid riid, out IImageList ppv);

    [DllImport("shell32.dll")]
    public static extern int SHGetSpecialFolderLocation(nint hwndOwner, int nFolder, out nint ppidl);

    [DllImport("ole32.dll")]
    public static extern void CoTaskMemFree(nint pv);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    public static extern nint SendMessageTimeoutW(nint hWnd, int msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SHCreateItemFromParsingName(
        string pszPath,
        nint pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint PrivateExtractIconsW(
        string szFileName,
        int nIconIndex,
        int cxIcon,
        int cyIcon,
        nint[] phicon,
        uint[] piconid,
        uint nIcons,
        uint flags);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetObjectW(nint hgdiobj, int cbBuffer, out BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    public static extern int GetDIBits(
        nint hdc,
        nint hbm,
        uint start,
        uint cLines,
        [Out] byte[] lpvBits,
        ref BITMAPINFO lpbmi,
        uint usage);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll")]
    public static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    public static extern nint GetClassLongPtrW(nint hWnd, int nIndex);

    public static BitmapSource? ConvertHIconToFrozenBitmapSource(nint hIcon, bool destroyAfter, int targetPx)
    {
        try
        {
            if (hIcon == 0) return null;
            var sizeOpts = targetPx > 0
                ? BitmapSizeOptions.FromWidthAndHeight(targetPx, targetPx)
                : BitmapSizeOptions.FromEmptyOptions();

            var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, sizeOpts);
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

    public static BitmapSource? ConvertHBitmapToFrozenBgraBitmapSource(nint hBitmap)
    {
        if (hBitmap == 0) return null;
        nint hdc = 0;
        byte[]? rented = null;
        try
        {
            if (GetObjectW(hBitmap, Marshal.SizeOf<BITMAP>(), out var bm) == 0)
                return null;
            int width = bm.bmWidth;
            int height = Math.Abs(bm.bmHeight);
            if (width <= 0 || height <= 0 || width > 1024 || height > 1024)
                return null;

            int stride = width * 4;
            int totalBytes = stride * height;
            rented = ArrayPool<byte>.Shared.Rent(totalBytes);

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            hdc = GetDC(0);
            int scanLines = GetDIBits(hdc, hBitmap, 0, (uint)height, rented, ref bmi, DIB_RGB_COLORS);
            if (scanLines == 0) return null;

            bool hasAlpha = false;
            for (int i = 3; i < totalBytes; i += 4)
            {
                if (rented[i] != 0)
                {
                    hasAlpha = true;
                    break;
                }
            }

            var fmt = hasAlpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32;
            var bs = BitmapSource.Create(width, height, 96, 96, fmt, null, rented, stride);
            if (bs.CanFreeze) bs.Freeze();
            return bs;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
            if (hdc != 0) ReleaseDC(0, hdc);
        }
    }

    public static ImageSource? ExtractFromSystemImageList(int iconIndex, int shilType, int targetPx)
    {
        IImageList? imgList = null;
        nint hIcon = 0;
        bool hIconOwnedByConvert = false;
        try
        {
            Guid iid = IID_IImageList;
            int hr = SHGetImageList(shilType, ref iid, out imgList);
            if (hr != 0 || imgList is null) return null;

            hr = imgList.GetIcon(iconIndex, ILD_TRANSPARENT | ILD_IMAGE, out hIcon);
            if (hr != 0 || hIcon == 0) return null;

            hIconOwnedByConvert = true;
            return ConvertHIconToFrozenBitmapSource(hIcon, destroyAfter: true, targetPx: targetPx);
        }
        catch
        {
            if (!hIconOwnedByConvert && hIcon != 0) DestroyIcon(hIcon);
            return null;
        }
        finally
        {
            if (imgList is not null) Marshal.ReleaseComObject(imgList);
        }
    }
}
