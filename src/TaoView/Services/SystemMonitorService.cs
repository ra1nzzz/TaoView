using System.Diagnostics;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public sealed class SystemMonitorService : ISystemMonitorService, IDisposable
{
    private const string KeyPoll = "sysmon.poll";
    private const string KeyPostAction = "sysmon.post-action";
    private const string ConsumerId = "sysmon.surface";

    private readonly IConfigService _config;
    private readonly ISystemMetricsCollector _collector;
    private readonly IWindowEnumerator _windowEnumerator;
    private readonly Func<string, string?, bool>? _capabilityLauncher;
    private readonly Func<bool>? _isFullscreenProvider;
    private readonly RuntimeScheduler _scheduler;
    private readonly bool _ownsScheduler;
    private readonly RuntimeActivityState? _activityState;

    private int _polling;
    private int _memCleaning;
    private int _diskCleaning;
    private bool _disposed;

    public SystemMetrics Latest { get; private set; } = new();
    public event Action<SystemMetrics>? MetricsUpdated;

    public SystemMonitorService(
        IConfigService config,
        ISystemMetricsCollector collector,
        IWindowEnumerator windowEnumerator,
        Func<string, string?, bool>? capabilityLauncher = null,
        Func<bool>? isFullscreenProvider = null)
        : this(config, collector, windowEnumerator, capabilityLauncher, isFullscreenProvider, null, null)
    {
    }

    internal SystemMonitorService(
        IConfigService config,
        ISystemMetricsCollector collector,
        IWindowEnumerator windowEnumerator,
        Func<string, string?, bool>? capabilityLauncher,
        Func<bool>? isFullscreenProvider,
        RuntimeScheduler? scheduler,
        RuntimeActivityState? activityState)
    {
        _config = config;
        _collector = collector;
        _windowEnumerator = windowEnumerator;
        _capabilityLauncher = capabilityLauncher;
        _isFullscreenProvider = isFullscreenProvider;
        _ownsScheduler = scheduler is null;
        _scheduler = scheduler ?? new RuntimeScheduler();
        _activityState = activityState;

        _config.ConfigChanged += OnConfigChanged;
        if (_activityState is not null)
            _activityState.StateChanged += OnActivityStateChanged;

        SyncDemandAndSchedule(initialDelayMs: 350);
    }

    public void SetVolume(int percent)
    {
        _collector.SetVolume(percent);
        PollSafe(force: true);
    }

    public void ToggleMute()
    {
        _collector.ToggleMute();
        PollSafe(force: true);
    }

    public void ToggleIme()
    {
        _collector.ToggleIme();
        _scheduler.ScheduleOnce(KeyPostAction, TimeSpan.FromMilliseconds(120), _ => PollSafe(force: true), RuntimeWorkClass.Interactive);
    }

    public int OptimizeMemory()
    {
        var res = MemoryCleaner.CleanNow();
        _scheduler.ScheduleOnce(KeyPostAction, TimeSpan.FromMilliseconds(120), _ => PollSafe(force: true), RuntimeWorkClass.Interactive);
        return (int)Math.Round(res.FreedMb);
    }

    public Task<CleanupResult> OptimizeMemoryAsync()
    {
        if (Interlocked.Exchange(ref _memCleaning, 1) == 1)
        {
            return Task.FromResult(new CleanupResult
            {
                Success = false,
                Kind = "Memory",
                SummaryText = "正在加速中…"
            });
        }

        return Task.Run(() =>
        {
            try
            {
                var result = MemoryCleaner.CleanNow();
                PollSafe(force: true);
                return result;
            }
            catch
            {
                return new CleanupResult
                {
                    Success = false,
                    Kind = "Memory",
                    SummaryText = "内存优化完成"
                };
            }
            finally
            {
                Interlocked.Exchange(ref _memCleaning, 0);
            }
        });
    }

    public Task<CleanupResult> CleanDiskAsync()
    {
        if (Interlocked.Exchange(ref _diskCleaning, 1) == 1)
        {
            return Task.FromResult(new CleanupResult
            {
                Success = false,
                Kind = "Disk",
                SummaryText = "正在清理中…"
            });
        }

        bool includeRecycleBin = _config.Current.General.CleanRecycleBinOnDiskClean;
        return Task.Run(() =>
        {
            try
            {
                var result = DiskCleaner.CleanNow(includeRecycleBin);
                _collector.InvalidateDiskCache();
                PollSafe(force: true);
                return result;
            }
            catch
            {
                return new CleanupResult
                {
                    Success = false,
                    Kind = "Disk",
                    SummaryText = "磁盘清理完成"
                };
            }
            finally
            {
                Interlocked.Exchange(ref _diskCleaning, 0);
            }
        });
    }

    public void OpenStorageSense()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:storagesense") { UseShellExecute = true });
        }
        catch { }
    }

    public void OpenSystemControl(string panel)
    {
        if (string.Equals(panel, "taskmgr", StringComparison.OrdinalIgnoreCase) &&
            _capabilityLauncher?.Invoke(ExtensionCapabilities.TaskManager, null) == true)
        {
            return;
        }

        string target = panel.ToLowerInvariant() switch
        {
            "network" => "ms-settings:network",
            "sound" => "ms-settings:sound",
            "display" => "ms-settings:display",
            "power" => "ms-settings:powersleep",
            "storage" => "ms-settings:storagesense",
            "settings" => "ms-settings:",
            "taskmgr" => "taskmgr.exe",
            "search" => "ms-search:",
            _ => "ms-settings:"
        };

        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch { }
    }

    private void OnConfigChanged(TaoViewConfig _) => SyncDemandAndSchedule();

    private void OnActivityStateChanged(RuntimeActivitySnapshot _) => SyncDemandAndSchedule();

    private RuntimeMetricDemand ComputeConfigMetricDemand(TaoViewConfig cfg)
    {
        var demand = RuntimeMetricDemand.None;
        if (cfg.TopBar.Enabled)
        {
            if (cfg.TopBar.ShowVolume || cfg.TopBar.ShowQuickPanel) demand |= RuntimeMetricDemand.Audio;
            if (cfg.TopBar.ShowNetwork || cfg.TopBar.ShowQuickPanel) demand |= RuntimeMetricDemand.Network;
            if (cfg.TopBar.ShowImeIndicator) demand |= RuntimeMetricDemand.Ime;
            if (cfg.TopBar.ShowSystemStats) demand |= RuntimeMetricDemand.Cpu | RuntimeMetricDemand.Memory;
        }

        if (cfg.Widgets.Enabled && cfg.Widgets.Cards is not null)
        {
            foreach (var card in cfg.Widgets.Cards)
            {
                if (!card.Enabled) continue;
                switch (card.Type)
                {
                    case WidgetCardType.CpuGpu:
                        demand |= RuntimeMetricDemand.Cpu | RuntimeMetricDemand.Gpu;
                        break;
                    case WidgetCardType.RamSsd:
                        demand |= RuntimeMetricDemand.Memory | RuntimeMetricDemand.Disks;
                        break;
                    case WidgetCardType.SystemMonitor:
                        demand |= RuntimeMetricDemand.Cpu | RuntimeMetricDemand.Gpu | RuntimeMetricDemand.Memory | RuntimeMetricDemand.Disks | RuntimeMetricDemand.Network;
                        break;
                }
            }
        }

        return demand;
    }

    private void SyncDemandAndSchedule(int initialDelayMs = -1)
    {
        if (_disposed) return;

        var cfg = _config.Current;
        var demand = ComputeConfigMetricDemand(cfg);
        _activityState?.SetConsumerMetricDemand(ConsumerId, demand);

        var act = _activityState?.Current;
        bool pausedByPowerOrLock = act is not null && (act.IsSystemSuspended || act.IsSessionLocked);
        bool pausedByFullscreen = act is not null
            ? (act.IsFullscreenForeground && act.PauseOnFullscreen)
            : (_isFullscreenProvider?.Invoke() == true && cfg.General.PauseOnFullscreen);

        if (demand == RuntimeMetricDemand.None || pausedByPowerOrLock || pausedByFullscreen)
        {
            _scheduler.Cancel(KeyPoll);
            return;
        }

        bool isOccluded = act?.IsShellOccluded == true;
        int periodMs = isOccluded ? 4500 : 1500;
        int dueMs = initialDelayMs >= 0 ? initialDelayMs : periodMs;

        _scheduler.SchedulePeriodic(
            KeyPoll,
            TimeSpan.FromMilliseconds(dueMs),
            TimeSpan.FromMilliseconds(periodMs),
            _ => PollSafe(force: false),
            RuntimeWorkClass.BackgroundTelemetry);
    }

    private void PollSafe(bool force)
    {
        if (_disposed) return;

        var cfg = _config.Current;
        var demand = ComputeConfigMetricDemand(cfg);
        if (!force)
        {
            var act = _activityState?.Current;
            if (demand == RuntimeMetricDemand.None) return;
            if (act is not null && (act.IsSystemSuspended || act.IsSessionLocked || (act.IsFullscreenForeground && act.PauseOnFullscreen)))
                return;
        }
        else if (demand == RuntimeMetricDemand.None)
        {
            demand = RuntimeMetricDemand.Audio | RuntimeMetricDemand.Memory | RuntimeMetricDemand.Ime;
        }

        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            var (title, proc, hwnd) = _windowEnumerator.GetForegroundWindowInfo();
            var snapshot = _collector is SystemMetricsCollector concrete
                ? concrete.Collect(title, proc, hwnd, demand)
                : _collector.Collect(title, proc, hwnd);
            Latest = snapshot;

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(() => MetricsUpdated?.Invoke(snapshot));
            }
            else
            {
                MetricsUpdated?.Invoke(snapshot);
            }
        }
        catch
        {
            // Never crash background telemetry loop
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _config.ConfigChanged -= OnConfigChanged;
        if (_activityState is not null)
        {
            _activityState.StateChanged -= OnActivityStateChanged;
            _activityState.ReleaseConsumerMetricDemand(ConsumerId);
        }
        _scheduler.Cancel(KeyPoll);
        _scheduler.Cancel(KeyPostAction);
        if (_ownsScheduler) _scheduler.Dispose();
        (_collector as IDisposable)?.Dispose();
    }
}
