using System.Windows.Threading;
using Microsoft.Win32;
using TaoView.Models;
using TaoView.Native;
using TaoView.Views;

namespace TaoView.Services;

public sealed partial class ShellCoordinator
{
    private const string KeyStartupClearance = "shell.startup.clearance";
    private const string KeyStartupAgentCli = "shell.startup.agent-cli";
    private const string KeyStartupGenieWarm = "shell.startup.genie-warm";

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

        var initialCfg = _config.Current;
        _activityState.UpdateFromConfig(initialCfg);

        try
        {
            // Stage 0: Apply active theme tokens BEFORE creating WPF windows so resources start aligned
            ThemeManager.ApplyTheme(initialCfg, force: true);
            _lastAppliedConfig = ConfigChangeClassifier.Snapshot(initialCfg);

            // Stage 1: Create core interactive windows BEFORE taking over OS taskbar/desktop icons
            EnsureCoreWindowsCreated(initialCfg);
            ApplyNativeSystemState(initialCfg);
            RetryPendingBackupRestore(initialCfg);
            ApplyWindowLayoutAndVisibility(initialCfg);
        }
        catch
        {
            RollbackStartupSafe();
            throw;
        }

        // First-run welcome window (deferred to background UI priority)
        if (!initialCfg.General.HasSeenWelcome)
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                try
                {
                    var welcome = new FirstRunWindow(services);
                    welcome.Show();
                    welcome.Activate();
                }
                catch { }
            }));
        }

        // Stage 2: Deferred titlebar clearance sweep & Genie HWND warm-up (off the critical startup path)
        _scheduler.ScheduleOnce(
            KeyStartupClearance,
            TimeSpan.FromMilliseconds(350),
            _ => EnforceTopBarTitlebarClearanceAll(),
            RuntimeWorkClass.Interactive);

        if (initialCfg.Genie.EnableGenieAnimation)
        {
            _scheduler.ScheduleOnce(
                KeyStartupGenieWarm,
                TimeSpan.FromMilliseconds(450),
                _ => DispatchUi(EnsureGenieWindowPrewarmed),
                RuntimeWorkClass.Interactive);
        }

        // Stage 3: Deferred optional background warm-up (Agent CLI detection)
        _scheduler.ScheduleOnce(
            KeyStartupAgentCli,
            TimeSpan.FromMilliseconds(1400),
            ct =>
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    var svc = _services;
                    if (svc is not null) _ = svc.AgentClis.DetectAsync(forceRefresh: false);
                }
                catch { }
            },
            RuntimeWorkClass.BackgroundTelemetry);

        // Start demand-driven environment reconciliation & adaptive cursor sampling
        ScheduleEnvironmentReconciliation(initialDelayMs: 900);
        UpdateCursorPollingState();
        BroadcastStatus();
    }

    private void EnsureCoreWindowsCreated(TaoViewConfig cfg)
    {
        if (_services is null) return;

        if (_topBarWindow is null)
        {
            _topBarWindow = new TopBarWindow(_services);
            _topBarWindow.SourceInitialized += (_, _) =>
            {
                nint hwnd = DwmGlassHelper.GetHwnd(_topBarWindow);
                DwmGlassHelper.SetToolWindow(hwnd, noActivate: true);
                RegisterTaskbarCreatedHook(hwnd);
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
    }

    private void EnsureGenieWindowPrewarmed()
    {
        if (_services is null || _genieWindow is not null || Volatile.Read(ref _exitOnce) != 0) return;
        if (!_config.Current.Genie.EnableGenieAnimation) return;

        _genieWindow = new GenieOverlayWindow(_services)
        {
            Left = _primaryDisplay.BoundsDip.Left,
            Top = _primaryDisplay.BoundsDip.Top,
            Width = 2,
            Height = 2
        };
        _genieWindow.SourceInitialized += (_, _) =>
        {
            nint hwnd = DwmGlassHelper.GetHwnd(_genieWindow);
            DwmGlassHelper.SetToolWindow(hwnd, noActivate: true, clickThrough: true);
        };
        _genieWindow.PreWarmHandle();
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
}
