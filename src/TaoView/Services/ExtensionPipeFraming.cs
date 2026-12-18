using System.Buffers;
using System.IO;

namespace TaoView.Services;

internal enum ExtensionFrameStatus
{
    Frame,
    EndOfStream,
    MessageTooLarge
}

internal readonly struct ExtensionFrameResult
{
    public ExtensionFrameStatus Status { get; }
    public ReadOnlyMemory<byte> Payload { get; }

    public ExtensionFrameResult(ExtensionFrameStatus status, ReadOnlyMemory<byte> payload = default)
    {
        Status = status;
        Payload = payload;
    }
}

/// <summary>
/// Bounded, pooled UTF-8 newline-delimited frame reader for Named Pipe JSON-RPC 2.0 streams.
/// - Rents buffers from ArrayPool&lt;byte&gt; and returns them on Dispose.
/// - Incremental O(N) newline scanning across arbitrary fragment boundaries (LF and CRLF).
/// - Enforces maxMessageBytes during accumulation before JSON parsing.
/// </summary>
internal sealed class ExtensionPipeFrameReader : IDisposable
{
    private const int InitialBufferSize = 4096;

    private readonly Stream _stream;
    private readonly int _maxMessageBytes;
    private byte[]? _buffer;
    private int _start;
    private int _end;
    private int _scanOffset;
    private bool _disposed;

    public ExtensionPipeFrameReader(Stream stream, int maxMessageBytes = 64 * 1024)
    {
        _stream = stream;
        _maxMessageBytes = Math.Max(64, maxMessageBytes);
        _buffer = ArrayPool<byte>.Shared.Rent(InitialBufferSize);
    }

    public async ValueTask<ExtensionFrameResult> ReadNextFrameAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        while (true)
        {
            if (TryExtractFrame(out var frameResult))
                return frameResult;

            int unread = _end - _start;
            if (unread > _maxMessageBytes + 1)
                return new ExtensionFrameResult(ExtensionFrameStatus.MessageTooLarge);

            EnsureWritableCapacity();

            int read = await _stream.ReadAsync(_buffer.AsMemory(_end, _buffer!.Length - _end), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                if (_end > _start)
                {
                    var trailing = TrimFrame(_buffer, _start, _end - _start);
                    _start = 0;
                    _end = 0;
                    _scanOffset = 0;
                    if (trailing.Length > _maxMessageBytes)
                        return new ExtensionFrameResult(ExtensionFrameStatus.MessageTooLarge);
                    if (!IsAsciiWhitespaceOnly(trailing.Span))
                        return new ExtensionFrameResult(ExtensionFrameStatus.Frame, trailing);
                }
                return new ExtensionFrameResult(ExtensionFrameStatus.EndOfStream);
            }

            _end += read;
        }
    }

    public ExtensionFrameResult ReadNextFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        while (true)
        {
            if (TryExtractFrame(out var frameResult))
                return frameResult;

            int unread = _end - _start;
            if (unread > _maxMessageBytes + 1)
                return new ExtensionFrameResult(ExtensionFrameStatus.MessageTooLarge);

            EnsureWritableCapacity();

            int read = _stream.Read(_buffer!, _end, _buffer!.Length - _end);
            if (read <= 0)
            {
                if (_end > _start)
                {
                    var trailing = TrimFrame(_buffer!, _start, _end - _start);
                    _start = 0;
                    _end = 0;
                    _scanOffset = 0;
                    if (trailing.Length > _maxMessageBytes)
                        return new ExtensionFrameResult(ExtensionFrameStatus.MessageTooLarge);
                    if (!IsAsciiWhitespaceOnly(trailing.Span))
                        return new ExtensionFrameResult(ExtensionFrameStatus.Frame, trailing);
                }
                return new ExtensionFrameResult(ExtensionFrameStatus.EndOfStream);
            }

            _end += read;
        }
    }

    private bool TryExtractFrame(out ExtensionFrameResult result)
    {
        var buf = _buffer!;
        while (_scanOffset < _end)
        {
            int rel = buf.AsSpan(_scanOffset, _end - _scanOffset).IndexOf((byte)'\n');
            if (rel < 0)
            {
                _scanOffset = _end;
                result = default;
                return false;
            }

            int newlineIdx = _scanOffset + rel;
            int lineStart = _start;
            int lineLen = newlineIdx - lineStart;
            if (lineLen > 0 && buf[newlineIdx - 1] == (byte)'\r')
                lineLen--;

            _start = newlineIdx + 1;
            _scanOffset = _start;

            if (lineLen > _maxMessageBytes)
            {
                result = new ExtensionFrameResult(ExtensionFrameStatus.MessageTooLarge);
                return true;
            }

            if (lineLen == 0 || IsAsciiWhitespaceOnly(buf.AsSpan(lineStart, lineLen)))
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = 0;
                    _scanOffset = 0;
                }
                continue;
            }

            result = new ExtensionFrameResult(ExtensionFrameStatus.Frame, buf.AsMemory(lineStart, lineLen));
            return true;
        }

        result = default;
        return false;
    }

    private void EnsureWritableCapacity()
    {
        var buf = _buffer!;
        int unread = _end - _start;

        if (unread == 0)
        {
            _start = 0;
            _end = 0;
            _scanOffset = 0;
            return;
        }

        if (_start > 0 && (buf.Length - _end) < 512)
        {
            Buffer.BlockCopy(buf, _start, buf, 0, unread);
            _scanOffset -= _start;
            _start = 0;
            _end = unread;
        }

        if (_end < buf.Length)
            return;

        int maxCap = _maxMessageBytes + 4;
        int nextSize = Math.Min(maxCap, Math.Max(buf.Length * 2, unread + 1024));
        if (nextSize <= buf.Length)
            nextSize = buf.Length + 1024;

        byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
        Buffer.BlockCopy(buf, _start, grown, 0, unread);
        ArrayPool<byte>.Shared.Return(buf);
        _buffer = grown;
        _scanOffset -= _start;
        _start = 0;
        _end = unread;
    }

    private static ReadOnlyMemory<byte> TrimFrame(byte[] buf, int start, int length)
    {
        while (length > 0 && (buf[start + length - 1] == (byte)'\r' || buf[start + length - 1] == (byte)'\n'))
            length--;
        return buf.AsMemory(start, length);
    }

    private static bool IsAsciiWhitespaceOnly(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            byte b = span[i];
            if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n')
                return false;
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var buf = Interlocked.Exchange(ref _buffer, null);
        if (buf is not null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
