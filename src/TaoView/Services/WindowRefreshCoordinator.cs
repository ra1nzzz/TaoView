namespace TaoView.Services;

[Flags]
internal enum WindowChangeReason
{
    None = 0,
    Foreground = 1 << 0,
    Show = 1 << 1,
    Hide = 1 << 2,
    Destroy = 1 << 3,
    Minimize = 1 << 4,
    Title = 1 << 5,
    MoveSize = 1 << 6,
    PeriodicReconcile = 1 << 7,
    ForceFull = 1 << 8
}

/// <summary>
/// Event-driven coalescing coordinator for window snapshot refreshes.
/// Enforces single-flight execution with trailing pass guarantee (zero lost forced refreshes),
/// collapses WinEvent bursts via bounded debounce + max-wait timers, and schedules one-shot
/// delayed follow-ups without Thread/Task delay calls.
/// </summary>
internal sealed class WindowRefreshCoordinator : IDisposable
{
    private const int DefaultDebounceMs = 35;
    private const int DefaultMaxWaitMs = 120;
    private const int DefaultReconcilePeriodMs = 60_000;
    private const int MaxTrackedDirtyHwnds = 256;

    private readonly Action<bool, WindowChangeReason> _refreshCallback;
    private readonly object _gate = new();
    private readonly HashSet<nint> _dirtyHwnds = new();
    private readonly System.Threading.Timer _coalesceTimer;
    private readonly System.Threading.Timer _reconcileTimer;
    private readonly List<System.Threading.Timer> _oneShotTimers = new();

    private WindowChangeReason _pendingReason;
    private bool _running;
    private bool _trailingRequested;
    private bool _trailingForce;
    private bool _coalescePending;
    private long _firstPendingTickMs;
    private bool _disposed;

    private long _totalRequests;
    private long _executedRefreshes;

    public long TotalRequests => Interlocked.Read(ref _totalRequests);
    public long ExecutedRefreshes => Interlocked.Read(ref _executedRefreshes);

    public WindowRefreshCoordinator(
        Action<bool, WindowChangeReason> refreshCallback,
        int initialDelayMs = 200,
        int reconcilePeriodMs = DefaultReconcilePeriodMs)
    {
        _refreshCallback = refreshCallback ?? throw new ArgumentNullException(nameof(refreshCallback));
        _coalesceTimer = new System.Threading.Timer(OnCoalesceTimerFired, null, Timeout.Infinite, Timeout.Infinite);
        _reconcileTimer = new System.Threading.Timer(
            OnReconcileTimerFired,
            null,
            initialDelayMs,
            reconcilePeriodMs > 0 ? reconcilePeriodMs : Timeout.Infinite);
    }

    public void RequestCoalesced(
        nint dirtyHwnd,
        WindowChangeReason reason,
        int debounceMs = DefaultDebounceMs,
        int maxWaitMs = DefaultMaxWaitMs)
    {
        Interlocked.Increment(ref _totalRequests);
        long now = Environment.TickCount64;

        lock (_gate)
        {
            if (_disposed) return;

            if (dirtyHwnd != 0 && _dirtyHwnds.Count < MaxTrackedDirtyHwnds)
                _dirtyHwnds.Add(dirtyHwnd);
            _pendingReason |= reason;

            if (_running)
            {
                _trailingRequested = true;
                if ((reason & WindowChangeReason.ForceFull) != 0)
                    _trailingForce = true;
                return;
            }

            if (!_coalescePending)
            {
                _coalescePending = true;
                _firstPendingTickMs = now;
            }

            int delay = Math.Max(0, debounceMs);
            if (maxWaitMs > 0)
            {
                long elapsed = now - _firstPendingTickMs;
                long remaining = maxWaitMs - elapsed;
                if (remaining <= 0)
                {
                    delay = 0;
                }
                else if (remaining < delay)
                {
                    delay = (int)remaining;
                }
            }

            try { _coalesceTimer.Change(delay, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }
    }

    public void ExecuteNow(bool force, WindowChangeReason reason = WindowChangeReason.None)
    {
        Interlocked.Increment(ref _totalRequests);
        if (force) reason |= WindowChangeReason.ForceFull;

        bool acquired = false;
        WindowChangeReason batchReason;
        lock (_gate)
        {
            if (_disposed) return;
            if (_running)
            {
                _trailingRequested = true;
                if (force) _trailingForce = true;
                _pendingReason |= reason;
                return;
            }

            _running = true;
            _coalescePending = false;
            try { _coalesceTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
            batchReason = _pendingReason | reason;
            _pendingReason = WindowChangeReason.None;
            _dirtyHwnds.Clear();
            acquired = true;
        }

        if (acquired)
        {
            RunSingleFlightLoop(force, batchReason);
        }
    }

    public void ScheduleDelayedRefresh(int delayMs, bool force = false)
    {
        int clamped = Math.Max(1, delayMs);
        ScheduleOnce(clamped, () => ExecuteNow(force, WindowChangeReason.None));
    }

    public void ScheduleOnce(int delayMs, Action callback)
    {
        if (callback is null) return;
        int clamped = Math.Max(0, delayMs);

        lock (_gate)
        {
            if (_disposed) return;
            System.Threading.Timer? timer = null;
            timer = new System.Threading.Timer(_ =>
            {
                if (timer is not null)
                {
                    lock (_gate)
                    {
                        _oneShotTimers.Remove(timer);
                    }
                    try { timer.Dispose(); } catch { }
                }

                if (!_disposed)
                {
                    try { callback(); } catch { }
                }
            }, null, Timeout.Infinite, Timeout.Infinite);

            _oneShotTimers.Add(timer);
            try { timer.Change(clamped, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }
    }

    private void OnCoalesceTimerFired(object? state)
    {
        ExecuteNow(force: false, WindowChangeReason.None);
    }

    private void OnReconcileTimerFired(object? state)
    {
        ExecuteNow(force: false, WindowChangeReason.PeriodicReconcile);
    }

    private void RunSingleFlightLoop(bool initialForce, WindowChangeReason initialReason)
    {
        bool currentForce = initialForce;
        WindowChangeReason currentReason = initialReason;

        while (true)
        {
            try
            {
                if (!_disposed)
                {
                    Interlocked.Increment(ref _executedRefreshes);
                    _refreshCallback(currentForce, currentReason);
                }
            }
            catch
            {
                // Keep event-driven window tracking resilient
            }

            lock (_gate)
            {
                if (_disposed || !_trailingRequested)
                {
                    _running = false;
                    return;
                }

                currentForce = _trailingForce;
                currentReason = _pendingReason;
                _trailingRequested = false;
                _trailingForce = false;
                _pendingReason = WindowChangeReason.None;
                _dirtyHwnds.Clear();
            }
        }
    }

    public void Dispose()
    {
        List<System.Threading.Timer> toDispose;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _trailingRequested = false;
            _coalescePending = false;
            _dirtyHwnds.Clear();
            toDispose = new List<System.Threading.Timer>(_oneShotTimers);
            _oneShotTimers.Clear();
        }

        try { _coalesceTimer.Dispose(); } catch { }
        try { _reconcileTimer.Dispose(); } catch { }
        for (int i = 0; i < toDispose.Count; i++)
        {
            try { toDispose[i].Dispose(); } catch { }
        }
    }
}
