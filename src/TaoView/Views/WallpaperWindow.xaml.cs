using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using Path = System.IO.Path;

namespace TaoView.Views;

/// <summary>
/// Optional MIT WebGL dynamic wallpaper host attached behind desktop icons via core's WorkerWHelper.
/// Instantiated lazily ONLY when Config.Wallpaper.Enabled == true, and completely disposed on close/disable.
/// </summary>
public partial class WallpaperWindow : Window
{
    private readonly ITaoViewServices _services;
    private readonly Stopwatch _cursorThrottle = Stopwatch.StartNew();
    private bool _webReady;
    private bool _isDisposed;
    private WallpaperRuntimeState _lastState;

    public WallpaperWindow(ITaoViewServices services)
    {
        _services = services;
        InitializeComponent();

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

        Loaded += WallpaperWindow_Loaded;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = DwmGlassHelper.GetHwnd(this);
        DwmGlassHelper.SetToolWindow(hwnd, noActivate: true, clickThrough: true);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isDisposed = true;
        _webReady = false;
        _services.Shell.WallpaperStateChanged -= OnWallpaperStateChanged;
        _services.Shell.WallpaperCursorMoved -= OnWallpaperCursorMoved;
        _services.Shell.PrimaryDisplayChanged -= OnPrimaryDisplayChanged;
        _services.Config.ConfigChanged -= OnConfigChanged;

        try
        {
            WallpaperWebView.CoreWebView2?.ExecuteScriptAsync("window.taoWallpaper&&window.taoWallpaper.dispose();");
        }
        catch
        {
            // Ignore script errors during disposal
        }

        try
        {
            WallpaperWebView.Dispose();
        }
        catch
        {
            // Ignore disposal exceptions during shutdown
        }

        base.OnClosed(e);
    }

    private async void WallpaperWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        if (_isDisposed) return;

        try
        {
            string userDataDir = Path.Combine(_services.Config.DataDirectory, "WebView2Wallpaper");
            Directory.CreateDirectory(userDataDir);

            var options = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required --disable-background-timer-throttling");
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir, options);
            if (_isDisposed) return;

            await WallpaperWebView.EnsureCoreWebView2Async(env);
            if (_isDisposed || WallpaperWebView.CoreWebView2 == null) return;

            var core = WallpaperWebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsBuiltInErrorPageEnabled = false;

            string wallpaperDir = ResolveWallpaperDirectory();
            core.SetVirtualHostNameToFolderMapping(
                "taoview.local",
                wallpaperDir,
                CoreWebView2HostResourceAccessKind.Allow);

            core.NavigationCompleted += (_, args) =>
            {
                if (_isDisposed || !args.IsSuccess) return;
                _webReady = true;
                PushRuntimeStateToWeb(_lastState);
            };

            core.Navigate("https://taoview.local/fluid.html");
        }
        catch
        {
            // Gracefully degrade to solid dark backdrop if WebView2 runtime is missing
        }
    }

    private static string ResolveWallpaperDirectory()
    {
        string baseDir = AppContext.BaseDirectory;
        string candidate = Path.Combine(baseDir, "Assets", "wallpaper");
        if (Directory.Exists(candidate)) return candidate;

        Directory.CreateDirectory(candidate);
        return candidate;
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
        PushRuntimeStateToWeb(_lastState);
    });

    private void OnWallpaperStateChanged(WallpaperRuntimeState state) => Dispatcher.BeginInvoke(() =>
    {
        _lastState = state;
        PushRuntimeStateToWeb(state);
    });

    private void OnWallpaperCursorMoved(double nx, double ny, bool isDown)
    {
        if (!_webReady || _isDisposed || _lastState.IsPaused) return;
        if (!_services.Config.Current.Wallpaper.InteractiveMouse) return;

        // Throttle cursor bridge to ~60Hz to keep CPU overhead near zero
        if (_cursorThrottle.ElapsedMilliseconds < 16) return;
        _cursorThrottle.Restart();

        string js = string.Create(CultureInfo.InvariantCulture,
            $"window.taoWallpaper&&window.taoWallpaper.onCursor({nx:F4},{ny:F4},{(isDown ? "true" : "false")});");

        Dispatcher.BeginInvoke(() => ExecuteScriptSafe(js));
    }

    private void PushRuntimeStateToWeb(WallpaperRuntimeState state)
    {
        if (!_webReady || _isDisposed) return;

        var tokens = state.ThemeTokens;
        var payload = new
        {
            paused = state.IsPaused,
            pauseReason = state.PauseReason ?? string.Empty,
            presetId = WallpaperPresets.Normalize(state.PresetId),
            mediaUrl = ConvertMediaPathToUri(state.CustomMediaPath),
            palette = TaoThemeTokens.NormalizePaletteKey(state.Palette),
            brightness = Math.Clamp(state.Brightness, 0.2, 1.5),
            speed = Math.Clamp(state.Speed, 0.1, 2.5),
            renderScale = Math.Clamp(state.RenderScale, 0.5, 1.0),
            fpsLimit = Math.Clamp(state.FpsLimit, 15, 120),
            interactiveMouse = state.InteractiveMouse,
            visibility = Math.Clamp(state.Visibility, 0.0, 1.0),
            lifecycleEpoch = state.LifecycleEpoch,
            theme = new
            {
                primary = tokens.PrimaryRgb.ToArray(),
                secondary = tokens.SecondaryRgb.ToArray(),
                surface = tokens.SurfaceRgb.ToArray(),
                error = tokens.ErrorRgb.ToArray()
            }
        };

        string json = JsonSerializer.Serialize(payload);
        string js = $"window.taoWallpaper&&window.taoWallpaper.applyState({json});";
        ExecuteScriptSafe(js);
    }

    private static string ConvertMediaPathToUri(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return string.Empty;
        try
        {
            return new Uri(path).AbsoluteUri;
        }
        catch
        {
            return string.Empty;
        }
    }

    private async void ExecuteScriptSafe(string script)
    {
        if (_isDisposed || WallpaperWebView.CoreWebView2 == null) return;
        try
        {
            await WallpaperWebView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch
        {
            // Ignore transient navigation/disposal races
        }
    }
}
