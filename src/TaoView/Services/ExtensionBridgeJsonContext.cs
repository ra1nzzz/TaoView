using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using TaoView.Models;

namespace TaoView.Services;

internal sealed record JsonRpcContextNotification(
    string Jsonrpc,
    string Method,
    ShellContextSnapshot Params);

internal sealed record JsonRpcIntentParams(
    string Action,
    IReadOnlyDictionary<string, string> Variables);

internal sealed record JsonRpcIntentNotification(
    string Jsonrpc,
    string Method,
    JsonRpcIntentParams Params);

internal sealed record JsonRpcShutdownParams(string Reason);

internal sealed record JsonRpcShutdownNotification(
    string Jsonrpc,
    string Method,
    JsonRpcShutdownParams Params);

internal sealed record JsonRpcHandshakeResult(
    int ProtocolVersion,
    ShellContextSnapshot Context,
    string[] GrantedPermissions);

internal sealed record JsonRpcOkResult(bool Ok);

internal sealed record JsonRpcErrorBody(int Code, string Message);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ShellContextSnapshot))]
[JsonSerializable(typeof(JsonRpcContextNotification))]
[JsonSerializable(typeof(JsonRpcIntentParams))]
[JsonSerializable(typeof(JsonRpcIntentNotification))]
[JsonSerializable(typeof(JsonRpcShutdownParams))]
[JsonSerializable(typeof(JsonRpcShutdownNotification))]
[JsonSerializable(typeof(JsonRpcHandshakeResult))]
[JsonSerializable(typeof(JsonRpcOkResult))]
[JsonSerializable(typeof(JsonRpcErrorBody))]
internal partial class ExtensionBridgeJsonContext : JsonSerializerContext
{
}

internal static class ExtensionBridgeCodec
{
    private static readonly IReadOnlyDictionary<string, string> EmptyVariables =
        new Dictionary<string, string>(0, StringComparer.Ordinal);

    private static readonly byte[] ShutdownFrameBytes = SerializeNotificationLine(
        new JsonRpcShutdownNotification("2.0", "event.lifecycle.shutdown", new JsonRpcShutdownParams("host-lifecycle")),
        ExtensionBridgeJsonContext.Default.JsonRpcShutdownNotification);

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _tlsWriter;

    private static ArrayBufferWriter<byte> AcquireBuffer(int initialCapacity = 512)
    {
        var writer = _tlsWriter;
        if (writer is null)
        {
            writer = new ArrayBufferWriter<byte>(initialCapacity);
            _tlsWriter = writer;
        }
        else
        {
            writer.ResetWrittenCount();
        }
        return writer;
    }

    public static byte[] SerializeContextChangedLine(ShellContextSnapshot context)
    {
        return SerializeNotificationLine(
            new JsonRpcContextNotification("2.0", "event.contextChanged", context),
            ExtensionBridgeJsonContext.Default.JsonRpcContextNotification);
    }

    public static byte[] SerializeIntentLine(string action, IReadOnlyDictionary<string, string>? variables)
    {
        var payload = new JsonRpcIntentNotification(
            "2.0",
            "event.intent",
            new JsonRpcIntentParams(
                string.IsNullOrWhiteSpace(action) ? ExtensionActions.Open : action,
                variables ?? EmptyVariables));
        return SerializeNotificationLine(payload, ExtensionBridgeJsonContext.Default.JsonRpcIntentNotification);
    }

    public static byte[] GetShutdownNotificationLine() => ShutdownFrameBytes;

    public static byte[] SerializeOkResultLine(JsonElement id)
    {
        var buf = AcquireBuffer(128);
        using (var writer = new Utf8JsonWriter(buf))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WritePropertyName("id"u8);
            id.WriteTo(writer);
            writer.WritePropertyName("result"u8);
            writer.WriteStartObject();
            writer.WriteBoolean("ok"u8, true);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return FinishLine(buf);
    }

    public static byte[] SerializeContextResultLine(JsonElement id, ShellContextSnapshot context)
    {
        var buf = AcquireBuffer(512);
        using (var writer = new Utf8JsonWriter(buf))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WritePropertyName("id"u8);
            id.WriteTo(writer);
            writer.WritePropertyName("result"u8);
            JsonSerializer.Serialize(writer, context, ExtensionBridgeJsonContext.Default.ShellContextSnapshot);
            writer.WriteEndObject();
        }
        return FinishLine(buf);
    }

    public static byte[] SerializeHandshakeResultLine(
        JsonElement id,
        int protocolVersion,
        ShellContextSnapshot context,
        string[] grantedPermissions)
    {
        var buf = AcquireBuffer(512);
        var result = new JsonRpcHandshakeResult(protocolVersion, context, grantedPermissions);
        using (var writer = new Utf8JsonWriter(buf))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WritePropertyName("id"u8);
            id.WriteTo(writer);
            writer.WritePropertyName("result"u8);
            JsonSerializer.Serialize(writer, result, ExtensionBridgeJsonContext.Default.JsonRpcHandshakeResult);
            writer.WriteEndObject();
        }
        return FinishLine(buf);
    }

    public static byte[] SerializeErrorLine(JsonElement? id, int code, string message)
    {
        var buf = AcquireBuffer(256);
        using (var writer = new Utf8JsonWriter(buf))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            if (id.HasValue)
            {
                writer.WritePropertyName("id"u8);
                id.Value.WriteTo(writer);
            }
            writer.WritePropertyName("error"u8);
            writer.WriteStartObject();
            writer.WriteNumber("code"u8, code);
            writer.WriteString("message"u8, message);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return FinishLine(buf);
    }

    private static byte[] SerializeNotificationLine<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var buf = AcquireBuffer(512);
        using (var writer = new Utf8JsonWriter(buf))
        {
            JsonSerializer.Serialize(writer, value, typeInfo);
        }
        return FinishLine(buf);
    }

    private static byte[] FinishLine(ArrayBufferWriter<byte> buf)
    {
        var span = buf.GetSpan(1);
        span[0] = (byte)'\n';
        buf.Advance(1);
        byte[] result = buf.WrittenSpan.ToArray();
        if (buf.Capacity > 65_536)
        {
            _tlsWriter = null;
        }
        return result;
    }
}
