using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TaoView.Controls;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using Color = System.Windows.Media.Color;
using Path = System.IO.Path;

namespace TaoView.Views;

/// <summary>
/// Zero-WebView2 native dynamic wallpaper host attached behind desktop icons via WorkerWHelper:
/// - Orbit Wave & static photos render directly into a pure Win32 child HWND (NativeWallpaperHost + StretchDIBits)
///   powered by SIMD AVX2/SSE2 OrbitWaveCpuRenderer so Win11 Build 26200 Progman (WS_EX_NOREDIRECTIONBITMAP) always displays cleanly.
/// - Custom video media (.mp4/.mkv/.webm/etc.) falls back to the WPF MediaFoundation MediaElement window.
/// - Strictly 0% CPU when paused, fullscreen/maximized occluded, or static photo active.
/// </summary>
public partial class WallpaperWindow : Window
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".avi", ".wmv", ".webm", ".m4v"
    };

    private readonly ITaoViewServices _services;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly OrbitWaveCpuRenderer _cpuRenderer = new();
    private readonly NativeWallpaperHost _nativeHost = new();
    private readonly DispatcherTimer _frameTimer;

    private uint[]? _cpuPixels;
    private int _cpuSurfaceW;
    private int _cpuSurfaceH;

    private uint[]? _photoPixels;
    private int _photoW;
    private int _photoH;
    private string? _loadedMediaPath;
    private bool _isLoadedVideo;

    private WallpaperRuntimeState _lastState;
    private string _attachMode = "Idle";
    private int _lastMaxBlue;
    private bool _diagWrittenOnce;
    private bool _isDisposed;
    private double _simTime;
    private double _lastTickSec;
    private float _pointerX = 0.5f;
    private float _pointerY = 0.5f;

    public nint NativeHostHwnd => _nativeHost.Handle;
    public bool IsUsingVideoSurface => _isLoadedVideo;

    [DllImport("user32.dll")]
    private static extern nint GetParent(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    public WallpaperWindow(ITaoViewServices services)
    {
        _services = services;
        InitializeComponent();

        _frameTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _frameTimer.Tick += OnFrameTick;

        CustomVideoSurface.MediaEnded += (_, _) =>
        {
            if (_isDisposed || !_isLoadedVideo || _lastState is not { IsPaused: false }) return;
            try
            {
                CustomVideoSurface.Position = TimeSpan.Zero;
                CustomVideoSurface.Play();
            }
            catch { }
        };

        var cfg = _services.Config.Current;
        var wp = cfg.Wallpaper;
        _lastState = new WallpaperRuntimeState
        {
            IsPaused = false,
            PresetId = WallpaperPresets.Normalize(wp.PresetId),
            CustomMediaPath = wp.CustomMediaPath,
            Brightness = wp.Brightness,
            Speed = wp.Speed,
            RenderScale = wp.RenderScale,
            FpsLimit = wp.FpsLimit,
            InteractiveMouse = wp.InteractiveMouse,
            Visibility = 1.0,
            LifecycleCommand = "intro",
            LifecycleEpoch = 1,
            Palette = TaoThemeTokens.NormalizePaletteKey(cfg.General.FluidOrbPalette),
            ThemeTokens = TaoThemeTokens.Resolve(cfg)
        };

        ApplyDisplayBounds(_services.Shell.PrimaryDisplay);

        _services.Shell.WallpaperStateChanged += OnWallpaperStateChanged;
        _services.Shell.WallpaperCursorMoved += OnWallpaperCursorMoved;
        _services.Shell.PrimaryDisplayChanged += OnPrimaryDisplayChanged;
        _services.Config.ConfigChanged += OnConfigChanged;
    }

    public void ApplyDisplayBounds(DisplayInfo display)
    {
        var bounds = display.BoundsDip;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            bounds = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        }

        Left = bounds.Left;
        Top = bounds.Top;
        Width = bounds.Width;
        Height = bounds.Height;
    }

    public void StartNativeHost(DisplayInfo display)
    {
        if (_isDisposed) return;
        string? mediaPath = _lastState.CustomMediaPath;
        bool isVideo = !string.IsNullOrWhiteSpace(mediaPath) &&
                       File.Exists(mediaPath) &&
                       VideoExtensions.Contains(Path.GetExtension(mediaPath));
        if (isVideo)
        {
            ApplyWallpaperModeAndRender();
            return;
        }
        _nativeHost.Create(display);
    }

    public void OnHostAttached(string attachMode)
    {
        _attachMode = attachMode;
        if (_isDisposed || _isLoadedVideo) return;
        _nativeHost.RebindCompositionTarget();
        ApplyWallpaperModeAndRender();
        WriteWallpaperDiag(attachMode);
        SyncRenderLoop();
    }

    public void UpdateNativeBounds(DisplayInfo display)
    {
        if (_isDisposed) return;
        if (_isLoadedVideo)
        {
            ApplyDisplayBounds(display);
        }
        else
        {
            _nativeHost.UpdateBounds(display);
            _nativeHost.Repaint();
        }
    }

    public void RepaintNow()
    {
        if (_isDisposed || _isLoadedVideo) return;
        _nativeHost.Repaint();
    }

    public void WriteWallpaperDiag(string attachMode)
    {
        _attachMode = attachMode;
        try
        {
            string dir = _services.Config.DataDirectory;
            Directory.CreateDirectory(dir);
            string diagPath = Path.Combine(dir, "wallpaper-diag.txt");
            nint hwnd = _isLoadedVideo ? DwmGlassHelper.GetHwnd(this) : _nativeHost.Handle;
            nint parent = hwnd != 0 ? GetParent(hwnd) : 0;
            bool vis = _isLoadedVideo ? IsVisible : _nativeHost.IsVisible;
            RECT r = default;
            if (hwnd != 0) GetWindowRect(hwnd, out r);
            string line =
                $"Timestamp={DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}\r\n" +
                $"Mode={attachMode}\r\n" +
                $"Presenter={_nativeHost.PresenterMode}\r\n" +
                $"DCompActive={_nativeHost.IsDirectCompositionActive}\r\n" +
                $"DCompHr=0x{_nativeHost.LastDCompHr:X8}\r\n" +
                $"Video={_isLoadedVideo}\r\n" +
                $"Hwnd=0x{hwnd:X}\r\n" +
                $"Parent=0x{parent:X}\r\n" +
                $"Visible={vis}\r\n" +
                $"Rect={r.Left},{r.Top},{r.Width}x{r.Height}\r\n" +
                $"Frames={_nativeHost.PresentedFrameCount}\r\n" +
                $"CpuSurface={_cpuSurfaceW}x{_cpuSurfaceH}\r\n" +
                $"MaxBlue={_lastMaxBlue}\r\n" +
                $"Paused={_lastState.IsPaused}\r\n" +
                $"Visibility={_lastState.Visibility:F2}\r\n";
            File.WriteAllText(diagPath, line);
            _diagWrittenOnce = true;
        }
        catch { }
    }

    public void DestroyAll()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        DetachRenderLoop();
        StopCustomVideo();
        _services.Shell.WallpaperStateChanged -= OnWallpaperStateChanged;
        _services.Shell.WallpaperCursorMoved -= OnWallpaperCursorMoved;
        _services.Shell.PrimaryDisplayChanged -= OnPrimaryDisplayChanged;
        _services.Config.ConfigChanged -= OnConfigChanged;
        _nativeHost.Dispose();
        _cpuPixels = null;
        _photoPixels = null;
        try { Close(); } catch { }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        var hwnd = DwmGlassHelper.GetHwnd(this);
        DwmGlassHelper.SetToolWindow(hwnd, noActivate: true, clickThrough: true);
        base.OnSourceInitialized(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_isDisposed)
        {
            _isDisposed = true;
            DetachRenderLoop();
            StopCustomVideo();
            _services.Shell.WallpaperStateChanged -= OnWallpaperStateChanged;
            _services.Shell.WallpaperCursorMoved -= OnWallpaperCursorMoved;
            _services.Shell.PrimaryDisplayChanged -= OnPrimaryDisplayChanged;
            _services.Config.ConfigChanged -= OnConfigChanged;
            _nativeHost.Dispose();
            _cpuPixels = null;
            _photoPixels = null;
        }
        base.OnClosed(e);
    }

    private void OnPrimaryDisplayChanged(DisplayInfo info)
    {
        UpdateNativeBounds(info);
    }

    private void OnConfigChanged(TaoViewConfig cfg) => Dispatcher.BeginInvoke(() =>
    {
        if (_isDisposed) return;
        var wp = cfg.Wallpaper;
        _lastState = new WallpaperRuntimeState
        {
            IsPaused = _lastState.IsPaused,
            PauseReason = _lastState.PauseReason,
            PresetId = WallpaperPresets.Normalize(wp.PresetId),
            CustomMediaPath = wp.CustomMediaPath,
            Brightness = wp.Brightness,
            Speed = wp.Speed,
            RenderScale = wp.RenderScale,
            FpsLimit = wp.FpsLimit,
            InteractiveMouse = wp.InteractiveMouse,
            Visibility = _lastState.Visibility,
            LifecycleCommand = _lastState.LifecycleCommand,
            LifecycleEpoch = _lastState.LifecycleEpoch,
            Palette = TaoThemeTokens.NormalizePaletteKey(cfg.General.FluidOrbPalette),
            ThemeTokens = TaoThemeTokens.Resolve(cfg)
        };
        ApplyWallpaperModeAndRender();
    });

    private void OnWallpaperStateChanged(WallpaperRuntimeState state) => Dispatcher.BeginInvoke(() =>
    {
        if (_isDisposed) return;
        _lastState = state;
        ApplyWallpaperModeAndRender();
    });

    private void OnWallpaperCursorMoved(double nx, double ny, bool isDown)
    {
        if (_isDisposed || _lastState.IsPaused || !_lastState.InteractiveMouse) return;
        _pointerX = (float)Math.Clamp(nx, 0.0, 1.0);
        _pointerY = (float)Math.Clamp(ny, 0.0, 1.0);
    }

    private void ApplyWallpaperModeAndRender()
    {
        if (_isDisposed) return;

        bool wasVideo = _isLoadedVideo;
        string? mediaPath = _lastState.CustomMediaPath;
        bool hasCustomMedia = !string.IsNullOrWhiteSpace(mediaPath) && File.Exists(mediaPath);

        if (hasCustomMedia)
        {
            bool isVideo = VideoExtensions.Contains(Path.GetExtension(mediaPath!));
            if (isVideo)
            {
                DetachRenderLoop();
                _nativeHost.Hide();

                GpuShaderQuad.Visibility = Visibility.Collapsed;
                CpuBitmapSurface.Visibility = Visibility.Collapsed;
                CustomPhotoSurface.Visibility = Visibility.Collapsed;
                CustomPhotoSurface.Source = null;
                CustomVideoSurface.Visibility = Visibility.Visible;

                if (!string.Equals(_loadedMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase) || !_isLoadedVideo)
                {
                    _loadedMediaPath = mediaPath;
                    _isLoadedVideo = true;
                    try
                    {
                        CustomVideoSurface.Source = new Uri(mediaPath!);
                    }
                    catch { }
                }

                if (!IsVisible)
                {
                    ApplyDisplayBounds(_services.Shell.PrimaryDisplay);
                    Show();
                }

                CustomVideoSurface.Opacity = Math.Clamp(_lastState.Brightness * _lastState.Visibility, 0.0, 1.0);
                try
                {
                    if (_lastState.IsPaused) CustomVideoSurface.Pause();
                    else CustomVideoSurface.Play();
                }
                catch { }

                if (!wasVideo)
                {
                    Dispatcher.BeginInvoke(() => _services.Shell.ReattachDesktopLayers());
                }
                return;
            }

            // Custom static photo decoded into BGRA32 and presented via NativeWallpaperHost (0% idle CPU)
            DetachRenderLoop();
            StopCustomVideo();
            if (IsVisible) Hide();

            if (!string.Equals(_loadedMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase) || _photoPixels is null)
            {
                _loadedMediaPath = mediaPath;
                LoadCustomPhotoPixels(mediaPath!);
            }

            if (_photoPixels is not null && _photoW > 0 && _photoH > 0)
            {
                _nativeHost.Create(_services.Shell.PrimaryDisplay);
                _nativeHost.Show();
                _nativeHost.PresentBgra32(_photoPixels, _photoW, _photoH, highQualityStretch: true);
            }

            if (wasVideo)
            {
                Dispatcher.BeginInvoke(() => _services.Shell.ReattachDesktopLayers());
            }
            return;
        }

        // Orbit Wave SIMD CPU mode on pure Win32 NativeWallpaperHost
        StopCustomVideo();
        _photoPixels = null;
        _photoW = 0;
        _photoH = 0;
        _loadedMediaPath = null;
        if (IsVisible) Hide();

        _nativeHost.Create(_services.Shell.PrimaryDisplay);
        _nativeHost.Show();
        RenderCpuFrame();
        SyncRenderLoop();

        if (wasVideo)
        {
            Dispatcher.BeginInvoke(() => _services.Shell.ReattachDesktopLayers());
        }
        else if (!_diagWrittenOnce)
        {
            WriteWallpaperDiag(_attachMode);
        }
    }

    private void LoadCustomPhotoPixels(string mediaPath)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(mediaPath);
            bmp.EndInit();
            bmp.Freeze();

            BitmapSource bgra = bmp.Format == PixelFormats.Pbgra32
                ? bmp
                : new FormatConvertedBitmap(bmp, PixelFormats.Pbgra32, null, 0.0);
            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            if (w <= 0 || h <= 0) return;

            var buf = new uint[w * h];
            int stride = w * 4;
            bgra.CopyPixels(buf, stride, 0);
            _photoPixels = buf;
            _photoW = w;
            _photoH = h;
        }
        catch
        {
            _photoPixels = null;
            _photoW = 0;
            _photoH = 0;
        }
    }

    private void StopCustomVideo()
    {
        if (!_isLoadedVideo) return;
        _isLoadedVideo = false;
        try
        {
            CustomVideoSurface.Stop();
            CustomVideoSurface.Source = null;
        }
        catch { }
    }

    private void SyncRenderLoop()
    {
        int fpsLimit = Math.Clamp(_lastState.FpsLimit, 15, 60);
        int intervalMs = Math.Max(16, (int)Math.Round(1000.0 / fpsLimit));
        _frameTimer.Interval = TimeSpan.FromMilliseconds(intervalMs);

        bool needAnim = !_isDisposed &&
                        !_isLoadedVideo &&
                        string.IsNullOrWhiteSpace(_loadedMediaPath) &&
                        _nativeHost.IsVisible &&
                        !_lastState.IsPaused &&
                        _lastState.Visibility > 0.005;

        if (needAnim && !_frameTimer.IsEnabled)
        {
            _lastTickSec = _clock.Elapsed.TotalSeconds;
            _frameTimer.Start();
        }
        else if (!needAnim && _frameTimer.IsEnabled)
        {
            DetachRenderLoop();
        }
    }

    private void DetachRenderLoop()
    {
        if (_frameTimer.IsEnabled)
        {
            _frameTimer.Stop();
        }
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        if (_isDisposed || _isLoadedVideo || !_nativeHost.IsVisible || _lastState.IsPaused || _lastState.Visibility <= 0.005)
        {
            DetachRenderLoop();
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastTickSec, 0.001, 0.15);
        _lastTickSec = now;

        double speed = Math.Clamp(_lastState.Speed, 0.1, 2.5);
        _simTime += dt * speed;
        RenderCpuFrame();
    }

    private void EnsureCpuPixelBuffer()
    {
        var disp = _services.Shell.PrimaryDisplay;
        int physW = disp.BoundsPx.Width > 0 ? (int)Math.Round(disp.BoundsPx.Width) : 1920;
        int physH = disp.BoundsPx.Height > 0 ? (int)Math.Round(disp.BoundsPx.Height) : 1080;

        double scale = Math.Clamp(_lastState.RenderScale, 0.5, 1.0);
        int scaledW = (int)Math.Round(physW * scale);
        int scaledH = (int)Math.Round(physH * scale);
        var (w, h) = OrbitWaveCpuRenderer.ComputeCpuSurfaceSize(scaledW, scaledH);

        if (_cpuPixels != null && _cpuSurfaceW == w && _cpuSurfaceH == h)
            return;

        _cpuSurfaceW = w;
        _cpuSurfaceH = h;
        _cpuPixels = new uint[w * h];
    }

    private void RenderCpuFrame()
    {
        EnsureCpuPixelBuffer();
        if (_cpuPixels == null || _cpuSurfaceW <= 0 || _cpuSurfaceH <= 0) return;

        var tokens = _lastState.ThemeTokens;
        var p = new OrbitWaveParams(
            TimeSec: _simTime,
            Brightness: (float)Math.Clamp(_lastState.Brightness, 0.15, 1.5),
            Visibility: (float)Math.Clamp(_lastState.Visibility, 0.0, 1.0),
            InteractiveMouse: _lastState.InteractiveMouse,
            PointerX: _pointerX,
            PointerY: _pointerY,
            PrimaryRgb: ToVec3(tokens.Primary),
            SecondaryRgb: ToVec3(tokens.Secondary),
            SurfaceRgb: ToVec3(tokens.Surface),
            ErrorRgb: ToVec3(tokens.Error),
            EnableUiProtection: true);

        _cpuRenderer.RenderFrame(_cpuPixels, _cpuSurfaceW, _cpuSurfaceH, p);

        if (!_diagWrittenOnce)
        {
            int maxB = 0;
            for (int i = 0; i < _cpuPixels.Length; i += 64)
            {
                int b = (int)(_cpuPixels[i] & 0xFF);
                if (b > maxB) maxB = b;
            }
            _lastMaxBlue = maxB;
        }

        _nativeHost.PresentBgra32(_cpuPixels, _cpuSurfaceW, _cpuSurfaceH, highQualityStretch: false);
    }

    private static Vector3 ToVec3(Color c) => new(c.R / 255.0f, c.G / 255.0f, c.B / 255.0f);
}
