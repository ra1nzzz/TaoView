using System.Windows;
using Microsoft.Win32;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public sealed partial class ShellCoordinator
{
    private const string KeyEnvReconcile = "shell.env.reconcile";
    private const string KeyEnvEventDebounce = "shell.env.event";
    private const string KeyCursorPoll = "shell.wallpaper.cursor";
    private const string KeyReattachLayers = "shell.display.reattach";
    private const string KeyStartMenuPulse1 = "shell.startmenu.p1";
    private const string KeyStartMenuPulse2 = "shell.startmenu.p2";
    private const string KeyStartMenuPulse3 = "shell.startmenu.p3";

    private int _lastCursorX = int.MinValue;
    private int _lastCursorY = int.MinValue;
    private bool _lastCursorDown;
    private long _lastCursorChangeTickMs;
    private bool _cursorPollingActive;

    private void OnSystemWindowMoveSizeEnded(nint hwnd)
    {
        if (hwnd == 0) return;
        var cfg = _config.Current;
        if (cfg.TopBar.Enabled && cfg.TopBar.ReserveWorkArea)
        {
            int topBarPx = (int)Math.Round(cfg.TopBar.Height * _primaryDisplay.DpiScaleY);
            _windowEnumerator.EnsureWindowBelowTopBar(hwnd, _primaryDisplay, topBarPx);
        }
        RequestCoalescedEnvironmentCheck();
    }

    private void OnSystemWindowShownOrActivated(nint hwnd)
    {
        if (hwnd == 0) return;

        // 1. Instantly suppress any native taskbar re-appearance
        if (_taskbar.IsHiddenByTaoView && TaskbarHelper.IsTaskbarWindow(hwnd))
        {
            _taskbar.EnsureHiddenIfEnabled();
            return;
        }

        // 2. Float StartMenuExperienceHost cleanly above TaoView Dock using scheduled pulses
        if (_trayBridge.IsStartMenuWindow(hwnd))
        {
            _taskbar.EnsureHiddenIfEnabled();
            _trayBridge.PositionStartMenuAboveDock(hwnd, _primaryDisplay, _config.Current.Dock.BottomMargin);
            ScheduleStartMenuPulses(hwnd);
            return;
        }

        // 3. Instant TopBar fullscreen yield & titlebar clearance guard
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

        _activityState.NotifyUserInteraction();
        RequestCoalescedEnvironmentCheck();
    }

    private void ScheduleStartMenuPulses(nint hwnd)
    {
        void Pulse(CancellationToken ct)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _exitOnce) != 0) return;
            _taskbar.EnsureHiddenIfEnabled();
            _trayBridge.PositionStartMenuAboveDock(hwnd, _primaryDisplay, _config.Current.Dock.BottomMargin);
        }

        _scheduler.ScheduleOnce(KeyStartMenuPulse1, TimeSpan.FromMilliseconds(35), Pulse, RuntimeWorkClass.Interactive);
        _scheduler.ScheduleOnce(KeyStartMenuPulse2, TimeSpan.FromMilliseconds(125), Pulse, RuntimeWorkClass.Interactive);
        _scheduler.ScheduleOnce(KeyStartMenuPulse3, TimeSpan.FromMilliseconds(305), Pulse, RuntimeWorkClass.Interactive);
    }

    private void RequestCoalescedEnvironmentCheck()
    {
        if (Volatile.Read(ref _exitOnce) != 0 || _isSessionLocked || _isSystemSuspended) return;
        _scheduler.ScheduleDebounce(
            KeyEnvEventDebounce,
            TimeSpan.FromMilliseconds(120),
            _ => CheckDesktopEnvironment(),
            RuntimeWorkClass.Interactive,
            maxWait: TimeSpan.FromMilliseconds(350));
    }

    private void ScheduleEnvironmentReconciliation(int initialDelayMs = -1)
    {
        if (Volatile.Read(ref _exitOnce) != 0 || _isSessionLocked || _isSystemSuspended)
        {
            _scheduler.Cancel(KeyEnvReconcile);
            return;
        }

        var cfg = _config.Current;
        bool needsFrequentCheck =
            (cfg.Dock.Enabled && cfg.Dock.AutoHideMode == DockAutoHideMode.OnOverlap)
            || cfg.Wallpaper.Enabled
            || cfg.General.HideNativeTaskbar;

        int periodMs = !needsFrequentCheck
            ? 30_000
            : (_isFullscreen ? 8_000 : 4_000);

        int dueMs = initialDelayMs >= 0 ? initialDelayMs : periodMs;
        _scheduler.SchedulePeriodic(
            KeyEnvReconcile,
            TimeSpan.FromMilliseconds(dueMs),
            TimeSpan.FromMilliseconds(periodMs),
            _ => CheckDesktopEnvironment(),
            RuntimeWorkClass.Recovery);
    }

    private void SyncTopBarFullscreenVisibility(TaoViewConfig cfg, bool isFullscreen)
    {
        bool shouldHideTopBar = cfg.TopBar.Enabled && cfg.General.PauseOnFullscreen && isFullscreen;
        if (shouldHideTopBar == _isTopBarHiddenForFullscreen) return;
        _isTopBarHiddenForFullscreen = shouldHideTopBar;

        DispatchUi(() =>
        {
            if (_topBarWindow is null) return;
            if (!_config.Current.TopBar.Enabled || _isTopBarHiddenForFullscreen)
            {
                if (_topBarWindow.IsVisible) _topBarWindow.Hide();
            }
            else if (!_topBarWindow.IsVisible)
            {
                _topBarWindow.Show();
            }
        });
    }

    private void CheckDesktopEnvironment()
    {
        if (Volatile.Read(ref _exitOnce) != 0 || _isSessionLocked || _isSystemSuspended) return;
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

            _activityState.SetFullscreenForeground(fullscreen);
            _activityState.SetShellOccluded(maximized);
            _activityState.SetWallpaperPaused(pauseWall);

            if (pauseWall != _wallpaperPaused || reason != _wallpaperPauseReason)
            {
                _wallpaperPaused = pauseWall;
                _wallpaperPauseReason = reason;
                UpdateCursorPollingState();
                BroadcastWallpaperState();
            }

            SyncTopBarFullscreenVisibility(cfg, fullscreen);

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
                ScheduleEnvironmentReconciliation();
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
        bool shouldPoll = Volatile.Read(ref _exitOnce) == 0 &&
                          _wallpaperWindow is not null &&
                          _config.Current.Wallpaper.Enabled &&
                          _config.Current.Wallpaper.InteractiveMouse &&
                          !_wallpaperPaused &&
                          !_isSessionLocked &&
                          !_isSystemSuspended;

        if (!shouldPoll)
        {
            _cursorPollingActive = false;
            _scheduler.Cancel(KeyCursorPoll);
            return;
        }

        if (!_cursorPollingActive)
        {
            _cursorPollingActive = true;
            _lastCursorChangeTickMs = Environment.TickCount64;
            _scheduler.ScheduleOnce(KeyCursorPoll, TimeSpan.FromMilliseconds(33), PollWallpaperCursor, RuntimeWorkClass.VisualSampling);
        }
    }

    private void PollWallpaperCursor(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !_cursorPollingActive || _wallpaperWindow is null || _wallpaperPaused)
        {
            _cursorPollingActive = false;
            return;
        }

        if (GetCursorPos(out POINT pt))
        {
            var b = _primaryDisplay.BoundsPx;
            if (b.Width > 0 && b.Height > 0)
            {
                bool down = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
                long now = Environment.TickCount64;
                if (pt.X != _lastCursorX || pt.Y != _lastCursorY || down != _lastCursorDown)
                {
                    _lastCursorX = pt.X;
                    _lastCursorY = pt.Y;
                    _lastCursorDown = down;
                    _lastCursorChangeTickMs = now;

                    double nx = Math.Clamp((pt.X - b.Left) / b.Width, 0.0, 1.0);
                    double ny = Math.Clamp((pt.Y - b.Top) / b.Height, 0.0, 1.0);
                    DispatchUi(() => WallpaperCursorMoved?.Invoke(nx, ny, down));
                }

                // Adaptive backoff when cursor is stationary so static desktop approaches 0% CPU
                long idleMs = now - _lastCursorChangeTickMs;
                int nextDelayMs = idleMs < 600 ? 33 : (idleMs < 3000 ? 150 : 500);
                if (_cursorPollingActive && !ct.IsCancellationRequested)
                {
                    _scheduler.ScheduleOnce(KeyCursorPoll, TimeSpan.FromMilliseconds(nextDelayMs), PollWallpaperCursor, RuntimeWorkClass.VisualSampling);
                }
                return;
            }
        }

        if (_cursorPollingActive && !ct.IsCancellationRequested)
        {
            _scheduler.ScheduleOnce(KeyCursorPoll, TimeSpan.FromMilliseconds(150), PollWallpaperCursor, RuntimeWorkClass.VisualSampling);
        }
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
                _activityState.SetSessionLocked(true);
                ScheduleEnvironmentReconciliation();
                SyncWallpaperLifecyclePause();
                break;

            case SessionSwitchReason.SessionUnlock:
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
                _isSessionLocked = false;
                _activityState.SetSessionLocked(false);
                Interlocked.Increment(ref _wallpaperLifecycleEpoch);
                SyncWallpaperLifecyclePause(forceBroadcast: true);
                ScheduleEnvironmentReconciliation(initialDelayMs: 250);
                if (_config.Current.Wallpaper.Enabled)
                {
                    _scheduler.ScheduleDebounce(KeyReattachLayers, TimeSpan.FromMilliseconds(400), _ => ReattachDesktopLayers(), RuntimeWorkClass.Interactive);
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
                _activityState.SetSystemSuspended(true);
                ScheduleEnvironmentReconciliation();
                SyncWallpaperLifecyclePause();
                break;

            case PowerModes.Resume:
                _isSystemSuspended = false;
                _activityState.SetSystemSuspended(false);
                Interlocked.Increment(ref _wallpaperLifecycleEpoch);
                SyncWallpaperLifecyclePause(forceBroadcast: true);
                ScheduleEnvironmentReconciliation(initialDelayMs: 300);
                if (_config.Current.Wallpaper.Enabled)
                {
                    _scheduler.ScheduleDebounce(KeyReattachLayers, TimeSpan.FromMilliseconds(450), _ => ReattachDesktopLayers(), RuntimeWorkClass.Interactive);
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
        _activityState.SetWallpaperPaused(pauseWall);
        if (changed || forceBroadcast)
        {
            UpdateCursorPollingState();
            BroadcastWallpaperState();
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _scheduler.ScheduleDebounce(KeyReattachLayers, TimeSpan.FromMilliseconds(450), _ => ReattachDesktopLayers(), RuntimeWorkClass.Interactive);
    }

    private void CancelAllShellScheduledWork()
    {
        _cursorPollingActive = false;
        _scheduler.Cancel(KeyEnvReconcile); _scheduler.Cancel(KeyEnvEventDebounce);
        _scheduler.Cancel(KeyCursorPoll); _scheduler.Cancel(KeyReattachLayers);
        _scheduler.Cancel(KeyStartMenuPulse1); _scheduler.Cancel(KeyStartMenuPulse2); _scheduler.Cancel(KeyStartMenuPulse3);
        _scheduler.Cancel(KeyStartupClearance); _scheduler.Cancel(KeyStartupAgentCli); _scheduler.Cancel(KeyStartupGenieWarm);
        _scheduler.Cancel(KeyTaskbarWorkArea); _scheduler.Cancel(KeyWallpaperExit);
    }
}
