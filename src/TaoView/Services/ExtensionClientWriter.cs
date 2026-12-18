using System.IO;
using System.IO.Pipes;
using System.Threading.Channels;

namespace TaoView.Services;

/// <summary>
/// Single-writer bounded outbound queue per Named Pipe client:
/// - Reliable FIFO queue (max 32 frames / 256 KiB) for JSON-RPC responses, errors, and event.intent.
/// - Single-slot latest-wins coalescing for event.contextChanged so slow clients never stall or bloat memory.
/// - Prioritized lifecycle shutdown notification with cancellation-aware completion.
/// </summary>
internal sealed class ExtensionClientWriter : IDisposable
{
    public const int MaxReliableMessages = 32;
    public const int MaxQueuedBytes = 256 * 1024;

    private readonly Stream _stream;
    private readonly NamedPipeServerStream? _pipe;
    private readonly CancellationTokenSource _cts;
    private readonly object _gate = new();
    private readonly Queue<byte[]> _reliableQueue = new(8);
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly Task _writerTask;

    private byte[]? _pendingContext;
    private byte[]? _priorityShutdown;
    private TaskCompletionSource<bool>? _shutdownSentTcs;
    private int _queuedBytes;
    private long _coalescedContextCount;
    private long _droppedCount;
    private bool _disposed;

    public int QueuedBytes
    {
        get { lock (_gate) return _queuedBytes; }
    }

    public long CoalescedContextCount => Volatile.Read(ref _coalescedContextCount);
    public long DroppedCount => Volatile.Read(ref _droppedCount);

    public ExtensionClientWriter(NamedPipeServerStream pipe, CancellationToken hostCancellationToken)
        : this((Stream)pipe, pipe, hostCancellationToken)
    {
    }

    internal ExtensionClientWriter(Stream stream, NamedPipeServerStream? pipe, CancellationToken hostCancellationToken)
    {
        _stream = stream;
        _pipe = pipe;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(hostCancellationToken);
        _writerTask = Task.Run(WriterLoopAsync);
    }

    public bool TryEnqueueReliable(byte[] utf8LineFrame) =>
        TryEnqueueReliableInternal(utf8LineFrame, countDropOnFull: true);

    private bool TryEnqueueReliableInternal(byte[] utf8LineFrame, bool countDropOnFull)
    {
        if (utf8LineFrame.Length == 0 || !IsTransportOpen())
            return false;

        lock (_gate)
        {
            if (_disposed) return false;
            if (_reliableQueue.Count >= MaxReliableMessages || _queuedBytes + utf8LineFrame.Length > MaxQueuedBytes)
            {
                if (countDropOnFull)
                    Interlocked.Increment(ref _droppedCount);
                return false;
            }

            _reliableQueue.Enqueue(utf8LineFrame);
            _queuedBytes += utf8LineFrame.Length;
        }

        _wake.Writer.TryWrite(1);
        return true;
    }

    public ValueTask<bool> EnqueueResponseAsync(byte[] utf8LineFrame, CancellationToken ct = default)
    {
        if (utf8LineFrame.Length == 0 || !IsTransportOpen())
            return ValueTask.FromResult(false);

        if (TryEnqueueReliableInternal(utf8LineFrame, countDropOnFull: false))
            return ValueTask.FromResult(true);

        return EnqueueResponseSlowAsync(utf8LineFrame, ct);
    }

    private async ValueTask<bool> EnqueueResponseSlowAsync(byte[] utf8LineFrame, CancellationToken ct)
    {
        if (utf8LineFrame.Length > MaxQueuedBytes)
        {
            Interlocked.Increment(ref _droppedCount);
            return false;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
        long deadlineMs = Environment.TickCount64 + 500;

        while (true)
        {
            TaskCompletionSource<bool> waitTcs;
            lock (_gate)
            {
                if (_disposed || !IsTransportOpen())
                {
                    Interlocked.Increment(ref _droppedCount);
                    return false;
                }

                if (_reliableQueue.Count < MaxReliableMessages &&
                    _queuedBytes + utf8LineFrame.Length <= MaxQueuedBytes)
                {
                    _reliableQueue.Enqueue(utf8LineFrame);
                    _queuedBytes += utf8LineFrame.Length;
                    _wake.Writer.TryWrite(1);
                    return true;
                }

                long remainingMs = deadlineMs - Environment.TickCount64;
                if (remainingMs <= 0)
                {
                    Interlocked.Increment(ref _droppedCount);
                    return false;
                }

                waitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _spaceWaiter ??= new Queue<TaskCompletionSource<bool>>(4);
                _spaceWaiter.Enqueue(waitTcs);
            }

            long waitMs = deadlineMs - Environment.TickCount64;
            if (waitMs <= 0)
            {
                waitTcs.TrySetCanceled();
                Interlocked.Increment(ref _droppedCount);
                return false;
            }

            bool signaled;
            try
            {
                signaled = await waitTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(waitMs), linked.Token).ConfigureAwait(false);
            }
            catch
            {
                waitTcs.TrySetCanceled();
                Interlocked.Increment(ref _droppedCount);
                return false;
            }

            if (!signaled)
            {
                Interlocked.Increment(ref _droppedCount);
                return false;
            }
        }
    }

    private Queue<TaskCompletionSource<bool>>? _spaceWaiter;

    public bool EnqueueContext(byte[] utf8LineFrame)
    {
        if (utf8LineFrame.Length == 0 || !IsTransportOpen())
            return false;

        lock (_gate)
        {
            if (_disposed) return false;
            if (_pendingContext is not null)
            {
                _queuedBytes -= _pendingContext.Length;
                Interlocked.Increment(ref _coalescedContextCount);
            }
            _pendingContext = utf8LineFrame;
            _queuedBytes += utf8LineFrame.Length;
        }

        _wake.Writer.TryWrite(1);
        return true;
    }

    public async Task SendShutdownAsync(byte[] utf8LineFrame, CancellationToken ct)
    {
        if (utf8LineFrame.Length == 0 || !IsTransportOpen())
            return;

        TaskCompletionSource<bool> tcs;
        lock (_gate)
        {
            if (_disposed) return;
            _priorityShutdown = utf8LineFrame;
            _shutdownSentTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs = _shutdownSentTcs;
        }

        _wake.Writer.TryWrite(1);
        try
        {
            await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task WriterLoopAsync()
    {
        var token = _cts.Token;
        try
        {
            while (await _wake.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (_wake.Reader.TryRead(out _)) { }

                bool wroteAny = false;
                while (TryDequeueNext(out var frame, out var shutdownTcs))
                {
                    if (!IsTransportOpen())
                    {
                        shutdownTcs?.TrySetResult(false);
                        return;
                    }

                    await _stream.WriteAsync(frame, token).ConfigureAwait(false);
                    wroteAny = true;

                    if (shutdownTcs is not null)
                    {
                        await _stream.FlushAsync(token).ConfigureAwait(false);
                        wroteAny = false;
                        shutdownTcs.TrySetResult(true);
                    }
                }

                if (wroteAny && IsTransportOpen())
                {
                    await _stream.FlushAsync(token).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // Transport closed or cancelled
        }
        finally
        {
            CompleteWaiters();
        }
    }

    private bool TryDequeueNext(out byte[] frame, out TaskCompletionSource<bool>? shutdownTcs)
    {
        lock (_gate)
        {
            if (_priorityShutdown is not null)
            {
                frame = _priorityShutdown;
                _priorityShutdown = null;
                shutdownTcs = _shutdownSentTcs;
                _shutdownSentTcs = null;
                return true;
            }

            if (_reliableQueue.Count > 0)
            {
                frame = _reliableQueue.Dequeue();
                _queuedBytes = Math.Max(0, _queuedBytes - frame.Length);
                shutdownTcs = null;
                ReleaseSpaceWaiterLocked();
                return true;
            }

            if (_pendingContext is not null)
            {
                frame = _pendingContext;
                _queuedBytes = Math.Max(0, _queuedBytes - frame.Length);
                _pendingContext = null;
                shutdownTcs = null;
                return true;
            }
        }

        frame = Array.Empty<byte>();
        shutdownTcs = null;
        return false;
    }

    private void ReleaseSpaceWaiterLocked()
    {
        if (_spaceWaiter is null) return;
        while (_spaceWaiter.Count > 0)
        {
            var waiter = _spaceWaiter.Dequeue();
            if (waiter.TrySetResult(true))
                return;
        }
    }

    private void CompleteWaiters()
    {
        lock (_gate)
        {
            _shutdownSentTcs?.TrySetResult(false);
            _shutdownSentTcs = null;
            if (_spaceWaiter is not null)
            {
                while (_spaceWaiter.Count > 0)
                    _spaceWaiter.Dequeue().TrySetResult(false);
            }
            _reliableQueue.Clear();
            _pendingContext = null;
            _priorityShutdown = null;
            _queuedBytes = 0;
        }
    }

    private bool IsTransportOpen() => !_disposed && (_pipe is null || _pipe.IsConnected);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        try { _cts.Cancel(); } catch { }
        _wake.Writer.TryComplete();
        CompleteWaiters();
        try { _cts.Dispose(); } catch { }
    }
}
