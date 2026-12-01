using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Controls;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using Color = System.Windows.Media.Color;
using Path = System.IO.Path;
using Point = System.Windows.Point;

namespace TaoView.Views;

/// <summary>
/// Zero-WebView2 native dynamic wallpaper host attached behind desktop icons via WorkerWHelper:
/// - Automatically detects hardware GPU vs No-GPU / VM / RDP:
///   - Hardware GPU: one-time in-memory compiled HLSL ps_3_0 OrbitWaveGpuEffect (~0% CPU).
///   - No-GPU / VM / RDP: dual-rate SIMD AVX2/SSE2 pure-CPU OrbitWaveCpuRenderer + locked WriteableBitmap (<0.5ms @ 1080p).
/// - Custom image / video media: native WPF Image + MediaFoundation MediaElement (0 Chromium processes).
/// - Strictly 0% CPU when paused, fullscreen occluded, or static image active.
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
    private bool _useCpuPipeline;
    private OrbitWaveGpuEffect? _gpuEffect;
    private WriteableBitmap? _cpuBitmap;
    private int _cpuSurfaceW;
    private int _cpuSurfaceH;

    private WallpaperRuntimeState _lastState;
    private bool _isDisposed;
    private bool _isLoopHooked;
    private double _simTime;
    private double _lastTickSec;
    private double _lastPresentSec = -10.0;
    private float _pointerX = 0.5f;
    private float _pointerY = 0.5f;
    private string? _loadedMediaPath;
    private bool _isLoadedVideo;

    public WallpaperWindow(ITaoViewServices services)
    {
        _services = services;
        InitializeComponent();

        _useCpuPipeline = OrbitWaveCpuRenderer.DetectNoGpuEnvironment();
        if (!_useCpuPipeline)
        {
            _gpuEffect = OrbitWaveShaderCompiler.CreateEffectOrNull();
            if (_gpuEffect == null)
            {
                _useCpuPipeline = true;
            }
        }

        RenderOptions.SetBitmapScalingMode(CpuBitmapSurface, BitmapScalingMode.Linear);
        RenderOptions.SetBitmapScalingMode(CustomPhotoSurface, BitmapScalingMode.HighQuality);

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

        Loaded += (_, _) => ApplyWallpaperModeAndRender();
        IsVisibleChanged += (_, _) => SyncRenderLoop();
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSystemSessionOrDisplayChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnSystemSessionOrDisplayChanged;
    }

    private void OnSystemSessionOrDisplayChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (_isDisposed) return;
        bool wantCpu = OrbitWaveCpuRenderer.DetectNoGpuEnvironment();
        if (!wantCpu && _gpuEffect == null)
        {
            _gpuEffect = OrbitWaveShaderCompiler.CreateEffectOrNull();
            if (_gpuEffect == null) wantCpu = true;
        }
        if (wantCpu != _useCpuPipeline)
        {
            _useCpuPipeline = wantCpu;
            ApplyWallpaperModeAndRender();
        }
    });

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = DwmGlassHelper.GetHwnd(this);
        DwmGlassHelper.SetToolWindow(hwnd, noActivate: true, clickThrough: true);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isDisposed = true;
        DetachRenderLoop();
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSystemSessionOrDisplayChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnSystemSessionOrDisplayChanged;
        _services.Shell.WallpaperStateChanged -= OnWallpaperStateChanged;
        _services.Shell.WallpaperCursorMoved -= OnWallpaperCursorMoved;
        _services.Shell.PrimaryDisplayChanged -= OnPrimaryDisplayChanged;
        _services.Config.ConfigChanged -= OnConfigChanged;

        try
        {
            CustomVideoSurface.Stop();
            CustomVideoSurface.Source = null;
        }
        catch { }

        GpuShaderQuad.Effect = null;
        _gpuEffect = null;
        CpuBitmapSurface.Source = null;
        _cpuBitmap = null;
        CustomPhotoSurface.Source = null;
        base.OnClosed(e);
    }

    private void OnPrimaryDisplayChanged(DisplayInfo info)
    {
        // Bounds are owned by ShellCoordinator + WorkerWHelper.UpdateBounds (child coords under Progman/WorkerW).
    }

    private void ApplyDisplayBounds(DisplayInfo display)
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

    private void OnConfigChanged(TaoViewConfig cfg) => Dispatcher.BeginInvoke(() =>
    {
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

        string? mediaPath = _lastState.CustomMediaPath;
        bool hasCustomMedia = !string.IsNullOrWhiteSpace(mediaPath) && File.Exists(mediaPath);

        if (hasCustomMedia)
        {
            GpuShaderQuad.Visibility = Visibility.Collapsed;
            CpuBitmapSurface.Visibility = Visibility.Collapsed;
            DetachRenderLoop();

            bool isVideo = VideoExtensions.Contains(Path.GetExtension(mediaPath!));
            if (isVideo)
            {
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

                try
                {
                    if (_lastState.IsPaused) CustomVideoSurface.Pause();
                    else CustomVideoSurface.Play();
                }
                catch { }
            }
            else
            {
                StopCustomVideo();
                CustomVideoSurface.Visibility = Visibility.Collapsed;
                CustomPhotoSurface.Visibility = Visibility.Visible;

                if (!string.Equals(_loadedMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase) || _isLoadedVideo)
                {
                    _loadedMediaPath = mediaPath;
                    _isLoadedVideo = false;
                    try
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.UriSource = new Uri(mediaPath!);
                        bmp.EndInit();
                        bmp.Freeze();
                        CustomPhotoSurface.Source = bmp;
                    }
                    catch
                    {
                        CustomPhotoSurface.Source = null;
                    }
                }
            }

            CustomPhotoSurface.Opacity = Math.Clamp(_lastState.Brightness * _lastState.Visibility, 0.0, 1.0);
            CustomVideoSurface.Opacity = Math.Clamp(_lastState.Brightness * _lastState.Visibility, 0.0, 1.0);
            return;
        }

        // Native Shader / CPU Orbit Wave mode
        StopCustomVideo();
        CustomPhotoSurface.Visibility = Visibility.Collapsed;
        CustomPhotoSurface.Source = null;
        CustomVideoSurface.Visibility = Visibility.Collapsed;
        _loadedMediaPath = null;

        if (!_useCpuPipeline && _gpuEffect != null)
        {
            CpuBitmapSurface.Visibility = Visibility.Collapsed;
            GpuShaderQuad.Effect = _gpuEffect;
            GpuShaderQuad.Visibility = Visibility.Visible;
            RenderGpuFrame();
        }
        else
        {
            GpuShaderQuad.Visibility = Visibility.Collapsed;
            GpuShaderQuad.Effect = null;
            EnsureCpuWriteableBitmap();
            CpuBitmapSurface.Visibility = Visibility.Visible;
            RenderCpuFrame();
        }

        SyncRenderLoop();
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
        bool needAnim = !_isDisposed &&
                        IsVisible &&
                        string.IsNullOrWhiteSpace(_loadedMediaPath) &&
                        !_lastState.IsPaused &&
                        _lastState.Visibility > 0.005;

        if (needAnim && !_isLoopHooked)
        {
            _isLoopHooked = true;
            _lastTickSec = _clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnFrameTick;
        }
        else if (!needAnim && _isLoopHooked)
        {
            DetachRenderLoop();
        }
    }

    private void DetachRenderLoop()
    {
        if (!_isLoopHooked) return;
        _isLoopHooked = false;
        CompositionTarget.Rendering -= OnFrameTick;
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        if (_isDisposed || !IsVisible || _lastState.IsPaused || _lastState.Visibility <= 0.005)
        {
            DetachRenderLoop();
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        int fpsLimit = Math.Clamp(_lastState.FpsLimit, 15, 120);
        double minFrameInterval = 1.0 / fpsLimit;
        if (now - _lastPresentSec < minFrameInterval * 0.85)
        {
            return;
        }

        double dt = Math.Clamp(now - _lastTickSec, 0.001, 0.15);
        _lastTickSec = now;
        _lastPresentSec = now;

        double speed = Math.Clamp(_lastState.Speed, 0.1, 2.5);
        _simTime += dt * speed;

        if (!_useCpuPipeline && _gpuEffect != null)
        {
            RenderGpuFrame();
        }
        else
        {
            RenderCpuFrame();
        }
    }

    private void RenderGpuFrame()
    {
        if (_gpuEffect == null) return;
        var tokens = _lastState.ThemeTokens;
        float bLin = (float)Math.Clamp(_lastState.Brightness / 1.5, 0.0, 1.0);
        float vLin = (float)Math.Clamp(_lastState.Visibility, 0.0, 1.0);
        float pFlag = _lastState.InteractiveMouse ? 1.0f : 0.0f;

        _gpuEffect.Time = _simTime;
        // Color.FromScRgb avoids WPF sRGB->scRGB (~2.2 gamma) darkening of linear brightness/visibility scalars
        _gpuEffect.ParamsA = Color.FromScRgb(1.0f, bLin, vLin, pFlag);
        _gpuEffect.PrimaryColor = tokens.Primary;
        _gpuEffect.SecondaryColor = tokens.Secondary;
        _gpuEffect.SurfaceColor = tokens.Surface;
        _gpuEffect.PointerState = new Point(_pointerX, _pointerY);
    }

    private void EnsureCpuWriteableBitmap()
    {
        var disp = _services.Shell.PrimaryDisplay;
        int physW = disp.BoundsPx.Width > 0 ? (int)Math.Round(disp.BoundsPx.Width) : 1920;
        int physH = disp.BoundsPx.Height > 0 ? (int)Math.Round(disp.BoundsPx.Height) : 1080;

        double scale = Math.Clamp(_lastState.RenderScale, 0.5, 1.0);
        int scaledW = (int)Math.Round(physW * scale);
        int scaledH = (int)Math.Round(physH * scale);
        var (w, h) = OrbitWaveCpuRenderer.ComputeCpuSurfaceSize(scaledW, scaledH);

        if (_cpuBitmap != null && _cpuSurfaceW == w && _cpuSurfaceH == h)
            return;

        _cpuSurfaceW = w;
        _cpuSurfaceH = h;
        _cpuBitmap = new WriteableBitmap(w, h, 96.0, 96.0, PixelFormats.Bgra32, null);
        CpuBitmapSurface.Source = _cpuBitmap;
    }

    private unsafe void RenderCpuFrame()
    {
        EnsureCpuWriteableBitmap();
        if (_cpuBitmap == null || _cpuSurfaceW <= 0 || _cpuSurfaceH <= 0) return;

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

        _cpuBitmap.Lock();
        try
        {
            var span = new Span<uint>((void*)_cpuBitmap.BackBuffer, _cpuSurfaceW * _cpuSurfaceH);
            _cpuRenderer.RenderFrame(span, _cpuSurfaceW, _cpuSurfaceH, p);
            _cpuBitmap.AddDirtyRect(new Int32Rect(0, 0, _cpuSurfaceW, _cpuSurfaceH));
        }
        finally
        {
            _cpuBitmap.Unlock();
        }
    }

    private static Vector3 ToVec3(Color c) => new(c.R / 255.0f, c.G / 255.0f, c.B / 255.0f);
}
