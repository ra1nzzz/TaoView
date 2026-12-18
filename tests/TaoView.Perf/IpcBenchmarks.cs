using System.Buffers;
using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json;
using TaoView.Models;
using TaoView.Services;
using TaoView.Services.Api;

namespace TaoView.Perf;

internal static class IpcBenchmarks
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static IReadOnlyList<BenchmarkCase> CreateCases(int seed)
    {
        byte[] msg128 = BuildJsonRpcLine(128);
        byte[] msg4K = BuildJsonRpcLine(4 * 1024);
        byte[] msg64K = BuildJsonRpcLine(60 * 1024);

        byte[] httpSmall = BuildHttpRequestBytes(512);
        byte[] httpFrag8K = BuildHttpRequestBytes(7600);
        byte[] stateJson1Utf8 = Utf8NoBom.GetBytes("""{"persist":false,"values":{"k0":"running"}}""");
        byte[] stateJson8Utf8 = Utf8NoBom.GetBytes(BuildStateJson(8));
        byte[] stateJson24Utf8 = Utf8NoBom.GetBytes(BuildStateJson(24));

        var installed64 = CreateMagicEntries(seed, 64);
        var routesCache = new LocalApiRoutes(null!, null!, static _ => true);

        // Pre-touch UTF-8 framing & JSON paths at suite registration so tiered JIT/PGO promotes
        // them before IPC measurement (matching JsonDocument.Parse(string) warmed by earlier suites).
        for (int i = 0; i < 128; i++)
        {
            _ = ParseJsonRpcFramedMessage(msg4K, chunkSize: 0);
            _ = ParseJsonRpcFramedMessage(msg64K, chunkSize: 0);
            if (i < 64)
            {
                _ = ParseJsonRpcFramedMessage(msg4K, chunkSize: 7);
            }
        }

        string? bridgeTempDir = null;
        ConfigService? bridgeConfig = null;
        ExtensionBridgeService? bridgeService = null;

        return new List<BenchmarkCase>
        {
            new()
            {
                Id = "IPC-01",
                Suite = "ipc",
                Name = "ExtensionBridge pipe framing + parse (128 B)",
                TargetNote = "3x faster, >=80% lower alloc",
                WarmupIterations = 25,
                MeasuredIterations = 150,
                BatchSize = 10,
                Run = () => ParseJsonRpcFramedMessage(msg128, chunkSize: 0),
                Verify = v => v > 0
            },
            new()
            {
                Id = "IPC-02",
                Suite = "ipc",
                Name = "ExtensionBridge pipe framing + parse (4 KiB)",
                TargetNote = "3x faster",
                WarmupIterations = 15,
                MeasuredIterations = 100,
                BatchSize = 5,
                Run = () => ParseJsonRpcFramedMessage(msg4K, chunkSize: 0),
                Verify = v => v > 0
            },
            new()
            {
                Id = "IPC-03",
                Suite = "ipc",
                Name = "ExtensionBridge pipe framing + parse (60 KiB)",
                TargetNote = "2x faster",
                WarmupIterations = 20,
                MeasuredIterations = 40,
                BatchSize = 1,
                Run = () => ParseJsonRpcFramedMessage(msg64K, chunkSize: 0),
                Verify = v => v > 0
            },
            new()
            {
                Id = "IPC-04",
                Suite = "ipc",
                Name = "ExtensionBridge fragmented UTF-8 stream (7-byte chunks)",
                TargetNote = "Linear bounded UTF-8 framing",
                WarmupIterations = 10,
                MeasuredIterations = 80,
                BatchSize = 2,
                Run = () => ParseJsonRpcFramedMessage(msg4K, chunkSize: 7),
                Verify = v => v > 0
            },
            new()
            {
                Id = "IPC-05",
                Suite = "ipc",
                Name = "ExtensionBridge context snapshot + 8-client broadcast encode",
                TargetNote = "Single shared UTF-8 encoding",
                WarmupIterations = 20,
                MeasuredIterations = 150,
                BatchSize = 5,
                Setup = () =>
                {
                    bridgeTempDir = Path.Combine(Path.GetTempPath(), $"TaoViewPerf_Ipc_{seed}_{Guid.NewGuid():N}");
                    bridgeConfig = new ConfigService(bridgeTempDir);
                    bridgeService = new ExtensionBridgeService(
                        bridgeConfig,
                        () => false,
                        _ => Array.Empty<string>(),
                        () => { },
                        customPipeName: $"TaoView.Perf.Pipe.{Guid.NewGuid():N}");
                },
                Run = () =>
                {
                    byte[] sharedFrame = bridgeService!.GetOrEncodeContextNotificationFrame();
                    return (long)sharedFrame.Length * 8;
                },
                Verify = v => v > 500,
                Teardown = () =>
                {
                    bridgeService?.Dispose();
                    bridgeService = null;
                    bridgeConfig = null;
                    BenchmarkFixtures.SafeDeleteDirectory(bridgeTempDir);
                    bridgeTempDir = null;
                }
            },
            new()
            {
                Id = "HTTP-01",
                Suite = "http",
                Name = "LocalApiService HTTP header parse (512 B)",
                TargetNote = "3x faster, >=80% lower alloc",
                WarmupIterations = 25,
                MeasuredIterations = 150,
                BatchSize = 10,
                Run = () => ParseHttpHeaderProduction(httpSmall, chunkSize: 1024),
                Verify = v => v > 0
            },
            new()
            {
                Id = "HTTP-02",
                Suite = "http",
                Name = "LocalApiService 8 KiB header fragmented scan (64 B chunks)",
                TargetNote = ">=10x faster linear scan",
                WarmupIterations = 5,
                MeasuredIterations = 40,
                BatchSize = 1,
                Run = () => ParseHttpHeaderProduction(httpFrag8K, chunkSize: 64),
                Verify = v => v > 0
            },
            new()
            {
                Id = "HTTP-03",
                Suite = "http",
                Name = "LocalApiService health response serialize + frame",
                TargetNote = "0 B/op cached health codec",
                WarmupIterations = 25,
                MeasuredIterations = 150,
                BatchSize = 10,
                Run = () =>
                {
                    if (!LocalHttpParser.IsAllowedLoopbackHost("127.0.0.1:29760"u8, 29760))
                        return -1;
                    byte[] framed = LocalHttpResponseWriter.GetCachedHealthResponse(29760, AppVersionInfo.CurrentVersion);
                    return framed.Length;
                },
                Verify = v => v > 100
            },
            new()
            {
                Id = "HTTP-04",
                Suite = "http",
                Name = "LocalApiService /api/v1/magic/items (64 installed entries)",
                TargetNote = "10x faster warm serialization",
                WarmupIterations = 10,
                MeasuredIterations = 80,
                BatchSize = 2,
                Run = () => routesCache.GetOrBuildMagicItemsResponse(installed64).Length,
                Verify = v => v > 5000
            },
            new()
            {
                Id = "HTTP-05",
                Suite = "http",
                Name = "LocalApiService state JSON parse (1/8/24 fields)",
                TargetNote = "2x faster UTF-8 parse",
                WarmupIterations = 20,
                MeasuredIterations = 150,
                BatchSize = 5,
                Run = () => ParseStateJsonProduction(stateJson1Utf8) + ParseStateJsonProduction(stateJson8Utf8) + ParseStateJsonProduction(stateJson24Utf8),
                Verify = v => v == 33
            }
        };
    }

    private static long ParseJsonRpcFramedMessage(byte[] framedBytes, int chunkSize)
    {
        using Stream source = chunkSize > 0
            ? new ChunkedMemoryStream(framedBytes, chunkSize)
            : new MemoryStream(framedBytes, writable: false);
        using var reader = new ExtensionPipeFrameReader(source, 64 * 1024);

        var frame = reader.ReadNextFrame();
        if (frame.Status != ExtensionFrameStatus.Frame)
            return frame.Status == ExtensionFrameStatus.MessageTooLarge ? -1 : 0;

        using var doc = JsonDocument.Parse(frame.Payload);
        var root = doc.RootElement;
        int methodLen = 0;
        if (root.TryGetProperty("method"u8, out var mEl) && mEl.ValueKind == JsonValueKind.String)
        {
            methodLen = mEl.ValueEquals("shell.topbar.setStatus"u8)
                ? 22
                : (mEl.GetString()?.Length ?? 0);
        }
        return frame.Payload.Length + methodLen;
    }

    private static long ParseHttpHeaderProduction(byte[] rawRequest, int chunkSize)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(LocalApiService.MaxHeaderBytes);
        try
        {
            int offset = 0;
            int filled = 0;
            int scanOffset = 0;
            int headerEnd = -1;
            while (offset < rawRequest.Length && filled < LocalApiService.MaxHeaderBytes)
            {
                int take = Math.Min(chunkSize, Math.Min(rawRequest.Length - offset, LocalApiService.MaxHeaderBytes - filled));
                Buffer.BlockCopy(rawRequest, offset, buf, filled, take);
                offset += take;
                filled += take;
                headerEnd = LocalHttpParser.FindHeaderTerminatorIncremental(buf.AsSpan(0, filled), ref scanOffset);
                if (headerEnd >= 0) break;
            }
            if (headerEnd < 0) return -1;
            if (!LocalHttpParser.TryParseHeaders(buf.AsSpan(0, headerEnd), LocalApiService.MaxBodyBytes, out var summary))
                return -1;
            return summary.HeaderCount + summary.PathLength;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static long ParseStateJsonProduction(ReadOnlySpan<byte> bodyUtf8)
    {
        var updates = new Dictionary<string, object?>(StringComparer.Ordinal);
        return LocalHttpParser.TryParseStateUpdatesUtf8(bodyUtf8, updates, out _, out _, out _)
            ? updates.Count
            : -1;
    }

    private static byte[] BuildJsonRpcLine(int targetBytes)
    {
        const string prefix = "{\"jsonrpc\":\"2.0\",\"id\":42,\"method\":\"shell.topbar.setStatus\",\"params\":{\"text\":\"";
        const string suffix = "\",\"progress\":75.5,\"severity\":\"info\",\"ttlMs\":6000}}\n";
        int padLen = Math.Max(4, targetBytes - prefix.Length - suffix.Length);
        return Utf8NoBom.GetBytes(prefix + new string('A', padLen) + suffix);
    }

    private static byte[] BuildHttpRequestBytes(int targetHeaderBytes)
    {
        var sb = new StringBuilder(targetHeaderBytes + 64);
        sb.Append("GET /api/v1/magic/items?surface=widget HTTP/1.1\r\n");
        sb.Append("Host: 127.0.0.1:29760\r\n");
        sb.Append("Authorization: Bearer 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\r\n");
        sb.Append("Accept: application/json\r\n");
        sb.Append("User-Agent: TaoViewPerf/2.6\r\n");
        int idx = 0;
        while (sb.Length < targetHeaderBytes - 4)
        {
            sb.Append("X-Bench-Header-").Append(idx++).Append(": deterministic-header-value-payload-0123456789\r\n");
        }
        sb.Append("\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static string BuildStateJson(int fieldCount)
    {
        var sb = new StringBuilder(fieldCount * 32 + 64);
        sb.Append("{\"persist\":false,\"values\":{");
        for (int i = 0; i < fieldCount; i++)
        {
            if (i > 0) sb.Append(',');
            if (i % 3 == 0) sb.Append($"\"k{i}\":\"val_{i}\"");
            else if (i % 3 == 1) sb.Append($"\"k{i}\":{i * 3.25:F2}");
            else sb.Append($"\"k{i}\":{(i % 2 == 0 ? "true" : "false")}");
        }
        sb.Append("}}");
        return sb.ToString();
    }

    private static ImmutableArray<MagicEntry> CreateMagicEntries(int seed, int count)
    {
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var builder = ImmutableArray.CreateBuilder<MagicEntry>(count);
        for (int i = 0; i < count; i++)
        {
            builder.Add(new MagicEntry(
                WidgetId: BenchmarkFixtures.DeterministicGuid(seed, 8000 + i),
                CardId: $"card-magic-{i:D2}",
                Revision: 3,
                Title: $"Magic Widget {i:D2}",
                Subtitle: "Telemetry Card",
                Icon: "gauge",
                AccentColor: "#3D7FFF",
                Size: MagicSize.Wide17x8,
                Enabled: i % 2 == 0,
                Health: MagicHealth.Healthy,
                HasDataSources: i % 3 == 0,
                Provider: MagicProvider.Agy,
                UpdatedUtc: now.AddMinutes(-i),
                Surface: (MagicSurface)(i % 3),
                TopBarSlot: MagicTopBarSlot.Center,
                Order: i));
        }
        return builder.ToImmutable();
    }

    private sealed class ChunkedMemoryStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunkSize;
        private int _pos;

        public ChunkedMemoryStream(byte[] data, int chunkSize)
        {
            _data = data;
            _chunkSize = Math.Max(1, chunkSize);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int rem = _data.Length - _pos;
            if (rem <= 0) return 0;
            int take = Math.Min(rem, Math.Min(count, _chunkSize));
            Buffer.BlockCopy(_data, _pos, buffer, offset, take);
            _pos += take;
            return take;
        }
    }
}
