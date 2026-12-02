using System.Runtime.InteropServices;
using System.Windows;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Pure Win32 HWND wallpaper surface presenting BGRA32 buffers (Orbit Wave & static photos)
/// via DirectComposition + DXGI Flip-Model SwapChain (IDXGIFactory2::CreateSwapChainForComposition),
/// with automatic WARP & GDI StretchDIBits fallback.
/// DirectComposition attaches directly to DWM's visual tree so Win11 Build 26200 Progman
/// (WS_EX_NOREDIRECTIONBITMAP) composites frames cleanly beneath SHELLDLL_DefView.
/// </summary>
public sealed class NativeWallpaperHost : IDisposable
{
    private const string WindowClassName = "TaoViewNativeWallpaperHost";
    private const int WM_PAINT = 0x000F;
    private const int WM_ERASEBKGND = 0x0014;
    private const int COLORONCOLOR = 3;
    private const int HALFTONE = 4;
    private const uint DIB_RGB_COLORS = 0;
    private const uint SRCCOPY = 0x00CC0020;

    // D3D11 / DXGI / DComp constants & SDK-verified vtable slots
    private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20;
    private const uint DXGI_SCALING_STRETCH = 0;
    private const uint DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL = 3;
    private const uint DXGI_ALPHA_MODE_PREMULTIPLIED = 1;
    private const uint DCOMPOSITION_BITMAP_INTERPOLATION_MODE_LINEAR = 1;
    private const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    private const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);

    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_IDXGIFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IID_IDCompositionDevice = new("c37ea93a-e7aa-450d-b16f-9746cb0407f3");

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    // Keep delegate rooted for app lifetime so GC never collects WndProc callback.
    private static readonly WndProcDelegate StaticWndProc = WindowProc;
    private static readonly object ClassLock = new();
    private static readonly Dictionary<nint, NativeWallpaperHost> Instances = new();
    private static ushort _classAtom;

    private uint[]? _latestPixels;
    private int _srcW;
    private int _srcH;
    private bool _highQualityStretch;
    private bool _disposed;

    // Raw COM pointers (released deterministically on Dispose / device reset)
    private nint _d3dDevice;
    private nint _d3dContext;
    private nint _dxgiDevice;
    private nint _dxgiFactory;
    private nint _dcompDevice;
    private nint _dcompTarget;
    private nint _dcompVisual;
    private nint _swapChain;
    private int _swapW;
    private int _swapH;
    private int _lastScaledClientW;
    private int _lastScaledClientH;
    private int _lastScaledSrcW;
    private int _lastScaledSrcH;
    private bool _dcompFailed;

    public nint Handle { get; private set; }
    public bool IsCreated => Handle != 0 && IsWindow(Handle);
    public bool IsVisible => IsCreated && IsWindowVisible(Handle);
    public long PresentedFrameCount { get; private set; }
    public string PresenterMode { get; private set; } = "Init";
    public int LastDCompHr { get; private set; }
    public int LastTransformHr { get; private set; } = -1;
    public bool IsDirectCompositionActive => _dcompDevice != 0 && _dcompTarget != 0 && _dcompVisual != 0 && _swapChain != 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public nint hdc;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fErase;
        public RECT rcPaint;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fRestore;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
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
    private struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SWAP_CHAIN_DESC1
    {
        public uint Width;
        public uint Height;
        public uint Format;
        public int Stereo;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint BufferUsage;
        public uint BufferCount;
        public uint Scaling;
        public uint SwapEffect;
        public uint AlphaMode;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D_MATRIX_3X2_F
    {
        public float m11, m12;
        public float m21, m22;
        public float dx, dy;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int X, int Y, int nWidth, int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint Msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("user32.dll")]
    private static extern nint BeginPaint(nint hWnd, out PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(nint hWnd, ref PAINTSTRUCT lpPaint);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern int StretchDIBits(
        nint hdc,
        int xDest, int yDest, int DestWidth, int DestHeight,
        int xSrc, int ySrc, int SrcWidth, int SrcHeight,
        nint lpBits,
        ref BITMAPINFOHEADER lpbmi,
        uint iUsage,
        uint rop);

    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint crColor);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll")]
    private static extern int FillRect(nint hDC, ref RECT lprc, nint hbr);

    [DllImport("d3d11.dll")]
    private static unsafe extern int D3D11CreateDevice(
        nint pAdapter,
        uint DriverType,
        nint Software,
        uint Flags,
        uint* pFeatureLevels,
        uint FeatureLevels,
        uint SDKVersion,
        out nint ppDevice,
        out uint pFeatureLevel,
        out nint ppImmediateContext);

    [DllImport("dcomp.dll")]
    private static extern int DCompositionCreateDevice(
        nint dxgiDevice,
        ref Guid iid,
        out nint dcompositionDevice);

    private static unsafe nint VtblSlot(nint obj, int slot) => (*((nint**)obj))[slot];

    private static unsafe int ComQueryInterface(nint obj, ref Guid iid, out nint ppv)
    {
        fixed (Guid* pIid = &iid)
        fixed (nint* pOut = &ppv)
        {
            var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)VtblSlot(obj, 0);
            return fn(obj, pIid, pOut);
        }
    }

    private static unsafe void SafeRelease(ref nint ptr)
    {
        if (ptr == 0) return;
        nint p = ptr;
        ptr = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)VtblSlot(p, 2);
        fn(p);
    }

    public bool Create(DisplayInfo display)
    {
        if (_disposed || IsCreated) return IsCreated;

        nint hInst = GetModuleHandleW(null);
        EnsureClassRegistered(hInst);

        int x = (int)Math.Round(display.BoundsPx.Left);
        int y = (int)Math.Round(display.BoundsPx.Top);
        int w = Math.Max(64, (int)Math.Round(display.BoundsPx.Width));
        int h = Math.Max(64, (int)Math.Round(display.BoundsPx.Height));

        uint exStyle = unchecked((uint)(Win32Constants.WS_EX_TOOLWINDOW |
                                          Win32Constants.WS_EX_NOACTIVATE |
                                          Win32Constants.WS_EX_TRANSPARENT));

        nint hwnd = CreateWindowExW(
            exStyle,
            WindowClassName,
            "TaoView Native Wallpaper",
            Win32Constants.WS_POPUP,
            x, y, w, h,
            0, 0, hInst, 0);

        if (hwnd == 0) return false;
        Handle = hwnd;
        lock (ClassLock)
        {
            Instances[hwnd] = this;
        }
        return true;
    }

    public void Show()
    {
        if (!IsCreated) return;
        ShowWindow(Handle, Win32Constants.SW_SHOWNOACTIVATE);
    }

    public void Hide()
    {
        if (!IsCreated) return;
        ShowWindow(Handle, Win32Constants.SW_HIDE);
    }

    public void UpdateBounds(DisplayInfo display)
    {
        if (!IsCreated) return;
        int x = (int)Math.Round(display.BoundsPx.Left);
        int y = (int)Math.Round(display.BoundsPx.Top);
        int w = Math.Max(64, (int)Math.Round(display.BoundsPx.Width));
        int h = Math.Max(64, (int)Math.Round(display.BoundsPx.Height));
        SetWindowPos(
            Handle, 0, x, y, w, h,
            Win32Constants.SWP_NOZORDER | Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_FRAMECHANGED);
        UpdateVisualScaleAndCommit();
    }

    public unsafe void RebindCompositionTarget()
    {
        if (_disposed || !IsCreated) return;
        if (_srcW <= 0 || _srcH <= 0)
        {
            GetClientRect(Handle, out RECT rc);
            if (!EnsureDCompPipeline(Math.Max(64, rc.Width), Math.Max(64, rc.Height)))
                return;
        }
        else if (!EnsureDCompPipeline(_srcW, _srcH))
        {
            return;
        }

        SafeRelease(ref _dcompTarget);
        var createTarget = (delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)VtblSlot(_dcompDevice, 6);
        nint tgt = 0;
        int hr = createTarget(_dcompDevice, Handle, 0 /* topmost=FALSE */, &tgt);
        LastDCompHr = hr;
        if (hr < 0 || tgt == 0)
        {
            ReleaseDCompPipeline();
            _dcompFailed = true;
            PresenterMode = "GdiFallback";
            return;
        }
        _dcompTarget = tgt;

        var setRoot = (delegate* unmanaged[Stdcall]<nint, nint, int>)VtblSlot(_dcompTarget, 3);
        hr = setRoot(_dcompTarget, _dcompVisual);
        LastDCompHr = hr;
        if (hr < 0)
        {
            ReleaseDCompPipeline();
            _dcompFailed = true;
            PresenterMode = "GdiFallback";
            return;
        }

        _lastScaledClientW = 0;
        UpdateVisualScaleAndCommit();
    }

    public void PresentBgra32(uint[] pixels, int srcW, int srcH, bool highQualityStretch = false)
    {
        if (_disposed || !IsCreated || pixels == null || srcW <= 0 || srcH <= 0 || pixels.Length < srcW * srcH)
            return;

        _latestPixels = pixels;
        _srcW = srcW;
        _srcH = srcH;
        _highQualityStretch = highQualityStretch;

        if (!_dcompFailed && TryPresentDirectComposition(pixels, srcW, srcH))
        {
            PresentedFrameCount++;
            return;
        }

        // Fallback to GDI StretchDIBits if DirectComposition/D3D11 is unavailable
        nint hdc = GetDC(Handle);
        if (hdc != 0)
        {
            try
            {
                BlitToDc(hdc);
                PresentedFrameCount++;
            }
            finally
            {
                ReleaseDC(Handle, hdc);
            }
        }
    }

    public void Repaint()
    {
        if (_disposed || !IsCreated || _latestPixels is null) return;
        if (IsDirectCompositionActive)
        {
            TryPresentDirectComposition(_latestPixels, _srcW, _srcH);
            return;
        }

        nint hdc = GetDC(Handle);
        if (hdc != 0)
        {
            try
            {
                BlitToDc(hdc);
            }
            finally
            {
                ReleaseDC(Handle, hdc);
            }
        }
    }

    private unsafe bool EnsureDCompPipeline(int srcW, int srcH)
    {
        if (_dcompFailed || !IsCreated || srcW <= 0 || srcH <= 0) return false;

        if (_d3dDevice == 0 || _dcompDevice == 0 || _dcompVisual == 0)
        {
            ReleaseDCompPipeline();

            uint* fls = stackalloc uint[4];
            fls[0] = 0xB100; // 11_1
            fls[1] = 0xB000; // 11_0
            fls[2] = 0xA100; // 10_1
            fls[3] = 0xA000; // 10_0

            uint driver = D3D_DRIVER_TYPE_HARDWARE;
            nint dev = 0, ctx = 0;
            uint flOut = 0;
            int hr = D3D11CreateDevice(0, driver, 0, D3D11_CREATE_DEVICE_BGRA_SUPPORT, fls, 4, D3D11_SDK_VERSION, out dev, out flOut, out ctx);
            if (hr < 0 || dev == 0)
            {
                driver = D3D_DRIVER_TYPE_WARP;
                hr = D3D11CreateDevice(0, driver, 0, D3D11_CREATE_DEVICE_BGRA_SUPPORT, fls, 4, D3D11_SDK_VERSION, out dev, out flOut, out ctx);
            }
            LastDCompHr = hr;
            if (hr < 0 || dev == 0 || ctx == 0)
            {
                SafeRelease(ref ctx);
                SafeRelease(ref dev);
                _dcompFailed = true;
                PresenterMode = "GdiFallback";
                return false;
            }
            _d3dDevice = dev;
            _d3dContext = ctx;

            Guid dxgiDevIid = IID_IDXGIDevice;
            hr = ComQueryInterface(_d3dDevice, ref dxgiDevIid, out _dxgiDevice);
            LastDCompHr = hr;
            if (hr < 0 || _dxgiDevice == 0)
            {
                ReleaseDCompPipeline();
                _dcompFailed = true;
                PresenterMode = "GdiFallback";
                return false;
            }

            nint adapter = 0;
            var getAdapter = (delegate* unmanaged[Stdcall]<nint, nint*, int>)VtblSlot(_dxgiDevice, 7);
            hr = getAdapter(_dxgiDevice, &adapter);
            if (hr >= 0 && adapter != 0)
            {
                Guid fac2Iid = IID_IDXGIFactory2;
                var getParent = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)VtblSlot(adapter, 6);
                nint fac = 0;
                hr = getParent(adapter, &fac2Iid, &fac);
                _dxgiFactory = fac;
                SafeRelease(ref adapter);
            }
            LastDCompHr = hr;
            if (hr < 0 || _dxgiFactory == 0)
            {
                ReleaseDCompPipeline();
                _dcompFailed = true;
                PresenterMode = "GdiFallback";
                return false;
            }

            Guid dcompIid = IID_IDCompositionDevice;
            hr = DCompositionCreateDevice(_dxgiDevice, ref dcompIid, out _dcompDevice);
            LastDCompHr = hr;
            if (hr < 0 || _dcompDevice == 0)
            {
                ReleaseDCompPipeline();
                _dcompFailed = true;
                PresenterMode = "GdiFallback";
                return false;
            }

            nint tgt = 0;
            var createTarget = (delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)VtblSlot(_dcompDevice, 6);
            hr = createTarget(_dcompDevice, Handle, 0 /* topmost=FALSE */, &tgt);
            LastDCompHr = hr;
            if (hr < 0 || tgt == 0)
            {
                ReleaseDCompPipeline();
                _dcompFailed = true;
                PresenterMode = "GdiFallback";
                return false;
            }
            _dcompTarget = tgt;

            nint vis = 0;
            var createVisual = (delegate* unmanaged[Stdcall]<nint, nint*, int>)VtblSlot(_dcompDevice, 7);
            hr = createVisual(_dcompDevice, &vis);
            LastDCompHr = hr;
            if (hr < 0 || vis == 0)
            {
                ReleaseDCompPipeline();
                _dcompFailed = true;
                PresenterMode = "GdiFallback";
                return false;
            }
            _dcompVisual = vis;

            var setInterp = (delegate* unmanaged[Stdcall]<nint, uint, int>)VtblSlot(_dcompVisual, 11);
            _ = setInterp(_dcompVisual, DCOMPOSITION_BITMAP_INTERPOLATION_MODE_LINEAR);

            var setRoot = (delegate* unmanaged[Stdcall]<nint, nint, int>)VtblSlot(_dcompTarget, 3);
            hr = setRoot(_dcompTarget, _dcompVisual);
            LastDCompHr = hr;
            if (hr < 0)
            {
                ReleaseDCompPipeline();
                _dcompFailed = true;
                PresenterMode = "GdiFallback";
                return false;
            }

            PresenterMode = driver == D3D_DRIVER_TYPE_HARDWARE ? "DComp(HW)" : "DComp(WARP)";
        }

        if (_swapChain == 0)
        {
            var desc = new DXGI_SWAP_CHAIN_DESC1
            {
                Width = (uint)srcW,
                Height = (uint)srcH,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                Stereo = 0,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = 2,
                Scaling = DXGI_SCALING_STRETCH,
                SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
                AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED,
                Flags = 0
            };

            nint sc = 0;
            var createSc = (delegate* unmanaged[Stdcall]<nint, nint, DXGI_SWAP_CHAIN_DESC1*, nint, nint*, int>)VtblSlot(_dxgiFactory, 24);
            int hr = createSc(_dxgiFactory, _d3dDevice, &desc, 0, &sc);
            LastDCompHr = hr;
            if (hr < 0 || sc == 0)
            {
                ReleaseDCompPipeline();
                _dcompFailed = true;
                PresenterMode = "GdiFallback";
                return false;
            }
            _swapChain = sc;
            _swapW = srcW;
            _swapH = srcH;

            var setContent = (delegate* unmanaged[Stdcall]<nint, nint, int>)VtblSlot(_dcompVisual, 15);
            hr = setContent(_dcompVisual, _swapChain);
            LastDCompHr = hr;
            if (hr < 0)
            {
                ReleaseDCompPipeline();
                _dcompFailed = true;
                PresenterMode = "GdiFallback";
                return false;
            }
            _lastScaledSrcW = 0;
            UpdateVisualScaleAndCommit();
        }
        else if (_swapW != srcW || _swapH != srcH)
        {
            var resize = (delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, uint, int>)VtblSlot(_swapChain, 13);
            int hr = resize(_swapChain, 0, (uint)srcW, (uint)srcH, 0, 0);
            LastDCompHr = hr;
            if (hr < 0)
            {
                ReleaseDCompPipeline();
                return EnsureDCompPipeline(srcW, srcH);
            }
            _swapW = srcW;
            _swapH = srcH;
            _lastScaledSrcW = 0;
            UpdateVisualScaleAndCommit();
        }

        return true;
    }

    private unsafe void UpdateVisualScaleAndCommit()
    {
        if (_dcompDevice == 0 || _dcompVisual == 0 || !IsCreated) return;
        if (!GetClientRect(Handle, out RECT rc)) return;
        int cw = rc.Width;
        int ch = rc.Height;
        if (cw <= 0 || ch <= 0 || _swapW <= 0 || _swapH <= 0) return;

        if (cw != _lastScaledClientW || ch != _lastScaledClientH ||
            _swapW != _lastScaledSrcW || _swapH != _lastScaledSrcH)
        {
            var mat = new D2D_MATRIX_3X2_F
            {
                m11 = (float)cw / _swapW,
                m12 = 0.0f,
                m21 = 0.0f,
                m22 = (float)ch / _swapH,
                dx = 0.0f,
                dy = 0.0f
            };
            // MSVC IDCompositionVisual vtable slot 8 = SetTransform(const D2D_MATRIX_3X2_F&) (reversed overload order vs slot 7)
            var setTransform = (delegate* unmanaged[Stdcall]<nint, D2D_MATRIX_3X2_F*, int>)VtblSlot(_dcompVisual, 8);
            int hr = setTransform(_dcompVisual, &mat);
            LastTransformHr = hr;
            LastDCompHr = hr;

            _lastScaledClientW = cw;
            _lastScaledClientH = ch;
            _lastScaledSrcW = _swapW;
            _lastScaledSrcH = _swapH;
        }

        var commit = (delegate* unmanaged[Stdcall]<nint, int>)VtblSlot(_dcompDevice, 3);
        _ = commit(_dcompDevice);
    }

    private unsafe bool TryPresentDirectComposition(uint[] pixels, int srcW, int srcH)
    {
        if (!EnsureDCompPipeline(srcW, srcH)) return false;

        Guid texIid = IID_ID3D11Texture2D;
        nint backBuf = 0;
        var getBuffer = (delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)VtblSlot(_swapChain, 9);
        int hr = getBuffer(_swapChain, 0, &texIid, &backBuf);
        LastDCompHr = hr;
        if (hr < 0 || backBuf == 0)
        {
            if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)
                ReleaseDCompPipeline();
            return false;
        }

        try
        {
            fixed (uint* ptr = pixels)
            {
                var updateSubresource = (delegate* unmanaged[Stdcall]<nint, nint, uint, nint, nint, uint, uint, void>)VtblSlot(_d3dContext, 48);
                updateSubresource(_d3dContext, backBuf, 0, 0, (nint)ptr, (uint)(srcW * 4), 0);
            }
        }
        finally
        {
            SafeRelease(ref backBuf);
        }

        var present = (delegate* unmanaged[Stdcall]<nint, uint, uint, int>)VtblSlot(_swapChain, 8);
        hr = present(_swapChain, 0, 0);
        LastDCompHr = hr;
        if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)
        {
            ReleaseDCompPipeline();
            return false;
        }
        if (hr < 0) return false;

        UpdateVisualScaleAndCommit();
        return true;
    }

    private unsafe void ReleaseDCompPipeline()
    {
        SafeRelease(ref _swapChain);
        SafeRelease(ref _dcompTarget);
        SafeRelease(ref _dcompVisual);
        SafeRelease(ref _dcompDevice);
        SafeRelease(ref _dxgiFactory);
        SafeRelease(ref _dxgiDevice);
        SafeRelease(ref _d3dContext);
        SafeRelease(ref _d3dDevice);
        _swapW = 0;
        _swapH = 0;
        _lastScaledClientW = 0;
        _lastScaledClientH = 0;
        _lastScaledSrcW = 0;
        _lastScaledSrcH = 0;
    }

    private unsafe void BlitToDc(nint hdc)
    {
        if (!GetClientRect(Handle, out RECT rc)) return;
        int dstW = rc.Width;
        int dstH = rc.Height;
        if (dstW <= 0 || dstH <= 0) return;

        var pixels = _latestPixels;
        if (pixels == null || _srcW <= 0 || _srcH <= 0 || pixels.Length < _srcW * _srcH)
        {
            nint br = CreateSolidBrush(0x00070505);
            if (br != 0)
            {
                FillRect(hdc, ref rc, br);
                DeleteObject(br);
            }
            return;
        }

        SetStretchBltMode(hdc, _highQualityStretch ? HALFTONE : COLORONCOLOR);

        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = _srcW,
            biHeight = -_srcH, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        fixed (uint* ptr = pixels)
        {
            StretchDIBits(
                hdc,
                0, 0, dstW, dstH,
                0, 0, _srcW, _srcH,
                (nint)ptr,
                ref bmi,
                DIB_RGB_COLORS,
                SRCCOPY);
        }
    }

    private static void EnsureClassRegistered(nint hInst)
    {
        if (_classAtom != 0) return;
        lock (ClassLock)
        {
            if (_classAtom != 0) return;
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = StaticWndProc,
                hInstance = hInst,
                lpszClassName = WindowClassName
            };
            _classAtom = RegisterClassExW(ref wc);
        }
    }

    private static nint WindowProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_ERASEBKGND)
        {
            return 1;
        }

        if (msg == WM_PAINT)
        {
            NativeWallpaperHost? host;
            lock (ClassLock)
            {
                Instances.TryGetValue(hWnd, out host);
            }
            if (host is not null && !host._disposed)
            {
                nint hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
                try
                {
                    if (hdc != 0 && !host.IsDirectCompositionActive)
                        host.BlitToDc(hdc);
                }
                finally
                {
                    EndPaint(hWnd, ref ps);
                }
                return 0;
            }
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        nint hwnd = Handle;
        Handle = 0;
        _latestPixels = null;

        ReleaseDCompPipeline();

        if (hwnd != 0)
        {
            lock (ClassLock)
            {
                Instances.Remove(hwnd);
            }
            try
            {
                if (IsWindow(hwnd)) DestroyWindow(hwnd);
            }
            catch { }
        }
    }
}
