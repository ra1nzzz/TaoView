namespace TaoView.Services;

internal enum RuntimeWorkClass
{
    Interactive = 0,
    VisualSampling = 1,
    BackgroundTelemetry = 2,
    FilePersistence = 3,
    Recovery = 4,
    Ipc = 5
}

/// <summary>
/// Shared monotonic deadline scheduler backed by a single cancellable one-shot timer and a min-heap.
/// Supports keyed debounce coalescing, optional max-wait caps, periodic jobs, single-flight execution
/// with trailing dirty re-runs, generation-based stale callback rejection, and bounded concurrency.
/// </summary>
internal sealed class RuntimeScheduler : IDisposable
{
    private const long MaxTimerDueMs = 2_147_483_000L;

    private readonly object _lock = new();
    private readonly Dictionary<string, ScheduledEntry> _entries = new(StringComparer.Ordinal);
    private readonly PriorityQueue<HeapNode, long> _heap = new();
    private readonly Queue<ReadyDispatch> _readyQueue = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly System.Threading.Timer _timer;
    private readonly TimeProvider? _timeProvider;
    private readonly Func<long>? _tickProvider;
    private readonly int _maxConcurrency;

    private long _armedDueTickMs = long.MaxValue;
    private int _activeExecutions;
    private bool _disposed;

    public event Action<string, Exception>? UnhandledException;

    public RuntimeScheduler(int maxConcurrency = 0, TimeProvider? timeProvider = null, Func<long>? tickProvider = null)
    {
        _maxConcurrency = maxConcurrency > 0 ? maxConcurrency : Math.Clamp(Environment.ProcessorCount, 2, 8);
        _timeProvider = timeProvider;
        _tickProvider = tickProvider;
        _timer = new System.Threading.Timer(OnTimerCallback, null, Timeout.Infinite, Timeout.Infinite);
    }

    public int PendingCount { get { lock (_lock) return _entries.Count; } }
    public int ActiveExecutionCount { get { lock (_lock) return _activeExecutions; } }
    public long CurrentTickMs => ReadMonotonicTickMs();

    public bool Contains(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        lock (_lock) return _entries.TryGetValue(key, out var e) && !e.IsCancelled;
    }

    public bool ScheduleOnce(string key, TimeSpan delay, Action<CancellationToken> callback, RuntimeWorkClass workClass = RuntimeWorkClass.BackgroundTelemetry)
        => ScheduleChecked(key, delay, TimeSpan.Zero, null, false, workClass, callback ?? throw new ArgumentNullException(nameof(callback)), null);

    public bool ScheduleOnce(string key, TimeSpan delay, Func<CancellationToken, Task> callback, RuntimeWorkClass workClass = RuntimeWorkClass.BackgroundTelemetry)
        => ScheduleChecked(key, delay, TimeSpan.Zero, null, false, workClass, null, callback ?? throw new ArgumentNullException(nameof(callback)));

    public bool ScheduleDebounce(string key, TimeSpan delay, Action<CancellationToken> callback, RuntimeWorkClass workClass = RuntimeWorkClass.FilePersistence, TimeSpan? maxWait = null)
        => ScheduleChecked(key, delay, TimeSpan.Zero, maxWait, true, workClass, callback ?? throw new ArgumentNullException(nameof(callback)), null);

    public bool ScheduleDebounce(string key, TimeSpan delay, Func<CancellationToken, Task> callback, RuntimeWorkClass workClass = RuntimeWorkClass.FilePersistence, TimeSpan? maxWait = null)
        => ScheduleChecked(key, delay, TimeSpan.Zero, maxWait, true, workClass, null, callback ?? throw new ArgumentNullException(nameof(callback)));

    public bool SchedulePeriodic(string key, TimeSpan initialDelay, TimeSpan period, Action<CancellationToken> callback, RuntimeWorkClass workClass = RuntimeWorkClass.BackgroundTelemetry)
    {
        if (period <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(period));
        return ScheduleChecked(key, initialDelay, period, null, false, workClass, callback ?? throw new ArgumentNullException(nameof(callback)), null);
    }

    public bool SchedulePeriodic(string key, TimeSpan initialDelay, TimeSpan period, Func<CancellationToken, Task> callback, RuntimeWorkClass workClass = RuntimeWorkClass.BackgroundTelemetry)
    {
        if (period <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(period));
        return ScheduleChecked(key, initialDelay, period, null, false, workClass, null, callback ?? throw new ArgumentNullException(nameof(callback)));
    }

    public bool RequestImmediate(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        List<ReadyDispatch>? toRun = null;
        lock (_lock)
        {
            if (_disposed || !_entries.TryGetValue(key, out var entry) || entry.IsCancelled) return false;
            long now = ReadMonotonicTickMs();
            if (entry.IsRunning)
            {
                entry.HasTrailingRequest = true;
                entry.TrailingDueTickMs = now;
                return true;
            }
            entry.DueTickMs = now;
            entry.FirstDebounceRequestTickMs = 0;
            PushHeapNodeLocked(entry, now);
            PumpDueLocked(now, ref toRun);
        }
        DispatchReadyList(toRun);
        return true;
    }

    public bool Cancel(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        CancellationTokenSource? ctsToCancel;
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var entry)) return false;
            MarkEntryCancelledLocked(entry);
            ctsToCancel = entry.CurrentRunCts;
            _entries.Remove(key);
        }
        if (ctsToCancel is not null)
        {
            try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { }
        }
        return true;
    }

    public void CancelAll()
    {
        List<CancellationTokenSource>? toCancel = null;
        lock (_lock)
        {
            foreach (var kv in _entries)
            {
                MarkEntryCancelledLocked(kv.Value);
                if (kv.Value.CurrentRunCts is not null) (toCancel ??= new()).Add(kv.Value.CurrentRunCts);
            }
            _entries.Clear();
            _heap.Clear();
            _readyQueue.Clear();
            _armedDueTickMs = long.MaxValue;
            if (!_disposed)
            {
                try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
            }
        }
        CancelListSafe(toCancel);
    }

    public int PumpDueNow()
    {
        List<ReadyDispatch>? toRun = null;
        lock (_lock)
        {
            if (_disposed) return 0;
            PumpDueLocked(ReadMonotonicTickMs(), ref toRun);
        }
        DispatchReadyList(toRun);
        return toRun?.Count ?? 0;
    }

    private bool ScheduleChecked(
        string key, TimeSpan delay, TimeSpan period, TimeSpan? maxWait, bool isDebounce,
        RuntimeWorkClass workClass, Action<CancellationToken>? syncCb, Func<CancellationToken, Task>? asyncCb)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        long delayMs = NormalizeMs(delay);
        long periodMs = NormalizeMs(period);
        long maxWaitMs = maxWait.HasValue ? NormalizeMs(maxWait.Value) : 0;

        List<ReadyDispatch>? toRun = null;
        lock (_lock)
        {
            if (_disposed) return false;
            long now = ReadMonotonicTickMs();
            long targetDue = SafeAdd(now, delayMs);

            if (_entries.TryGetValue(key, out var entry))
            {
                entry.WorkClass = workClass;
                entry.SyncCallback = syncCb;
                entry.AsyncCallback = asyncCb;
                entry.PeriodMs = periodMs;
                entry.IsCancelled = false;

                if (isDebounce && maxWaitMs > 0)
                {
                    if (entry.FirstDebounceRequestTickMs == 0) entry.FirstDebounceRequestTickMs = now;
                    targetDue = Math.Min(targetDue, SafeAdd(entry.FirstDebounceRequestTickMs, maxWaitMs));
                }
                else if (!isDebounce)
                {
                    entry.FirstDebounceRequestTickMs = 0;
                }

                if (entry.IsRunning)
                {
                    entry.HasTrailingRequest = true;
                    entry.TrailingDueTickMs = targetDue;
                    return true;
                }

                long prevQueuedDue = entry.QueuedDueTickMs;
                entry.DueTickMs = targetDue;
                if (entry.QueuedGeneration < 0 || targetDue != prevQueuedDue)
                {
                    PushHeapNodeLocked(entry, targetDue);
                    if (prevQueuedDue == _armedDueTickMs && targetDue > prevQueuedDue)
                        RearmNextTimerLocked(now);
                }
            }
            else
            {
                entry = new ScheduledEntry(key, workClass, syncCb, asyncCb, periodMs)
                {
                    DueTickMs = targetDue,
                    FirstDebounceRequestTickMs = isDebounce && maxWaitMs > 0 ? now : 0,
                    Generation = 1
                };
                _entries[key] = entry;
                PushHeapNodeLocked(entry, targetDue);
            }

            if (targetDue <= now) PumpDueLocked(now, ref toRun);
            else if (targetDue < _armedDueTickMs) ArmTimerLocked(targetDue, now);
        }

        DispatchReadyList(toRun);
        return true;
    }

    private void OnTimerCallback(object? state)
    {
        List<ReadyDispatch>? toRun = null;
        lock (_lock)
        {
            if (_disposed) return;
            _armedDueTickMs = long.MaxValue;
            PumpDueLocked(ReadMonotonicTickMs(), ref toRun);
        }
        DispatchReadyList(toRun);
    }

    private void PumpDueLocked(long now, ref List<ReadyDispatch>? toRun)
    {
        while (_heap.TryPeek(out var top, out long heapDue))
        {
            var entry = top.Entry;
            if (IsStaleNodeLocked(top)) { _heap.Dequeue(); continue; }
            if (heapDue > now) break;

            _heap.Dequeue();
            entry.QueuedGeneration = -1;
            entry.QueuedDueTickMs = long.MaxValue;
            if (entry.IsRunning) continue;

            if (entry.DueTickMs > now) { PushHeapNodeLocked(entry, entry.DueTickMs); continue; }

            entry.FirstDebounceRequestTickMs = 0;
            entry.IsRunning = true;
            entry.HasTrailingRequest = false;
            var runCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            entry.CurrentRunCts = runCts;
            _readyQueue.Enqueue(new ReadyDispatch(entry, runCts));
        }

        while (_activeExecutions < _maxConcurrency && _readyQueue.Count > 0)
        {
            var dispatch = _readyQueue.Dequeue();
            if (dispatch.Entry.IsCancelled || _disposed)
            {
                dispatch.Entry.IsRunning = false;
                if (ReferenceEquals(dispatch.Entry.CurrentRunCts, dispatch.RunCts)) dispatch.Entry.CurrentRunCts = null;
                dispatch.RunCts.Dispose();
                continue;
            }
            _activeExecutions++;
            (toRun ??= new List<ReadyDispatch>(4)).Add(dispatch);
        }

        RearmNextTimerLocked(now);
    }

    private void RearmNextTimerLocked(long now)
    {
        if (_disposed) return;
        while (_heap.TryPeek(out var top, out long nextDue))
        {
            if (IsStaleNodeLocked(top)) { _heap.Dequeue(); continue; }
            ArmTimerLocked(nextDue, now);
            return;
        }
        if (_armedDueTickMs != long.MaxValue)
        {
            _armedDueTickMs = long.MaxValue;
            try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }
    }

    private bool IsStaleNodeLocked(HeapNode top) =>
        top.Entry.IsCancelled || top.Generation != top.Entry.QueuedGeneration
        || !_entries.TryGetValue(top.Entry.Key, out var cur) || !ReferenceEquals(cur, top.Entry);

    private void ArmTimerLocked(long dueTickMs, long now)
    {
        if (_disposed) return;
        _armedDueTickMs = dueTickMs;
        try { _timer.Change(Math.Clamp(dueTickMs - now, 0, MaxTimerDueMs), Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    private void PushHeapNodeLocked(ScheduledEntry entry, long dueTickMs)
    {
        long gen = ++entry.Generation;
        entry.QueuedGeneration = gen;
        entry.QueuedDueTickMs = dueTickMs;
        _heap.Enqueue(new HeapNode(entry, gen), dueTickMs);

        if (_heap.Count <= (_entries.Count << 2) + 64) return;
        _heap.Clear();
        foreach (var kv in _entries)
        {
            var e = kv.Value;
            if (!e.IsCancelled && !e.IsRunning && e.QueuedGeneration >= 0)
            {
                long g = ++e.Generation;
                e.QueuedGeneration = g;
                e.QueuedDueTickMs = e.DueTickMs;
                _heap.Enqueue(new HeapNode(e, g), e.DueTickMs);
            }
        }
    }

    private void DispatchReadyList(List<ReadyDispatch>? toRun)
    {
        if (toRun is null || toRun.Count == 0) return;
        for (int i = 0; i < toRun.Count; i++)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                var (scheduler, item) = state;
                _ = scheduler.ExecuteEntryAsync(item.Entry, item.RunCts);
            }, (this, toRun[i]), preferLocal: false);
        }
    }

    private async Task ExecuteEntryAsync(ScheduledEntry entry, CancellationTokenSource runCts)
    {
        var token = runCts.Token;
        Action<CancellationToken>? syncCb;
        Func<CancellationToken, Task>? asyncCb;
        lock (_lock) { syncCb = entry.SyncCallback; asyncCb = entry.AsyncCallback; }

        try
        {
            if (!token.IsCancellationRequested)
            {
                if (syncCb is not null) syncCb(token);
                else if (asyncCb is not null) await asyncCb(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { UnhandledException?.Invoke(entry.Key, ex); }
        finally
        {
            List<ReadyDispatch>? followUp = null;
            lock (_lock)
            {
                _activeExecutions--;
                entry.IsRunning = false;
                if (ReferenceEquals(entry.CurrentRunCts, runCts)) entry.CurrentRunCts = null;

                long now = ReadMonotonicTickMs();
                if (!_disposed && !entry.IsCancelled &&
                    _entries.TryGetValue(entry.Key, out var cur) && ReferenceEquals(cur, entry))
                {
                    if (entry.HasTrailingRequest)
                    {
                        entry.HasTrailingRequest = false;
                        entry.DueTickMs = entry.TrailingDueTickMs;
                        PushHeapNodeLocked(entry, entry.DueTickMs);
                    }
                    else if (entry.PeriodMs > 0)
                    {
                        entry.DueTickMs = SafeAdd(now, entry.PeriodMs);
                        PushHeapNodeLocked(entry, entry.DueTickMs);
                    }
                    else
                    {
                        _entries.Remove(entry.Key);
                    }
                }
                if (!_disposed) PumpDueLocked(now, ref followUp);
            }
            runCts.Dispose();
            DispatchReadyList(followUp);
        }
    }

    private long ReadMonotonicTickMs()
    {
        if (_tickProvider is not null) return _tickProvider();
        if (_timeProvider is null) return Environment.TickCount64;
        long freq = _timeProvider.TimestampFrequency;
        return freq <= 0 ? Environment.TickCount64 : (long)(_timeProvider.GetTimestamp() * 1000.0 / freq);
    }

    private static void MarkEntryCancelledLocked(ScheduledEntry entry)
    {
        entry.IsCancelled = true;
        entry.HasTrailingRequest = false;
        entry.Generation++;
        entry.QueuedGeneration = -1;
        entry.QueuedDueTickMs = long.MaxValue;
    }

    private static long NormalizeMs(TimeSpan span) =>
        span <= TimeSpan.Zero ? 0 : (span.TotalMilliseconds >= MaxTimerDueMs ? MaxTimerDueMs : (long)span.TotalMilliseconds);

    private static long SafeAdd(long ticks, long delta) =>
        delta <= 0 ? ticks : (long.MaxValue - ticks <= delta ? long.MaxValue : ticks + delta);

    private static void CancelListSafe(List<CancellationTokenSource>? list)
    {
        if (list is null) return;
        for (int i = 0; i < list.Count; i++)
        {
            try { list[i].Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        List<CancellationTokenSource>? toCancel = null;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _armedDueTickMs = long.MaxValue;
            foreach (var kv in _entries)
            {
                MarkEntryCancelledLocked(kv.Value);
                if (kv.Value.CurrentRunCts is not null) (toCancel ??= new()).Add(kv.Value.CurrentRunCts);
            }
            _entries.Clear();
            _heap.Clear();
            while (_readyQueue.Count > 0) _readyQueue.Dequeue().RunCts.Dispose();
        }
        _timer.Dispose();
        try { _disposeCts.Cancel(); } catch { }
        CancelListSafe(toCancel);
        _disposeCts.Dispose();
    }

    private readonly record struct HeapNode(ScheduledEntry Entry, long Generation);
    private readonly record struct ReadyDispatch(ScheduledEntry Entry, CancellationTokenSource RunCts);

    private sealed class ScheduledEntry(
        string key, RuntimeWorkClass workClass, Action<CancellationToken>? syncCb,
        Func<CancellationToken, Task>? asyncCb, long periodMs)
    {
        public string Key { get; } = key;
        public RuntimeWorkClass WorkClass { get; set; } = workClass;
        public Action<CancellationToken>? SyncCallback { get; set; } = syncCb;
        public Func<CancellationToken, Task>? AsyncCallback { get; set; } = asyncCb;
        public long PeriodMs { get; set; } = periodMs;
        public long DueTickMs { get; set; }
        public long FirstDebounceRequestTickMs { get; set; }
        public long Generation { get; set; }
        public long QueuedGeneration { get; set; } = -1;
        public long QueuedDueTickMs { get; set; } = long.MaxValue;
        public bool IsCancelled { get; set; }
        public bool IsRunning { get; set; }
        public bool HasTrailingRequest { get; set; }
        public long TrailingDueTickMs { get; set; }
        public CancellationTokenSource? CurrentRunCts { get; set; }
    }
}
