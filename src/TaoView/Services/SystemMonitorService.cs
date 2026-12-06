using System.Diagnostics;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public sealed class SystemMonitorService : ISystemMonitorService, IDisposable
{
    private readonly IConfigService _config;
    private readonly ISystemMetricsCollector _collector;
    private readonly IWindowEnumerator _windowEnumerator;
    private readonly Func<string, string?, bool>? _capabilityLauncher;
    private readonly Func<bool>? _isFullscreenProvider;
    private readonly System.Threading.Timer _timer;
    private int _polling;
    private int _fullscreenSkipCounter;
    private int _memCleaning;
    private int _diskCleaning;

    public SystemMetrics Latest { get; private set; } = new();
    public event Action<SystemMetrics>? MetricsUpdated;

    public SystemMonitorService(
        IConfigService config,
        ISystemMetricsCollector collector,
        IWindowEnumerator windowEnumerator,
        Func<string, string?, bool>? capabilityLauncher = null,
        Func<bool>? isFullscreenProvider = null)
    {
        _config = config;
        _collector = collector;
        _windowEnumerator = windowEnumerator;
        _capabilityLauncher = capabilityLauncher;
        _isFullscreenProvider = isFullscreenProvider;
        _timer = new System.Threading.Timer(_ => PollSafe(), null, 300, 1500);
    }

    public void SetVolume(int percent)
    {
        _collector.SetVolume(percent);
        PollSafe();
    }

    public void ToggleMute()
    {
        _collector.ToggleMute();
        PollSafe();
    }

    public void ToggleIme()
    {
        _collector.ToggleIme();
        Task.Delay(120).ContinueWith(_ => PollSafe());
    }

    public int OptimizeMemory()
    {
        var res = MemoryCleaner.CleanNow();
        Task.Delay(120).ContinueWith(_ => PollSafe());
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
                PollSafe();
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
                PollSafe();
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

    private void PollSafe()
    {
        // Adaptive fullscreen backoff: skip 2/3 ticks (~4.5s cadence) while a fullscreen game/video is active
        if (_isFullscreenProvider?.Invoke() == true && (Interlocked.Increment(ref _fullscreenSkipCounter) % 3) != 0)
            return;

        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            var (title, proc, hwnd) = _windowEnumerator.GetForegroundWindowInfo();
            var snapshot = _collector.Collect(title, proc, hwnd);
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
        _timer.Dispose();
        (_collector as IDisposable)?.Dispose();
    }
}
