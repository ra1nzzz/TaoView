using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public sealed partial class ShellCoordinator
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    private TaoViewConfig? _lastAppliedConfig;
    private int _configDispatchQueued;
    private uint _msgTaskbarCreated;
    private HwndSource? _topBarHwndSource;

    private void RegisterTaskbarCreatedHook(nint hwnd)
    {
        if (hwnd == 0) return;
        _msgTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        if (_msgTaskbarCreated == 0) return;

        var src = HwndSource.FromHwnd(hwnd);
        if (src is null || ReferenceEquals(_topBarHwndSource, src)) return;
        _topBarHwndSource = src;
        src.AddHook(TopBarWndProcHook);
    }

    private nint TopBarWndProcHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_msgTaskbarCreated != 0 && (uint)msg == _msgTaskbarCreated)
        {
            DispatchUi(() =>
            {
                var cfg = _config.Current;
                if (cfg.General.HideNativeTaskbar)
                {
                    _taskbar.EnsureHiddenIfEnabled();
                }
                else
                {
                    _taskbar.RestoreOriginalState(_config.BackupFilePath);
                }

                if (!cfg.DesktopZones.HideNativeDesktopIcons)
                {
                    _desktopIcons.RestoreOriginalState(_config.BackupFilePath);
                }
            });
        }
        return 0;
    }

    private void RetryPendingBackupRestore(TaoViewConfig cfg)
    {
        try
        {
            var backup = BackupStateStore.Load(_config.BackupFilePath);
            if (!cfg.General.HideNativeTaskbar && backup.OriginalTaskbarAutoHide.HasValue)
            {
                _taskbar.RestoreOriginalState(_config.BackupFilePath);
            }
            if (!cfg.DesktopZones.HideNativeDesktopIcons && backup.OriginalDesktopIconsVisible.HasValue)
            {
                _desktopIcons.RestoreOriginalState(_config.BackupFilePath);
            }
            if (!cfg.Genie.EnableGenieAnimation && backup.OriginalMinAnimate.HasValue)
            {
                _genieService.DisableAndRestore();
            }
        }
        catch { }
    }

    private void OnConfigChanged(TaoViewConfig _)
    {
        if (Interlocked.Exchange(ref _configDispatchQueued, 1) == 1)
            return;

        DispatchUi(() =>
        {
            Interlocked.Exchange(ref _configDispatchQueued, 0);
            var latest = _config.Current;
            var domains = ConfigChangeClassifier.Classify(_lastAppliedConfig, latest);
            _lastAppliedConfig = ConfigChangeClassifier.Snapshot(latest);

            if (domains == ConfigChangeDomains.None) return;

            _activityState.UpdateFromConfig(latest);

            if ((domains & ConfigChangeDomains.Theme) != 0)
            {
                ThemeManager.ApplyTheme(latest);
            }
            if ((domains & ConfigChangeDomains.NativeSystem) != 0)
            {
                ApplyNativeSystemState(latest);
                if (latest.Genie.EnableGenieAnimation) EnsureGenieWindowPrewarmed();
            }
            if ((domains & (ConfigChangeDomains.TopBar | ConfigChangeDomains.Dock |
                            ConfigChangeDomains.WidgetsLayout | ConfigChangeDomains.DesktopZones |
                            ConfigChangeDomains.Wallpaper | ConfigChangeDomains.NativeSystem)) != 0)
            {
                ApplyWindowLayoutAndVisibility(latest);
                ScheduleEnvironmentReconciliation();
            }
            if ((domains & (ConfigChangeDomains.Wallpaper | ConfigChangeDomains.Theme | ConfigChangeDomains.OrbPalette)) != 0)
            {
                UpdateCursorPollingState();
                BroadcastWallpaperState();
            }
            if ((domains & (ConfigChangeDomains.TopBar | ConfigChangeDomains.Dock |
                            ConfigChangeDomains.WidgetsLayout | ConfigChangeDomains.DesktopZones |
                            ConfigChangeDomains.Wallpaper | ConfigChangeDomains.NativeSystem |
                            ConfigChangeDomains.Other)) != 0)
            {
                BroadcastStatus();
            }
        });
    }

    /// <summary>
    /// Unconditionally restores all Windows OS state modified by TaoView (AppBar, Taskbar, Desktop Icons, Minimize Animation, WorkerW).
    /// Safe to invoke multiple times, including from crash/logoff/startup-rollback handlers.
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

        CancelAllShellScheduledWork();
        _isWallpaperExiting = false;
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

    private void RollbackStartupSafe()
    {
        CancelAllShellScheduledWork();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _config.ConfigChanged -= OnConfigChanged;
        _winEvents.WindowShown -= OnSystemWindowShownOrActivated;
        _winEvents.ForegroundChanged -= OnSystemWindowShownOrActivated;
        _winEvents.WindowMoveSizeEnded -= OnSystemWindowMoveSizeEnded;

        RestoreAllNativeStateSafe();
        DestroyWallpaperWindowImmediate();
        try { _settingsWindow?.Close(); } catch { }
        try { _genieWindow?.Close(); } catch { }
        try { _widgetsWindow?.Close(); } catch { }
        try { _dockWindow?.Close(); } catch { }
        try { _topBarWindow?.Close(); } catch { }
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
}
