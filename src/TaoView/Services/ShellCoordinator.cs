using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using TaoView.Models;
using TaoView.Native;
using TaoView.Views;

namespace TaoView.Services;

/// <summary>
/// Orchestrates all TaoView windows, native desktop hooks (AppBar, Taskbar, DesktopIcons, DesktopLayer, WorkerW),
/// fullscreen/overlap detection, multi-monitor / 1080p <-> GameViewer 4K switching, and guaranteed safe restore.
/// </summary>
public sealed class ShellCoordinator : IShellCoordinator, IDisposable
{
    private readonly IConfigService _config;
    private readonly IAppBarHelper _appBar;
    private readonly ITaskbarHelper _taskbar;
    private readonly IDesktopIconsToggle _desktopIcons;
    private readonly IDesktopLayerHelper _desktopLayer;
    private readonly IWorkerWHelper _workerW;
    private readonly IWindowEnumerator _windowEnumerator;
    private readonly GenieService _genieService;
    private readonly ITrayBridge _trayBridge;
    private readonly IWinEventMonitor _winEvents;

    private ITaoViewServices? _services;
    private TopBarWindow? _topBarWindow;
    private DockWindow? _dockWindow;
    private WidgetsWindow? _widgetsWindow;
    private GenieOverlayWindow? _genieWindow;
    private WallpaperWindow? _wallpaperWindow;
    private SettingsWindow? _settingsWindow;

    private readonly System.Threading.Timer _envTimer;
    private readonly System.Threading.Timer _cursorTimer;

    private DisplayInfo _primaryDisplay;
    private nint _dockHwnd;
    private bool _isFullscreen;
    private bool _isMaximized;
    private bool _isDockPointerOver;
    private bool _isDockAutoHidden;
    private bool _isTopBarHiddenForFullscreen;
    private bool _wallpaperPaused;
    private string? _wallpaperPauseReason;
    private bool _isSessionLocked;
    private bool _isSystemSuspended;
    private bool _isWallpaperExiting;
    private int _wallpaperLifecycleEpoch;
    private CancellationTokenSource? _wallpaperExitCts;
    private int _exitOnce;

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private const int VK_LBUTTON = 0x01;

    public DisplayInfo PrimaryDisplay => _primaryDisplay;
    public bool IsDockAutoHidden => _isDockAutoHidden;

    public event Action<AppRuntimeStatus>? StatusChanged;
    public event Action<WallpaperRuntimeState>? WallpaperStateChanged;
    public event Action<DisplayInfo>? PrimaryDisplayChanged;
    public event Action<bool>? DockAutoHideChanged;
    public event Action<double, double, bool>? WallpaperCursorMoved;
    public event Action<int>? DesktopPageNavigationRequested;
    public event Action? DesktopSearchRequested;
    public event Action<MagicStudioLaunchRequest>? MagicStudioRequested;

    public ShellCoordinator(
        IConfigService config,
        IAppBarHelper appBar,
        ITaskbarHelper taskbar,
        IDesktopIconsToggle desktopIcons,
        IDesktopLayerHelper desktopLayer,
        IWorkerWHelper workerW,
        IWindowEnumerator windowEnumerator,
        GenieService genieService,
        ITrayBridge trayBridge,
        IWinEventMonitor winEvents)
    {
        _config = config;
        _appBar = appBar;
        _taskbar = taskbar;
        _desktopIcons = desktopIcons;
        _desktopLayer = desktopLayer;
        _workerW = workerW;
        _windowEnumerator = windowEnumerator;
        _genieService = genieService;
        _trayBridge = trayBridge;
        _winEvents = winEvents;

        _primaryDisplay = DisplayHelper.GetPrimaryDisplay();
        _envTimer = new System.Threading.Timer(_ => CheckDesktopEnvironment(), null, Timeout.Infinite, Timeout.Infinite);
        _cursorTimer = new System.Threading.Timer(_ => PollWallpaperCursor(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Initialize(ITaoViewServices services)
    {
        _services = services;
        _config.ConfigChanged += OnConfigChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _winEvents.WindowShown += OnSystemWindowShownOrActivated;
        _winEvents.ForegroundChanged += OnSystemWindowShownOrActivated;
        _winEvents.WindowMoveSizeEnded += OnSystemWindowMoveSizeEnded;

        // Apply active theme tokens BEFORE creating WPF windows so Static/Dynamic resources start aligned
        ThemeManager.ApplyTheme(_config.Current);

        // Apply native toggles safely
        ApplyNativeSystemState(_config.Current);

        // Create core native WPF windows
        EnsureCoreWindowsCreated();
        ApplyWindowLayoutAndVisibility(_config.Current);

        // One-time safe sweep so apps already sitting at y=0 before TaoView started get their titlebar cleared below TopBar
        Task.Delay(350).ContinueWith(_ => EnforceTopBarTitlebarClearanceAll());

        // Pre-warm Agent CLI engine detection quietly in background so Magic Panel / Creator Card are ready immediately
        Task.Delay(1200).ContinueWith(_ =>
        {
            try
            {
                var svc = _services;
                if (svc is not null) _ = svc.AgentClis.DetectAsync(forceRefresh: false);
            }
            catch { }
        });

        // Start lightweight monitoring timers
        _envTimer.Change(1200, 1500);
        UpdateCursorPollingState();
        BroadcastStatus();
    }

    private void OnSystemWindowMoveSizeEnded(nint hwnd)
    {
        if (hwnd == 0) return;
        var cfg = _config.Current;
        if (!cfg.TopBar.Enabled || !cfg.TopBar.ReserveWorkArea) return;

        int topBarPx = (int)Math.Round(cfg.TopBar.Height * _primaryDisplay.DpiScaleY);
        _windowEnumerator.EnsureWindowBelowTopBar(hwnd, _primaryDisplay, topBarPx);
    }

    private void OnSystemWindowShownOrActivated(nint hwnd)
    {
        if (hwnd == 0) return;

        // 1. Instantly suppress any native taskbar re-appearance (e.g. Win key, mouse bottom edge, tray invoke)
        if (_taskbar.IsHiddenByTaoView && TaskbarHelper.IsTaskbarWindow(hwnd))
        {
            _taskbar.EnsureHiddenIfEnabled();
            return;
        }

        // 2. Float StartMenuExperienceHost cleanly above TaoView Dock (works for both Dock button and physical Win key!)
        if (_trayBridge.IsStartMenuWindow(hwnd))
        {
            _taskbar.EnsureHiddenIfEnabled();
            var display = _primaryDisplay;
            int margin = _config.Current.Dock.BottomMargin;
            _trayBridge.PositionStartMenuAboveDock(hwnd, display, margin);

            Task.Run(() =>
            {
                int[] pulses = { 35, 90, 180 };
                foreach (int ms in pulses)
                {
                    Thread.Sleep(ms);
                    _taskbar.EnsureHiddenIfEnabled();
                    _trayBridge.PositionStartMenuAboveDock(hwnd, _primaryDisplay, _config.Current.Dock.BottomMargin);
                }
            });
            return;
        }

        // 3. Instant TopBar fullscreen/Remote-Desktop yield & titlebar clearance guard (no 1.5s timer lag!)
        var cfg = _config.Current;
        if (cfg.TopBar.Enabled)
        {
            bool fullscreenNow = _windowEnumerator.IsForegroundFullscreen(_primaryDisplay);
            SyncTopBarFullscreenVisibility(cfg, fullscreenNow);

            if (!fullscreenNow && cfg.TopBar.ReserveWorkArea)
            {
                int topBarPx = (int)Math.Round(cfg.TopBar.Height * _primaryDisplay.DpiScaleY);
                _windowEnumerator.EnsureWindowBelowTopBar(hwnd, _primaryDisplay, topBarPx);
            }
        }
    }

    private void EnforceTopBarTitlebarClearanceAll()
    {
        try
        {
            var cfg = _config.Current;
            if (!cfg.TopBar.Enabled || !cfg.TopBar.ReserveWorkArea) return;
            int topBarPx = (int)Math.Round(cfg.TopBar.Height * _primaryDisplay.DpiScaleY);
            _windowEnumerator.EnsureAllVisibleWindowsBelowTopBar(_primaryDisplay, topBarPx);
        }
        catch { }
    }

    private void SyncTopBarFullscreenVisibility(TaoViewConfig cfg, bool isFullscreen)
    {
        bool shouldHideTopBar = cfg.TopBar.Enabled && cfg.General.PauseOnFullscreen && isFullscreen;
        if (shouldHideTopBar == _isTopBarHiddenForFullscreen) return;
        _isTopBarHiddenForFullscreen = shouldHideTopBar;

        DispatchUi(() =>
        {
            if (_topBarWindow is null) return;
            if (!_config.Current.TopBar.Enabled)
            {
                if (_topBarWindow.IsVisible) _topBarWindow.Hide();
                return;
            }

            if (_isTopBarHiddenForFullscreen)
            {
                if (_topBarWindow.IsVisible) _topBarWindow.Hide();
            }
            else
            {
                if (!_topBarWindow.IsVisible) _topBarWindow.Show();
            }
        });
    }

    public AppRuntimeStatus GetStatus()
    {
        double ramMb = 0;
        try
        {
            using var proc = Process.GetCurrentProcess();
            ramMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
        }
        catch { }

        return new AppRuntimeStatus
        {
            ProductName = "TaoView",
            Version = AppVersionInfo.CurrentVersion,
            IsAppBarRegistered = _appBar.IsRegistered,
            IsNativeTaskbarHidden = _taskbar.IsHiddenByTaoView,
            IsNativeDesktopIconsHidden = _desktopIcons.IsHiddenByTaoView,
            IsWorkerWAttached = _workerW.IsAttached,
            WorkerWMode = _workerW.AttachedMode,
            IsGenieActive = _genieService.IsActive,
            IsFullscreenDetected = _isFullscreen,
            IsMaximizedDetected = _isMaximized,
            IsWallpaperRunning = _wallpaperWindow is not null,
            WorkingSetMb = ramMb,
            Displays = DisplayHelper.GetAllDisplays()
        };
    }

    public void OpenSettings(SettingsTab tab = SettingsTab.General)
    {
        if (_services is null) return;
        DispatchUi(() =>
        {
            if (_settingsWindow is null || !_settingsWindow.IsLoaded)
            {
                _settingsWindow = new SettingsWindow(_services, tab);
                try
                {
                    _settingsWindow.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(
                        new Uri("pack://application:,,,/Assets/branding/taoview.ico", UriKind.Absolute));
                }
                catch { }
                _settingsWindow.Closed += (_, _) => _settingsWindow = null;
                _settingsWindow.Show();
                BringSettingsToFront(_settingsWindow);
            }
            else
            {
                _settingsWindow.SelectTab(tab);
                if (_settingsWindow.WindowState == WindowState.Minimized)
                    _settingsWindow.WindowState = WindowState.Normal;
                BringSettingsToFront(_settingsWindow);
            }
        });
    }

    private static void BringSettingsToFront(Window window)
    {
        // TopBar/Dock are WS_EX_NOACTIVATE, so Windows Foreground Lock can place a newly shown window
        // behind maximized apps. Pulsing Topmost guarantees Settings surfaces cleanly to the foreground.
        window.Topmost = true;
        window.Activate();
        window.Focus();
        window.Topmost = false;
    }

    public void OpenMagicStudio(Guid? editWidgetId = null, string? initialPrompt = null, MagicSurface? initialSurface = null)
    {
        var req = new MagicStudioLaunchRequest(editWidgetId, initialPrompt, initialSurface);
        DispatchUi(() => MagicStudioRequested?.Invoke(req));
    }

    public void ToggleModule(string moduleName)
    {
        _config.Update(cfg =>
        {
            switch (moduleName.ToLowerInvariant())
            {
                case "topbar":
                    cfg.TopBar.Enabled = !cfg.TopBar.Enabled;
                    break;
                case "dock":
                    cfg.Dock.Enabled = !cfg.Dock.Enabled;
                    break;
                case "widgets":
                    cfg.Widgets.Enabled = !cfg.Widgets.Enabled;
                    break;
                case "zones":
                    cfg.DesktopZones.EnableDesktopZones = !cfg.DesktopZones.EnableDesktopZones;
                    break;
                case "nativeicons":
                    cfg.DesktopZones.HideNativeDesktopIcons = !cfg.DesktopZones.HideNativeDesktopIcons;
                    break;
                case "genie":
                    cfg.Genie.EnableGenieAnimation = !cfg.Genie.EnableGenieAnimation;
                    break;
                case "wallpaper":
                    cfg.Wallpaper.Enabled = !cfg.Wallpaper.Enabled;
                    break;
                case "taskbar":
                    cfg.General.HideNativeTaskbar = !cfg.General.HideNativeTaskbar;
                    break;
            }
        });
    }

    public void ReattachDesktopLayers()
    {
        if (Volatile.Read(ref _exitOnce) != 0) return;
        DispatchUi(() =>
        {
            if (Volatile.Read(ref _exitOnce) != 0) return;
            _primaryDisplay = DisplayHelper.GetPrimaryDisplay();
            PrimaryDisplayChanged?.Invoke(_primaryDisplay);

            var cfg = _config.Current;
            ApplyWindowLayoutAndVisibility(cfg);

            if (_widgetsWindow is not null && _widgetsWindow.IsVisible)
            {
                _desktopLayer.AttachToDesktopLayer(_widgetsWindow);
            }

            if (_wallpaperWindow is not null && cfg.Wallpaper.Enabled)
            {
                _wallpaperWindow.UpdateNativeBounds(_primaryDisplay);
                nint hwnd = _wallpaperWindow.IsUsingVideoSurface
                    ? DwmGlassHelper.GetHwnd(_wallpaperWindow)
                    : _wallpaperWindow.NativeHostHwnd;
                if (hwnd != 0)
                {
                    _workerW.AttachWallpaperWindow(hwnd, _primaryDisplay);
                    _wallpaperWindow.OnHostAttached(_workerW.AttachedMode);
                }
            }

            BroadcastStatus();
        });
    }

    public bool SetAutoStart(bool enabled)
    {
        bool ok = AutoStartService.SetEnabled(enabled);
        if (ok)
        {
            _config.Update(cfg => cfg.General.AutoStart = enabled);
        }
        return ok;
    }

    public string? PickWallpaperMediaFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择动态壁纸文件（视频/图片）",
            Filter = "壁纸媒体 (*.mp4;*.webm;*.mov;*.png;*.jpg;*.jpeg;*.bmp)|*.mp4;*.webm;*.mov;*.png;*.jpg;*.jpeg;*.bmp|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() != true) return null;

        _config.Update(cfg =>
        {
            cfg.Wallpaper.CustomMediaPath = dlg.FileName;
            cfg.Wallpaper.PresetId = "custom";
        });
        return dlg.FileName;
    }

    public string? PickAlbumImageOrFolder(bool pickFolder)
    {
        if (pickFolder)
        {
            var dlg = new OpenFolderDialog
            {
                Title = "选择相册小组件要轮播的照片文件夹"
            };
            return dlg.ShowDialog() == true ? dlg.FolderName : null;
        }
        else
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择相册小组件照片",
                Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|所有文件 (*.*)|*.*",
                CheckFileExists = true
            };
            return dlg.ShowDialog() == true ? dlg.FileName : null;
        }
    }

    public string? PickDockAssetFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 Dock 魔法图标素材（GIF / PNG，≤4MB）",
            Filter = "动图与图标 (*.gif;*.png)|*.gif;*.png|GIF 动图 (*.gif)|*.gif|PNG 图片 (*.png)|*.png",
            CheckFileExists = true
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public void NotifyDockInteraction(bool isPointerOver)
    {
        _isDockPointerOver = isPointerOver;
        if (isPointerOver && _isDockAutoHidden)
        {
            SetDockAutoHidden(false);
        }
    }

    public void NavigateDesktopPage(int delta)
    {
        if (delta == 0) return;
        DispatchUi(() => DesktopPageNavigationRequested?.Invoke(delta));
    }

    public void RequestDesktopSearch()
    {
        DispatchUi(() => DesktopSearchRequested?.Invoke());
    }

    public void SaveCardLayout(string cardId, double x, double y, double? width = null, double? height = null)
    {
        _config.Update(cfg =>
        {
            var card = cfg.Widgets.Cards.FirstOrDefault(c => c.Id == cardId);
            if (card is null) return;
            card.X = Math.Round(x);
            card.Y = Math.Round(y);
            if (width.HasValue) card.Width = Math.Max(139, Math.Round(width.Value));
            if (height.HasValue) card.Height = Math.Max(90, Math.Round(height.Value));
        });
    }

    public void SaveCardGridPosition(string cardId, int pageId, int col, int row, int? spanCols = null, int? spanRows = null)
    {
        _config.Update(cfg =>
        {
            var card = cfg.Widgets.Cards.FirstOrDefault(c => c.Id == cardId);
            if (card is null) return;
            card.PageId = Math.Max(0, pageId);
            card.Col = col;
            card.Row = Math.Max(0, row);
            if (spanCols.HasValue) card.SpanCols = Math.Clamp(spanCols.Value, 4, 40);
            if (spanRows.HasValue) card.SpanRows = Math.Clamp(spanRows.Value, 4, 30);
        });
    }

    public void ResetDesktopLayoutToDefault()
    {
        _config.Update(cfg =>
        {
            var preservedMagic = cfg.Widgets.Cards
                .Where(c => c.Type == WidgetCardType.MagicWidget)
                .ToList();

            var freshCards = DefaultConfigFactory.CreateDefaultV2Cards();
            cfg.Widgets.Cards = freshCards;
            cfg.DesktopZones.OpenGridMode = true;
            cfg.DesktopZones.IconGridPositions.Clear();
            cfg.DesktopZones.FileCards.Clear();
            cfg.DesktopZones.OverflowStoredPaths.Clear();
            cfg.DesktopZones.OverflowCardTitle = "桌面收纳";
            cfg.DesktopZones.OverflowCardPageId = 0;
            cfg.DesktopZones.OverflowCardCol = -1;
            cfg.DesktopZones.OverflowCardRow = -1;

            foreach (var mc in preservedMagic)
            {
                var size = (mc.SpanCols, mc.SpanRows) switch
                {
                    ( <= 9, <= 9) => MagicSize.Square8,
                    ( <= 9, > 9) => MagicSize.Tall8x17,
                    ( > 9, > 9) => MagicSize.Square17,
                    _ => MagicSize.Wide17x8
                };
                var (pageId, col, row, sc, sr) = TaoView.Services.Magic.MagicPlacement.FindBestSlot(cfg, _primaryDisplay, size, mc.Id);
                mc.PageId = pageId;
                mc.Col = col;
                mc.Row = row;
                mc.SpanCols = sc;
                mc.SpanRows = sr;
                cfg.Widgets.Cards.Add(mc);
            }
        });
    }

    /// <summary>
    /// Unconditionally restores all Windows OS state modified by TaoView (AppBar, Taskbar, Desktop Icons, Minimize Animation, WorkerW).
    /// Safe to invoke multiple times, including from crash/logoff handlers.
    /// </summary>
    public void RestoreAllNativeStateSafe()
    {
        try { _appBar.Unregister(); } catch { }
        try { _taskbar.RestoreOriginalState(_config.BackupFilePath); } catch { }
        try { _desktopIcons.RestoreOriginalState(_config.BackupFilePath); } catch { }
        try { _genieService.DisableAndRestore(); } catch { }
        try { _workerW.Detach(); } catch { }
        try { _desktopLayer.Detach(); } catch { }
    }

    public void SafeExitAndRestore()
    {
        if (Interlocked.Exchange(ref _exitOnce, 1) == 1) return;

        _envTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _cursorTimer.Change(Timeout.Infinite, Timeout.Infinite);
        try { _wallpaperExitCts?.Cancel(); _wallpaperExitCts?.Dispose(); _wallpaperExitCts = null; } catch { }
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _config.ConfigChanged -= OnConfigChanged;
        _winEvents.WindowShown -= OnSystemWindowShownOrActivated;
        _winEvents.ForegroundChanged -= OnSystemWindowShownOrActivated;
        _winEvents.WindowMoveSizeEnded -= OnSystemWindowMoveSizeEnded;
        _winEvents.Stop();

        RestoreAllNativeStateSafe();

        DispatchUi(() =>
        {
            DestroyWallpaperWindowImmediate();
            try { _settingsWindow?.Close(); } catch { }
            try { _genieWindow?.Close(); } catch { }
            try { _widgetsWindow?.Close(); } catch { }
            try { _dockWindow?.Close(); } catch { }
            try { _topBarWindow?.Close(); } catch { }
            System.Windows.Application.Current?.Shutdown(0);
        });
    }

    private void EnsureCoreWindowsCreated()
    {
        if (_services is null) return;

        if (_topBarWindow is null)
        {
            _topBarWindow = new TopBarWindow(_services);
            _topBarWindow.SourceInitialized += (_, _) =>
            {
                nint hwnd = DwmGlassHelper.GetHwnd(_topBarWindow);
                DwmGlassHelper.SetToolWindow(hwnd, noActivate: true);
                SyncTopBarAppBar(_config.Current);
            };
            // Support graceful shutdown via Process.CloseMainWindow() / WM_CLOSE from deploy/rollback scripts
            _topBarWindow.Closing += (_, e) =>
            {
                if (_exitOnce == 0)
                {
                    e.Cancel = true;
                    SafeExitAndRestore();
                }
            };
        }

        if (_dockWindow is null)
        {
            _dockWindow = new DockWindow(_services);
            _dockWindow.SourceInitialized += (_, _) =>
            {
                nint hwnd = DwmGlassHelper.GetHwnd(_dockWindow);
                _dockHwnd = hwnd;
                DwmGlassHelper.SetToolWindow(hwnd, noActivate: true);
            };
            _genieService.RegisterIconBoundsProvider(hwnd => _dockWindow?.GetIconBoundsScreenDip(hwnd));
        }

        if (_widgetsWindow is null)
        {
            _widgetsWindow = new WidgetsWindow(_services);
            _widgetsWindow.SourceInitialized += (_, _) =>
            {
                _desktopLayer.AttachToDesktopLayer(_widgetsWindow);
            };
        }

        if (_genieWindow is null)
        {
            _genieWindow = new GenieOverlayWindow(_services);
            _genieWindow.Left = _primaryDisplay.BoundsDip.Left;
            _genieWindow.Top = _primaryDisplay.BoundsDip.Top;
            _genieWindow.Width = 2;
            _genieWindow.Height = 2;
            _genieWindow.SourceInitialized += (_, _) =>
            {
                nint hwnd = DwmGlassHelper.GetHwnd(_genieWindow);
                DwmGlassHelper.SetToolWindow(hwnd, noActivate: true, clickThrough: true);
            };
            // Pre-warm HWND once (hidden 2x2) so the first Genie animation never hits a 50ms D3D surface init stall
            _genieWindow.PreWarmHandle();
        }
    }

    private void OnConfigChanged(TaoViewConfig _)
    {
        // GPT P1-2: Always read the latest committed _config.Current inside the UI callback
        // so an earlier queued background ConfigChanged snapshot can never overwrite a newer UI change!
        DispatchUi(() =>
        {
            var latest = _config.Current;
            ThemeManager.ApplyTheme(latest);
            ApplyNativeSystemState(latest);
            ApplyWindowLayoutAndVisibility(latest);
            UpdateCursorPollingState();
            BroadcastWallpaperState();
            BroadcastStatus();
        });
    }

    private void ApplyNativeSystemState(TaoViewConfig cfg)
    {
        bool taskbarStateChanged = false;
        if (cfg.General.HideNativeTaskbar)
        {
            if (!_taskbar.IsHiddenByTaoView)
            {
                _taskbar.SetAutoHide(true, _config.BackupFilePath);
                taskbarStateChanged = true;
            }
        }
        else if (_taskbar.IsHiddenByTaoView)
        {
            _taskbar.RestoreOriginalState(_config.BackupFilePath);
            taskbarStateChanged = true;
        }

        if (taskbarStateChanged)
        {
            // Refresh display WorkingArea after Windows applies taskbar auto-hide/restore
            Task.Delay(200).ContinueWith(_ => DispatchUi(() =>
            {
                _primaryDisplay = DisplayHelper.GetPrimaryDisplay();
                PositionDockWindow(_config.Current);
            }));
        }

        if (cfg.DesktopZones.HideNativeDesktopIcons)
            _desktopIcons.SetNativeDesktopIconsVisible(false, _config.BackupFilePath);
        else if (_desktopIcons.IsHiddenByTaoView)
            _desktopIcons.RestoreOriginalState(_config.BackupFilePath);
    }

    private void ApplyWindowLayoutAndVisibility(TaoViewConfig cfg)
    {
        var dip = _primaryDisplay.BoundsDip;

        // 1. TopBar
        if (_topBarWindow is not null)
        {
            if (cfg.TopBar.Enabled)
            {
                _topBarWindow.Left = dip.Left;
                _topBarWindow.Top = dip.Top;
                _topBarWindow.Width = dip.Width;
                _topBarWindow.Height = cfg.TopBar.Height;
                if (!_topBarWindow.IsVisible && !_isTopBarHiddenForFullscreen) _topBarWindow.Show();
                SyncTopBarAppBar(cfg);
            }
            else
            {
                _isTopBarHiddenForFullscreen = false;
                _appBar.Unregister();
                if (_topBarWindow.IsVisible) _topBarWindow.Hide();
            }
        }

        // 2. Dock
        if (_dockWindow is not null)
        {
            if (cfg.Dock.Enabled)
            {
                PositionDockWindow(cfg);
                if (!_dockWindow.IsVisible) _dockWindow.Show();
            }
            else
            {
                if (_dockWindow.IsVisible) _dockWindow.Hide();
            }
        }

        // 3. Widgets + Desktop Zones (shared desktop-layer host)
        if (_widgetsWindow is not null)
        {
            bool needDesktopCanvas = cfg.Widgets.Enabled || cfg.DesktopZones.EnableDesktopZones;
            if (needDesktopCanvas)
            {
                double topOffset = cfg.TopBar.Enabled ? cfg.TopBar.Height : 0;
                _widgetsWindow.Left = dip.Left;
                _widgetsWindow.Top = dip.Top + topOffset;
                _widgetsWindow.Width = dip.Width;
                _widgetsWindow.Height = Math.Max(200, dip.Height - topOffset);
                if (!_widgetsWindow.IsVisible)
                {
                    _widgetsWindow.Show();
                    _desktopLayer.AttachToDesktopLayer(_widgetsWindow);
                }
            }
            else
            {
                if (_widgetsWindow.IsVisible) _widgetsWindow.Hide();
            }
        }

        // 4. Genie overlay stays tightly sized to active animation union (2x2 Hidden when idle)

        // 5. Optional WebGL Wallpaper (strictly lazy create / smooth 1s exit & full destroy when off!)
        if (cfg.Wallpaper.Enabled)
        {
            CancelWallpaperExit();
            EnsureWallpaperWindowRunning();
        }
        else
        {
            BeginGracefulWallpaperDestroy();
        }
    }

    private void SyncTopBarAppBar(TaoViewConfig cfg)
    {
        if (_topBarWindow is null) return;
        nint hwnd = DwmGlassHelper.GetHwnd(_topBarWindow);
        if (hwnd == 0) return;

        if (cfg.TopBar.Enabled && cfg.TopBar.ReserveWorkArea)
        {
            int heightPx = (int)Math.Round(cfg.TopBar.Height * _primaryDisplay.DpiScaleY);
            _appBar.Register(hwnd, heightPx, _primaryDisplay);
        }
        else
        {
            _appBar.Unregister();
        }
    }

    private void PositionDockWindow(TaoViewConfig cfg)
    {
        if (_dockWindow is null) return;
        var boundsDip = _primaryDisplay.BoundsDip;
        var workDip = _primaryDisplay.WorkAreaDip;

        // Flush bottom edge of DockWindow directly to bottomAnchor (zero dead gap at screen edge so slamming
        // the cursor to Y=1079 always hits PeekTriggerStrip); DockWindow applies BottomMargin internally.
        double dockHeight = Math.Max(144, cfg.Dock.IconSize * cfg.Dock.MagnificationScale + 68 + cfg.Dock.BottomMargin);
        double dockWidth = Math.Min(boundsDip.Width - 24, Math.Max(680, boundsDip.Width * 0.85));

        // When native taskbar is visible (HideNativeTaskbar == false), anchor strictly above WorkAreaDip.Bottom
        // so TaoView Dock NEVER collides with Windows Shell_TrayWnd.
        double bottomAnchor = cfg.General.HideNativeTaskbar ? boundsDip.Bottom : workDip.Bottom;

        _dockWindow.Width = dockWidth;
        _dockWindow.Height = dockHeight;
        _dockWindow.Left = boundsDip.Left + (boundsDip.Width - dockWidth) / 2.0;
        _dockWindow.Top = bottomAnchor - dockHeight;
    }

    private void EnsureWallpaperWindowRunning()
    {
        if (_services is null) return;
        if (_wallpaperWindow is not null)
        {
            _wallpaperWindow.UpdateNativeBounds(_primaryDisplay);
            _workerW.UpdateBounds(_primaryDisplay);
            _wallpaperWindow.RepaintNow();
            BroadcastWallpaperState();
            return;
        }

        Interlocked.Increment(ref _wallpaperLifecycleEpoch);
        _wallpaperWindow = new WallpaperWindow(_services);
        _wallpaperWindow.ApplyDisplayBounds(_primaryDisplay);
        _wallpaperWindow.SourceInitialized += (_, _) =>
        {
            if (_wallpaperWindow is null || !_wallpaperWindow.IsUsingVideoSurface) return;
            nint hwnd = DwmGlassHelper.GetHwnd(_wallpaperWindow);
            if (hwnd != 0)
            {
                _workerW.AttachWallpaperWindow(hwnd, _primaryDisplay);
                _wallpaperWindow.WriteWallpaperDiag(_workerW.AttachedMode);
                BroadcastStatus();
            }
        };

        _wallpaperWindow.StartNativeHost(_primaryDisplay);
        if (!_wallpaperWindow.IsUsingVideoSurface && _wallpaperWindow.NativeHostHwnd != 0)
        {
            _workerW.AttachWallpaperWindow(_wallpaperWindow.NativeHostHwnd, _primaryDisplay);
            _wallpaperWindow.OnHostAttached(_workerW.AttachedMode);
            BroadcastStatus();
        }
        BroadcastWallpaperState();
    }

    private void CancelWallpaperExit()
    {
        _isWallpaperExiting = false;
        if (_wallpaperExitCts is null) return;
        try { _wallpaperExitCts.Cancel(); } catch { }
        try { _wallpaperExitCts.Dispose(); } catch { }
        _wallpaperExitCts = null;
    }

    private void BeginGracefulWallpaperDestroy()
    {
        if (_wallpaperWindow is null)
        {
            CancelWallpaperExit();
            return;
        }

        if (string.Equals(_config.Current.Wallpaper.PresetId, WallpaperPresets.OrbitWave, StringComparison.OrdinalIgnoreCase) && !_isWallpaperExiting)
        {
            CancelWallpaperExit();
            _isWallpaperExiting = true;
            var cts = new CancellationTokenSource();
            _wallpaperExitCts = cts;
            BroadcastWallpaperState();

            _ = Task.Delay(1080, cts.Token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                DispatchUi(() =>
                {
                    if (cts.IsCancellationRequested || _config.Current.Wallpaper.Enabled) return;
                    _isWallpaperExiting = false;
                    DestroyWallpaperWindowImmediate();
                    BroadcastStatus();
                });
            }, TaskScheduler.Default);
            return;
        }

        if (!_isWallpaperExiting)
        {
            DestroyWallpaperWindowImmediate();
        }
    }

    private void DestroyWallpaperWindowImmediate()
    {
        CancelWallpaperExit();
        if (_wallpaperWindow is null) return;
        try
        {
            _workerW.Detach();
            _wallpaperWindow.DestroyAll();
        }
        catch { }
        finally
        {
            _wallpaperWindow = null;
        }
        UpdateCursorPollingState();
    }

    private void CheckDesktopEnvironment()
    {
        try
        {
            _taskbar.EnsureHiddenIfEnabled();
            var cfg = _config.Current;
            var primary = _primaryDisplay;

            bool fullscreen = _windowEnumerator.IsForegroundFullscreen(primary);
            bool maximized = cfg.Wallpaper.Enabled && _windowEnumerator.IsAnyWindowMaximized(primary);

            var (pauseWall, reason) = ComputeWallpaperPause(cfg, fullscreen, maximized);

            bool envChanged = fullscreen != _isFullscreen || maximized != _isMaximized;
            _isFullscreen = fullscreen;
            _isMaximized = maximized;

            if (pauseWall != _wallpaperPaused || reason != _wallpaperPauseReason)
            {
                _wallpaperPaused = pauseWall;
                _wallpaperPauseReason = reason;
                UpdateCursorPollingState();
                BroadcastWallpaperState();
            }

            // Yield TopBar cleanly when a fullscreen app or Remote Desktop (mstsc) owns the top screen edge
            SyncTopBarFullscreenVisibility(cfg, fullscreen);

            // Compute Dock auto-hide
            bool shouldHideDock = false;
            if (cfg.General.PauseOnFullscreen && fullscreen)
            {
                shouldHideDock = true;
            }
            else if (!_isDockPointerOver)
            {
                shouldHideDock = cfg.Dock.AutoHideMode switch
                {
                    DockAutoHideMode.Always => true,
                    DockAutoHideMode.OnOverlap => CheckDockOverlap(cfg, primary),
                    _ => false
                };
            }

            if (shouldHideDock != _isDockAutoHidden)
            {
                SetDockAutoHidden(shouldHideDock);
            }

            if (envChanged)
            {
                BroadcastStatus();
            }
        }
        catch
        {
            // Keep monitor resilient
        }
    }

    private bool CheckDockOverlap(TaoViewConfig cfg, DisplayInfo primary)
    {
        double stripHeight = cfg.Dock.IconSize + cfg.Dock.BottomMargin + 22;
        double bottomAnchor = cfg.General.HideNativeTaskbar ? primary.BoundsDip.Bottom : primary.WorkAreaDip.Bottom;
        var dockZoneDip = new Rect(
            primary.BoundsDip.Left + primary.BoundsDip.Width * 0.15,
            bottomAnchor - stripHeight,
            primary.BoundsDip.Width * 0.70,
            stripHeight);

        return _windowEnumerator.IsAnyWindowOverlappingRect(dockZoneDip, primary, _dockHwnd);
    }

    private void SetDockAutoHidden(bool hidden)
    {
        _isDockAutoHidden = hidden;
        DispatchUi(() => DockAutoHideChanged?.Invoke(hidden));
    }

    private void UpdateCursorPollingState()
    {
        bool shouldPoll = _wallpaperWindow is not null &&
                          _config.Current.Wallpaper.Enabled &&
                          _config.Current.Wallpaper.InteractiveMouse &&
                          !_wallpaperPaused;

        _cursorTimer.Change(shouldPoll ? 33 : Timeout.Infinite, shouldPoll ? 33 : Timeout.Infinite);
    }

    private void PollWallpaperCursor()
    {
        if (_wallpaperWindow is null || _wallpaperPaused) return;
        if (!GetCursorPos(out POINT pt)) return;

        var b = _primaryDisplay.BoundsPx;
        if (b.Width <= 0 || b.Height <= 0) return;

        double nx = Math.Clamp((pt.X - b.Left) / b.Width, 0.0, 1.0);
        double ny = Math.Clamp((pt.Y - b.Top) / b.Height, 0.0, 1.0);
        bool down = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;

        DispatchUi(() => WallpaperCursorMoved?.Invoke(nx, ny, down));
    }

    private (bool Pause, string? Reason) ComputeWallpaperPause(TaoViewConfig cfg, bool fullscreen, bool maximized)
    {
        if (_isSystemSuspended) return (true, "suspend");
        if (_isSessionLocked) return (true, "session-lock");
        if (cfg.General.PauseOnFullscreen && fullscreen) return (true, "fullscreen");
        if (cfg.General.PauseOnFullscreen && maximized) return (true, "maximized");
        return (false, null);
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
            case SessionSwitchReason.ConsoleDisconnect:
            case SessionSwitchReason.RemoteDisconnect:
            case SessionSwitchReason.SessionLogoff:
                _isSessionLocked = true;
                SyncWallpaperLifecyclePause();
                break;

            case SessionSwitchReason.SessionUnlock:
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
                _isSessionLocked = false;
                Interlocked.Increment(ref _wallpaperLifecycleEpoch);
                SyncWallpaperLifecyclePause(forceBroadcast: true);
                if (_config.Current.Wallpaper.Enabled)
                {
                    Task.Delay(400).ContinueWith(_ => ReattachDesktopLayers());
                }
                break;
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Suspend:
                _isSystemSuspended = true;
                SyncWallpaperLifecyclePause();
                break;

            case PowerModes.Resume:
                _isSystemSuspended = false;
                Interlocked.Increment(ref _wallpaperLifecycleEpoch);
                SyncWallpaperLifecyclePause(forceBroadcast: true);
                if (_config.Current.Wallpaper.Enabled)
                {
                    Task.Delay(450).ContinueWith(_ => ReattachDesktopLayers());
                }
                break;
        }
    }

    private void SyncWallpaperLifecyclePause(bool forceBroadcast = false)
    {
        var cfg = _config.Current;
        var (pauseWall, reason) = ComputeWallpaperPause(cfg, _isFullscreen, _isMaximized);
        bool changed = pauseWall != _wallpaperPaused || reason != _wallpaperPauseReason;
        _wallpaperPaused = pauseWall;
        _wallpaperPauseReason = reason;
        if (changed || forceBroadcast)
        {
            UpdateCursorPollingState();
            BroadcastWallpaperState();
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // Delay slightly so Windows finishes applying 1080p <-> GameViewer 4K mode switch
        Task.Delay(450).ContinueWith(_ => ReattachDesktopLayers());
    }

    private void BroadcastWallpaperState()
    {
        var cfg = _config.Current;
        var w = cfg.Wallpaper;
        bool paused = _wallpaperPaused || _isWallpaperExiting;
        string? reason = _isWallpaperExiting ? "disabled" : _wallpaperPauseReason;
        var state = new WallpaperRuntimeState
        {
            IsPaused = paused,
            PauseReason = reason,
            PresetId = WallpaperPresets.Normalize(w.PresetId),
            CustomMediaPath = w.CustomMediaPath,
            Brightness = w.Brightness,
            Speed = w.Speed,
            RenderScale = w.RenderScale,
            FpsLimit = w.FpsLimit,
            InteractiveMouse = w.InteractiveMouse,
            Visibility = _isWallpaperExiting ? 0.0 : 1.0,
            LifecycleCommand = paused ? "exit" : "intro",
            LifecycleEpoch = Volatile.Read(ref _wallpaperLifecycleEpoch),
            Palette = TaoThemeTokens.NormalizePaletteKey(cfg.General.FluidOrbPalette),
            ThemeTokens = TaoThemeTokens.Resolve(cfg),
            ParallaxWallpaperId = w.ParallaxWallpaperId
        };
        DispatchUi(() => WallpaperStateChanged?.Invoke(state));
    }

    private void BroadcastStatus()
    {
        var status = GetStatus();
        DispatchUi(() => StatusChanged?.Invoke(status));
    }

    private static void DispatchUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        _envTimer.Dispose();
        _cursorTimer.Dispose();
        try { _wallpaperExitCts?.Cancel(); _wallpaperExitCts?.Dispose(); _wallpaperExitCts = null; } catch { }
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        RestoreAllNativeStateSafe();
    }
}
