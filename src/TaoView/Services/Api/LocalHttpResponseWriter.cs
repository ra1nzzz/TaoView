using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TaoView.Services.Api;

/// <summary>
/// Zero-overhead UTF-8 HTTP/1.1 response framer and writer:
/// - Pre-encoded fixed error/busy responses (0 B/op).
/// - Cached complete HTTP health responses keyed by (port, version) (0 B/op).
/// - Single contiguous pooled buffer write for variable JSON responses.
/// </summary>
internal static class LocalHttpResponseWriter
{
    private static readonly byte[] HeaderPrefixCommon =
        "Content-Type: application/json; charset=utf-8\r\nContent-Length: "u8.ToArray();

    private static readonly byte[] HeaderSuffixCommon =
        "\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n"u8.ToArray();

    private static readonly ConcurrentDictionary<(int Port, string Version), byte[]> HealthCache = new();

    public static readonly byte[] Response400BadRequest = BuildPreEncoded(400, """{"error":"bad_request"}"""u8);
    public static readonly byte[] Response400EmptyBody = BuildPreEncoded(400, """{"error":"empty_body"}"""u8);
    public static readonly byte[] Response400BodyMustBeObject = BuildPreEncoded(400, """{"error":"body_must_be_object"}"""u8);
    public static readonly byte[] Response400MissingManifest = BuildPreEncoded(400, """{"error":"missing_manifest"}"""u8);
    public static readonly byte[] Response400NoScalarUpdates = BuildPreEncoded(400, """{"error":"no_scalar_updates"}"""u8);
    public static readonly byte[] Response401Unauthorized = BuildPreEncoded(401, """{"error":"unauthorized"}"""u8);
    public static readonly byte[] Response403Origin = BuildPreEncoded(403, """{"error":"forbidden_origin"}"""u8);
    public static readonly byte[] Response403CrossSite = BuildPreEncoded(403, """{"error":"forbidden_cross_site"}"""u8);
    public static readonly byte[] Response403Host = BuildPreEncoded(403, """{"error":"forbidden_host"}"""u8);
    public static readonly byte[] Response404NotFound = BuildPreEncoded(404, """{"error":"not_found"}"""u8);
    public static readonly byte[] Response413PayloadTooLarge = BuildPreEncoded(413, """{"error":"payload_too_large"}"""u8);
    public static readonly byte[] Response429RateLimit = BuildPreEncoded(429, """{"error":"rate_limit_exceeded"}"""u8);
    public static readonly byte[] Response503Busy = BuildPreEncoded(503, """{"error":"server_busy"}"""u8);

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _tlsBodyWriter;

    private static ArrayBufferWriter<byte> AcquireBodyBuffer(int initialCapacity = 512)
    {
        var w = _tlsBodyWriter;
        if (w is null)
        {
            w = new ArrayBufferWriter<byte>(initialCapacity);
            _tlsBodyWriter = w;
        }
        else
        {
            w.ResetWrittenCount();
        }
        return w;
    }

    public static byte[] GetCachedHealthResponse(int port, string version)
    {
        return HealthCache.GetOrAdd((port, version), static key =>
        {
            var dto = new LocalApiHealthDto(true, key.Version, key.Port);
            return BuildFramedJsonResponse(200, dto, LocalApiJsonContext.Relaxed.LocalApiHealthDto);
        });
    }

    public static byte[] BuildFramedJsonResponse<T>(int statusCode, T payload, JsonTypeInfo<T> typeInfo)
    {
        var bodyBuf = AcquireBodyBuffer(512);
        using (var writer = new Utf8JsonWriter(bodyBuf, new JsonWriterOptions { Encoder = typeInfo.Options.Encoder }))
        {
            JsonSerializer.Serialize(writer, payload, typeInfo);
        }
        byte[] result = BuildPreEncoded(statusCode, bodyBuf.WrittenSpan);
        if (bodyBuf.Capacity > 65_536) _tlsBodyWriter = null;
        return result;
    }

    public static ValueTask WritePrebuiltAsync(Stream stream, ReadOnlyMemory<byte> prebuiltResponse, CancellationToken ct)
    {
        return stream.WriteAsync(prebuiltResponse, ct);
    }

    public static async ValueTask WriteJsonAsync<T>(
        Stream stream,
        int statusCode,
        T payload,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct)
    {
        var (rented, written) = RentFramedJsonResponse(statusCode, payload, typeInfo);
        try
        {
            await stream.WriteAsync(rented.AsMemory(0, written), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static (byte[] Buffer, int Length) RentFramedJsonResponse<T>(
        int statusCode,
        T payload,
        JsonTypeInfo<T> typeInfo)
    {
        var bodyBuf = AcquireBodyBuffer(512);
        using (var writer = new Utf8JsonWriter(bodyBuf, new JsonWriterOptions { Encoder = typeInfo.Options.Encoder }))
        {
            JsonSerializer.Serialize(writer, payload, typeInfo);
        }

        ReadOnlySpan<byte> body = bodyBuf.WrittenSpan;
        int totalLen = ComputeFramedLength(statusCode, body.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(totalLen);
        int written = FormatFramedResponse(statusCode, body, rented);
        if (bodyBuf.Capacity > 65_536) _tlsBodyWriter = null;
        return (rented, written);
    }

    public static byte[] BuildPreEncoded(int statusCode, ReadOnlySpan<byte> utf8Body)
    {
        int totalLen = ComputeFramedLength(statusCode, utf8Body.Length);
        byte[] framed = new byte[totalLen];
        int written = FormatFramedResponse(statusCode, utf8Body, framed);
        if (written == framed.Length) return framed;
        byte[] exact = new byte[written];
        Buffer.BlockCopy(framed, 0, exact, 0, written);
        return exact;
    }

    private static int ComputeFramedLength(int statusCode, int bodyLength)
    {
        ReadOnlySpan<byte> statusLine = GetStatusLineUtf8(statusCode);
        return statusLine.Length + HeaderPrefixCommon.Length + 12 + HeaderSuffixCommon.Length + bodyLength;
    }

    private static int FormatFramedResponse(int statusCode, ReadOnlySpan<byte> utf8Body, Span<byte> destination)
    {
        int pos = 0;
        ReadOnlySpan<byte> statusLine = GetStatusLineUtf8(statusCode);
        statusLine.CopyTo(destination[pos..]);
        pos += statusLine.Length;

        HeaderPrefixCommon.CopyTo(destination[pos..]);
        pos += HeaderPrefixCommon.Length;

        Utf8Formatter.TryFormat(utf8Body.Length, destination[pos..], out int lenDigits);
        pos += lenDigits;

        HeaderSuffixCommon.CopyTo(destination[pos..]);
        pos += HeaderSuffixCommon.Length;

        utf8Body.CopyTo(destination[pos..]);
        pos += utf8Body.Length;

        return pos;
    }

    private static ReadOnlySpan<byte> GetStatusLineUtf8(int code) => code switch
    {
        200 => "HTTP/1.1 200 OK\r\n"u8,
        201 => "HTTP/1.1 201 Created\r\n"u8,
        202 => "HTTP/1.1 202 Accepted\r\n"u8,
        400 => "HTTP/1.1 400 Bad Request\r\n"u8,
        401 => "HTTP/1.1 401 Unauthorized\r\n"u8,
        403 => "HTTP/1.1 403 Forbidden\r\n"u8,
        404 => "HTTP/1.1 404 Not Found\r\n"u8,
        409 => "HTTP/1.1 409 Conflict\r\n"u8,
        413 => "HTTP/1.1 413 Payload Too Large\r\n"u8,
        429 => "HTTP/1.1 429 Too Many Requests\r\n"u8,
        503 => "HTTP/1.1 503 Service Unavailable\r\n"u8,
        _ => "HTTP/1.1 500 Error\r\n"u8
    };
}
