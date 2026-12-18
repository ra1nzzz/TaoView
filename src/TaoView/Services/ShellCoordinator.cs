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
public sealed partial class ShellCoordinator : IShellCoordinator, IDisposable
{
    private const string KeyTaskbarWorkArea = "shell.taskbar.workarea";
    private const string KeyWallpaperExit = "shell.wallpaper.exit";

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
    private readonly RuntimeScheduler _scheduler;
    private readonly bool _ownsScheduler;
    private readonly RuntimeActivityState _activityState;

    private ITaoViewServices? _services;
    private TopBarWindow? _topBarWindow;
    private DockWindow? _dockWindow;
    private WidgetsWindow? _widgetsWindow;
    private GenieOverlayWindow? _genieWindow;
    private WallpaperWindow? _wallpaperWindow;
    private SettingsWindow? _settingsWindow;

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
        : this(config, appBar, taskbar, desktopIcons, desktopLayer, workerW, windowEnumerator, genieService, trayBridge, winEvents, null, null)
    {
    }

    internal ShellCoordinator(
        IConfigService config,
        IAppBarHelper appBar,
        ITaskbarHelper taskbar,
        IDesktopIconsToggle desktopIcons,
        IDesktopLayerHelper desktopLayer,
        IWorkerWHelper workerW,
        IWindowEnumerator windowEnumerator,
        GenieService genieService,
        ITrayBridge trayBridge,
        IWinEventMonitor winEvents,
        RuntimeScheduler? scheduler,
        RuntimeActivityState? activityState)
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

        _ownsScheduler = scheduler is null;
        _scheduler = scheduler ?? new RuntimeScheduler();
        _activityState = activityState ?? new RuntimeActivityState();
        _primaryDisplay = DisplayHelper.GetPrimaryDisplay();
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
                case "topbar": cfg.TopBar.Enabled = !cfg.TopBar.Enabled; break;
                case "dock": cfg.Dock.Enabled = !cfg.Dock.Enabled; break;
                case "widgets": cfg.Widgets.Enabled = !cfg.Widgets.Enabled; break;
                case "zones": cfg.DesktopZones.EnableDesktopZones = !cfg.DesktopZones.EnableDesktopZones; break;
                case "nativeicons": cfg.DesktopZones.HideNativeDesktopIcons = !cfg.DesktopZones.HideNativeDesktopIcons; break;
                case "genie": cfg.Genie.EnableGenieAnimation = !cfg.Genie.EnableGenieAnimation; break;
                case "wallpaper": cfg.Wallpaper.Enabled = !cfg.Wallpaper.Enabled; break;
                case "taskbar": cfg.General.HideNativeTaskbar = !cfg.General.HideNativeTaskbar; break;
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
        if (ok) _config.Update(cfg => cfg.General.AutoStart = enabled);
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
            var dlg = new OpenFolderDialog { Title = "选择相册小组件要轮播的照片文件夹" };
            return dlg.ShowDialog() == true ? dlg.FolderName : null;
        }
        var fileDlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择相册小组件照片",
            Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        return fileDlg.ShowDialog() == true ? fileDlg.FileName : null;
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
        if (isPointerOver && _isDockAutoHidden) SetDockAutoHidden(false);
    }

    public void NavigateDesktopPage(int delta)
    {
        if (delta == 0) return;
        DispatchUi(() => DesktopPageNavigationRequested?.Invoke(delta));
    }

    public void RequestDesktopSearch() => DispatchUi(() => DesktopSearchRequested?.Invoke());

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
            var preservedMagic = cfg.Widgets.Cards.Where(c => c.Type == WidgetCardType.MagicWidget).ToList();
            cfg.Widgets.Cards = DefaultConfigFactory.CreateDefaultV2Cards();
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
                    (<= 9, <= 9) => MagicSize.Square8,
                    (<= 9, > 9) => MagicSize.Tall8x17,
                    (> 9, > 9) => MagicSize.Square17,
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
            _scheduler.ScheduleOnce(
                KeyTaskbarWorkArea,
                TimeSpan.FromMilliseconds(200),
                _ => DispatchUi(() =>
                {
                    _primaryDisplay = DisplayHelper.GetPrimaryDisplay();
                    PositionDockWindow(_config.Current);
                }),
                RuntimeWorkClass.Interactive);
        }

        if (cfg.DesktopZones.HideNativeDesktopIcons)
            _desktopIcons.SetNativeDesktopIconsVisible(false, _config.BackupFilePath);
        else if (_desktopIcons.IsHiddenByTaoView)
            _desktopIcons.RestoreOriginalState(_config.BackupFilePath);
    }

    private void ApplyWindowLayoutAndVisibility(TaoViewConfig cfg)
    {
        var dip = _primaryDisplay.BoundsDip;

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

        if (_dockWindow is not null)
        {
            if (cfg.Dock.Enabled)
            {
                PositionDockWindow(cfg);
                if (!_dockWindow.IsVisible) _dockWindow.Show();
            }
            else if (_dockWindow.IsVisible)
            {
                _dockWindow.Hide();
            }
        }

        if (_widgetsWindow is not null)
        {
            bool needDesktopCanvas = cfg.Widgets.Enabled || cfg.DesktopZones.EnableDesktopZones;
            _activityState.SetDesktopCanvasVisible(needDesktopCanvas);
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
            else if (_widgetsWindow.IsVisible)
            {
                _widgetsWindow.Hide();
            }
        }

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

        double dockHeight = Math.Max(144, cfg.Dock.IconSize * cfg.Dock.MagnificationScale + 68 + cfg.Dock.BottomMargin);
        double dockWidth = Math.Min(boundsDip.Width - 24, Math.Max(680, boundsDip.Width * 0.85));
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
        _scheduler.Cancel(KeyWallpaperExit);
    }

    private void BeginGracefulWallpaperDestroy()
    {
        if (_wallpaperWindow is null) { CancelWallpaperExit(); return; }

        if (string.Equals(_config.Current.Wallpaper.PresetId, WallpaperPresets.OrbitWave, StringComparison.OrdinalIgnoreCase) && !_isWallpaperExiting)
        {
            CancelWallpaperExit();
            _isWallpaperExiting = true;
            BroadcastWallpaperState();

            _scheduler.ScheduleOnce(
                KeyWallpaperExit,
                TimeSpan.FromMilliseconds(1080),
                ct =>
                {
                    if (ct.IsCancellationRequested) return;
                    DispatchUi(() =>
                    {
                        if (ct.IsCancellationRequested || _config.Current.Wallpaper.Enabled) return;
                        _isWallpaperExiting = false;
                        DestroyWallpaperWindowImmediate();
                        BroadcastStatus();
                    });
                },
                RuntimeWorkClass.Interactive);
            return;
        }

        if (!_isWallpaperExiting) DestroyWallpaperWindowImmediate();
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

    private static void DispatchUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        CancelAllShellScheduledWork();
        if (_ownsScheduler) _scheduler.Dispose();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        RestoreAllNativeStateSafe();
    }
}
