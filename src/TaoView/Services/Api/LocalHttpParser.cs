using System.Buffers;
using System.Buffers.Text;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TaoView.Services.Api;

internal enum LocalHttpMethod : byte
{
    Other = 0,
    Get = 1,
    Post = 2,
    Delete = 3
}

internal readonly struct ParsedHeaderSummary
{
    public LocalHttpMethod Method { get; init; }
    public int PathStart { get; init; }
    public int PathLength { get; init; }
    public bool HasOrigin { get; init; }
    public bool HasCrossSiteFetch { get; init; }
    public int HostStart { get; init; }
    public int HostLength { get; init; }
    public int AuthStart { get; init; }
    public int AuthLength { get; init; }
    public int ContentLength { get; init; }
    public int HeaderCount { get; init; }
    public bool PayloadTooLarge { get; init; }
}

internal sealed class ParsedLocalHttpRequest : IDisposable
{
    private byte[]? _headerBuffer;
    private byte[]? _bodyBuffer;

    public LocalHttpMethod Method { get; }
    public bool PayloadTooLarge { get; }
    public bool HasOrigin { get; }
    public bool HasCrossSiteFetch { get; }
    public int BodyLength { get; }

    private readonly int _pathStart;
    private readonly int _pathLength;
    private readonly int _hostStart;
    private readonly int _hostLength;
    private readonly int _authStart;
    private readonly int _authLength;

    public ParsedLocalHttpRequest(
        byte[] headerBuffer,
        in ParsedHeaderSummary summary,
        byte[]? bodyBuffer,
        int bodyLength)
    {
        _headerBuffer = headerBuffer;
        _bodyBuffer = bodyBuffer;
        Method = summary.Method;
        PayloadTooLarge = summary.PayloadTooLarge;
        HasOrigin = summary.HasOrigin;
        HasCrossSiteFetch = summary.HasCrossSiteFetch;
        _pathStart = summary.PathStart;
        _pathLength = summary.PathLength;
        _hostStart = summary.HostStart;
        _hostLength = summary.HostLength;
        _authStart = summary.AuthStart;
        _authLength = summary.AuthLength;
        BodyLength = bodyLength;
    }

    public ReadOnlySpan<byte> PathUtf8 =>
        _headerBuffer is null || _pathLength <= 0
            ? ReadOnlySpan<byte>.Empty
            : _headerBuffer.AsSpan(_pathStart, _pathLength);

    public ReadOnlySpan<byte> HostUtf8 =>
        _headerBuffer is null || _hostLength <= 0
            ? ReadOnlySpan<byte>.Empty
            : _headerBuffer.AsSpan(_hostStart, _hostLength);

    public ReadOnlySpan<byte> AuthorizationUtf8 =>
        _headerBuffer is null || _authLength <= 0
            ? ReadOnlySpan<byte>.Empty
            : _headerBuffer.AsSpan(_authStart, _authLength);

    public ReadOnlyMemory<byte> BodyUtf8 =>
        _bodyBuffer is null || BodyLength <= 0
            ? ReadOnlyMemory<byte>.Empty
            : _bodyBuffer.AsMemory(0, BodyLength);

    public void Dispose()
    {
        var hb = Interlocked.Exchange(ref _headerBuffer, null);
        if (hb is not null) ArrayPool<byte>.Shared.Return(hb);
        var bb = Interlocked.Exchange(ref _bodyBuffer, null);
        if (bb is not null) ArrayPool<byte>.Shared.Return(bb);
    }
}

/// <summary>
/// Incremental, zero-dictionary UTF-8 HTTP/1.1 request parser and state JSON reader.
/// </summary>
internal static class LocalHttpParser
{
    private static readonly byte[] HeaderTerminator = "\r\n\r\n"u8.ToArray();

    public static int FindHeaderTerminator(byte[] buffer, int length)
    {
        if (length < 4) return -1;
        return buffer.AsSpan(0, length).IndexOf(HeaderTerminator);
    }

    public static int FindHeaderTerminatorIncremental(ReadOnlySpan<byte> buffer, ref int scanOffset)
    {
        if (buffer.Length < 4) return -1;
        int start = scanOffset >= 3 ? scanOffset - 3 : 0;
        int rel = buffer[start..].IndexOf(HeaderTerminator);
        if (rel >= 0) return start + rel;
        scanOffset = buffer.Length;
        return -1;
    }

    public static async Task<ParsedLocalHttpRequest?> ReadHttpRequestAsync(
        Stream stream,
        int maxHeaderBytes,
        int maxBodyBytes,
        CancellationToken ct)
    {
        byte[] headerBuf = ArrayPool<byte>.Shared.Rent(maxHeaderBytes);
        byte[]? bodyBuf = null;
        bool transferredOwnership = false;

        try
        {
            int filled = 0;
            int scanOffset = 0;
            int headerEnd = -1;

            while (filled < maxHeaderBytes)
            {
                int n = await stream.ReadAsync(headerBuf.AsMemory(filled, maxHeaderBytes - filled), ct).ConfigureAwait(false);
                if (n <= 0) break;
                filled += n;
                headerEnd = FindHeaderTerminatorIncremental(headerBuf.AsSpan(0, filled), ref scanOffset);
                if (headerEnd >= 0) break;
            }

            if (headerEnd < 0)
                return null;

            if (!TryParseHeaders(headerBuf.AsSpan(0, headerEnd), maxBodyBytes, out var summary))
                return null;

            if (summary.PayloadTooLarge)
            {
                transferredOwnership = true;
                return new ParsedLocalHttpRequest(headerBuf, summary, null, 0);
            }

            int bodyLen = 0;
            if (summary.ContentLength > 0)
            {
                int contentLength = summary.ContentLength;
                bodyBuf = ArrayPool<byte>.Shared.Rent(contentLength);
                int bodyStart = headerEnd + 4;
                int alreadyHave = filled - bodyStart;
                int copied = Math.Min(Math.Max(0, alreadyHave), contentLength);
                if (copied > 0)
                {
                    Buffer.BlockCopy(headerBuf, bodyStart, bodyBuf, 0, copied);
                }

                while (copied < contentLength)
                {
                    int n = await stream.ReadAsync(bodyBuf.AsMemory(copied, contentLength - copied), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    copied += n;
                }
                if (copied != contentLength)
                    return null;
                bodyLen = copied;
            }

            transferredOwnership = true;
            return new ParsedLocalHttpRequest(headerBuf, summary, bodyBuf, bodyLen);
        }
        finally
        {
            if (!transferredOwnership)
            {
                ArrayPool<byte>.Shared.Return(headerBuf);
                if (bodyBuf is not null) ArrayPool<byte>.Shared.Return(bodyBuf);
            }
        }
    }

    public static bool TryParseHeaders(ReadOnlySpan<byte> headerBlock, int maxBodyBytes, out ParsedHeaderSummary summary)
    {
        summary = default;
        if (headerBlock.IsEmpty) return false;

        int firstLineEnd = FindCrlf(headerBlock, 0);
        ReadOnlySpan<byte> reqLine = firstLineEnd >= 0 ? headerBlock[..firstLineEnd] : headerBlock;

        // Parse request line: METHOD SP TARGET [SP VERSION]
        int sp1 = reqLine.IndexOf((byte)' ');
        if (sp1 <= 0) return false;
        ReadOnlySpan<byte> methodSpan = reqLine[..sp1];
        LocalHttpMethod method = ParseMethod(methodSpan);

        int targetStart = sp1 + 1;
        while (targetStart < reqLine.Length && reqLine[targetStart] == (byte)' ') targetStart++;
        if (targetStart >= reqLine.Length) return false;

        int targetEndRel = reqLine[targetStart..].IndexOf((byte)' ');
        int targetEnd = targetEndRel >= 0 ? targetStart + targetEndRel : reqLine.Length;
        if (targetEnd <= targetStart) return false;

        int qRel = reqLine[targetStart..targetEnd].IndexOf((byte)'?');
        int pathLength = qRel >= 0 ? qRel : (targetEnd - targetStart);

        bool hasOrigin = false;
        bool hasCrossSite = false;
        int hostStart = 0, hostLength = 0;
        int authStart = 0, authLength = 0;
        int contentLength = 0;
        int headerCount = 0;
        bool payloadTooLarge = false;

        int pos = firstLineEnd >= 0 ? firstLineEnd + 2 : headerBlock.Length;
        while (pos < headerBlock.Length)
        {
            int nextCrlf = FindCrlf(headerBlock, pos);
            int lineEnd = nextCrlf >= 0 ? nextCrlf : headerBlock.Length;
            ReadOnlySpan<byte> line = headerBlock[pos..lineEnd];
            int colon = line.IndexOf((byte)':');
            if (colon > 0)
            {
                headerCount++;
                ReadOnlySpan<byte> name = TrimAsciiWhitespace(line[..colon]);
                int valStart = pos + colon + 1;
                int valEnd = lineEnd;
                TrimAsciiBounds(headerBlock, ref valStart, ref valEnd);
                ReadOnlySpan<byte> val = headerBlock[valStart..valEnd];

                if (AsciiEqualsIgnoreCase(name, "origin"u8))
                {
                    hasOrigin = true;
                }
                else if (AsciiEqualsIgnoreCase(name, "sec-fetch-site"u8))
                {
                    if (AsciiContainsIgnoreCase(val, "cross-site"u8))
                        hasCrossSite = true;
                }
                else if (AsciiEqualsIgnoreCase(name, "host"u8))
                {
                    hostStart = valStart;
                    hostLength = valEnd - valStart;
                }
                else if (AsciiEqualsIgnoreCase(name, "authorization"u8))
                {
                    authStart = valStart;
                    authLength = valEnd - valStart;
                }
                else if (AsciiEqualsIgnoreCase(name, "content-length"u8))
                {
                    if (!Utf8Parser.TryParse(val, out int parsedLen, out int consumed) ||
                        consumed != val.Length || parsedLen < 0)
                    {
                        return false;
                    }
                    contentLength = parsedLen;
                    if (contentLength > maxBodyBytes)
                        payloadTooLarge = true;
                }
            }

            if (nextCrlf < 0) break;
            pos = nextCrlf + 2;
        }

        summary = new ParsedHeaderSummary
        {
            Method = method,
            PathStart = targetStart,
            PathLength = pathLength,
            HasOrigin = hasOrigin,
            HasCrossSiteFetch = hasCrossSite,
            HostStart = hostStart,
            HostLength = hostLength,
            AuthStart = authStart,
            AuthLength = authLength,
            ContentLength = contentLength,
            HeaderCount = headerCount,
            PayloadTooLarge = payloadTooLarge
        };
        return true;
    }

    public static bool IsAllowedLoopbackHost(ReadOnlySpan<byte> hostUtf8, int boundPort)
    {
        hostUtf8 = TrimAsciiWhitespace(hostUtf8);
        if (hostUtf8.IsEmpty) return false;

        int colon = hostUtf8.IndexOf((byte)':');
        if (colon <= 0 || colon >= hostUtf8.Length - 1) return false;

        ReadOnlySpan<byte> hostPart = hostUtf8[..colon];
        if (!AsciiEqualsIgnoreCase(hostPart, "127.0.0.1"u8) &&
            !AsciiEqualsIgnoreCase(hostPart, "localhost"u8))
        {
            return false;
        }

        ReadOnlySpan<byte> portPart = hostUtf8[(colon + 1)..];
        return Utf8Parser.TryParse(portPart, out int port, out int consumed) &&
               consumed == portPart.Length &&
               port == boundPort;
    }

    public static bool IsAllowedLoopbackHost(string? hostHeader, int boundPort)
    {
        if (string.IsNullOrWhiteSpace(hostHeader)) return false;
        ReadOnlySpan<char> h = hostHeader.AsSpan().Trim();
        int colon = h.IndexOf(':');
        if (colon <= 0 || colon >= h.Length - 1) return false;

        ReadOnlySpan<char> hostPart = h[..colon];
        if (!hostPart.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
            !hostPart.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return int.TryParse(h[(colon + 1)..], out int port) && port == boundPort;
    }

    public static bool IsAuthorizedBearer(ReadOnlySpan<byte> authHeaderUtf8, ReadOnlySpan<byte> expectedTokenUtf8)
    {
        if (expectedTokenUtf8.IsEmpty || authHeaderUtf8.Length < 7) return false;
        if (!AsciiStartsWithIgnoreCase(authHeaderUtf8, "Bearer "u8)) return false;

        ReadOnlySpan<byte> provided = TrimAsciiWhitespace(authHeaderUtf8[7..]);
        if (provided.Length != expectedTokenUtf8.Length) return false;
        return CryptographicOperations.FixedTimeEquals(provided, expectedTokenUtf8);
    }

    public static bool TryParseStateUpdatesUtf8(
        ReadOnlySpan<byte> bodyUtf8,
        Dictionary<string, object?> updates,
        out bool persist,
        out bool notObject,
        out string? errorDetail)
    {
        persist = false;
        notObject = false;
        errorDetail = null;

        try
        {
            var reader = new Utf8JsonReader(bodyUtf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                notObject = true;
                return false;
            }

            // Detect whether a top-level "values" object exists; if so, prefer it cleanly.
            bool hasValuesWrapper = false;
            Dictionary<string, object?>? topLevelScalars = null;
            bool closedRootObject = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    closedRootObject = true;
                    break;
                }
                if (reader.TokenType != JsonTokenType.PropertyName) continue;

                bool isPersist = reader.ValueTextEquals("persist"u8);
                bool isValues = reader.ValueTextEquals("values"u8);
                string? propName = (isPersist || isValues) ? null : reader.GetString();

                if (!reader.Read())
                {
                    updates.Clear();
                    errorDetail = "Unexpected end of JSON payload.";
                    return false;
                }

                if (isPersist)
                {
                    if (reader.TokenType == JsonTokenType.True) persist = true;
                    else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
                    continue;
                }

                if (isValues && reader.TokenType == JsonTokenType.StartObject)
                {
                    hasValuesWrapper = true;
                    updates.Clear();
                    if (!ReadScalarObject(ref reader, updates, skipPersistKey: false))
                    {
                        updates.Clear();
                        errorDetail = "Unexpected end of JSON values object.";
                        return false;
                    }
                    continue;
                }

                if (hasValuesWrapper)
                {
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        reader.Skip();
                    continue;
                }

                if (propName is not null && TryReadScalar(ref reader, out object? val))
                {
                    topLevelScalars ??= updates;
                    topLevelScalars[propName] = val;
                }
                else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }
            }

            if (!closedRootObject)
            {
                updates.Clear();
                errorDetail = "Incomplete JSON object.";
                return false;
            }

            if (reader.Read())
            {
                updates.Clear();
                errorDetail = "Unexpected trailing tokens after JSON object.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            updates.Clear();
            errorDetail = ex.Message;
            return false;
        }
    }

    private static bool ReadScalarObject(ref Utf8JsonReader reader, Dictionary<string, object?> target, bool skipPersistKey)
    {
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return true;
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            bool isPersist = skipPersistKey && reader.ValueTextEquals("persist"u8);
            string propName = isPersist ? string.Empty : (reader.GetString() ?? string.Empty);
            if (!reader.Read()) return false;

            if (isPersist)
            {
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
                continue;
            }

            if (TryReadScalar(ref reader, out object? val))
            {
                target[propName] = val;
            }
            else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                reader.Skip();
            }
        }
        return false;
    }

    private static bool TryReadScalar(ref Utf8JsonReader reader, out object? value)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                value = reader.GetString() ?? string.Empty;
                return true;
            case JsonTokenType.Number:
                if (reader.TryGetDouble(out double d) && double.IsFinite(d))
                {
                    value = d;
                    return true;
                }
                value = null;
                return false;
            case JsonTokenType.True:
                value = true;
                return true;
            case JsonTokenType.False:
                value = false;
                return true;
            default:
                value = null;
                return false;
        }
    }

    private static LocalHttpMethod ParseMethod(ReadOnlySpan<byte> methodSpan)
    {
        if (AsciiEqualsIgnoreCase(methodSpan, "GET"u8)) return LocalHttpMethod.Get;
        if (AsciiEqualsIgnoreCase(methodSpan, "POST"u8)) return LocalHttpMethod.Post;
        if (AsciiEqualsIgnoreCase(methodSpan, "DELETE"u8)) return LocalHttpMethod.Delete;
        return LocalHttpMethod.Other;
    }

    private static int FindCrlf(ReadOnlySpan<byte> span, int start)
    {
        int rel = span[start..].IndexOf("\r\n"u8);
        return rel >= 0 ? start + rel : -1;
    }

    internal static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        int s = 0;
        int e = span.Length;
        while (s < e && (span[s] == (byte)' ' || span[s] == (byte)'\t')) s++;
        while (e > s && (span[e - 1] == (byte)' ' || span[e - 1] == (byte)'\t')) e--;
        return span[s..e];
    }

    private static void TrimAsciiBounds(ReadOnlySpan<byte> span, ref int start, ref int end)
    {
        while (start < end && (span[start] == (byte)' ' || span[start] == (byte)'\t')) start++;
        while (end > start && (span[end - 1] == (byte)' ' || span[end - 1] == (byte)'\t')) end--;
    }

    internal static bool AsciiEqualsIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (ToLowerAscii(a[i]) != ToLowerAscii(b[i])) return false;
        }
        return true;
    }

    internal static bool AsciiStartsWithIgnoreCase(ReadOnlySpan<byte> value, ReadOnlySpan<byte> prefix)
    {
        if (value.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
        {
            if (ToLowerAscii(value[i]) != ToLowerAscii(prefix[i])) return false;
        }
        return true;
    }

    internal static bool AsciiContainsIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty) return true;
        if (haystack.Length < needle.Length) return false;
        byte firstLower = ToLowerAscii(needle[0]);
        int limit = haystack.Length - needle.Length;
        for (int i = 0; i <= limit; i++)
        {
            if (ToLowerAscii(haystack[i]) != firstLower) continue;
            bool match = true;
            for (int j = 1; j < needle.Length; j++)
            {
                if (ToLowerAscii(haystack[i + j]) != ToLowerAscii(needle[j]))
                {
                    match = false;
                    break;
                }
            }
            if (match) return true;
        }
        return false;
    }

    private static byte ToLowerAscii(byte b) => (uint)(b - 'A') <= ('Z' - 'A') ? (byte)(b + 32) : b;
}
