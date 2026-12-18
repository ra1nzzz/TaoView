using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using TaoView.Models;

namespace TaoView.Services.Api;

internal sealed record LocalApiHealthDto(bool Ok, string Version, int Port);

internal sealed record LocalApiSurfaceStatDto(bool Enabled, int ActiveCount, int MaxEnabled);

internal sealed record LocalApiSurfacesResponseDto(
    LocalApiSurfaceStatDto Widget,
    LocalApiSurfaceStatDto Topbar,
    LocalApiSurfaceStatDto Dock);

internal sealed record LocalApiMagicItemDto(
    string WidgetId,
    string Title,
    string? Subtitle,
    string Surface,
    string TopBarSlot,
    int Order,
    string Size,
    string Icon,
    string AccentColor,
    bool Enabled,
    string Health,
    DateTimeOffset UpdatedUtc);

internal sealed record LocalApiMagicItemsResponseDto(List<LocalApiMagicItemDto> Items);

internal sealed record LocalApiOutcomeDto(bool Ok, string Outcome, string? Error);

internal sealed record LocalApiToggleOutcomeDto(bool Ok, bool Enabled, string? Error);

internal sealed record LocalApiErrorDetailDto(string Error, string Detail);

internal sealed record LocalApiDraftErrorDto(
    bool Ok,
    string Outcome,
    string? Error,
    ImmutableArray<MagicIssue> Issues);

internal sealed record LocalApiPermissionsDto(
    ImmutableArray<string> Capabilities,
    string[] ApprovedUrls,
    MagicLoopbackGrant[] LoopbackGrants);

internal sealed record LocalApiPendingApprovalDto(
    bool Ok,
    string Status,
    bool RequiresConfirmation,
    string Ticket,
    string WidgetId,
    string Title,
    string Surface,
    LocalApiPermissionsDto Permissions);

internal sealed record LocalApiInstalledDto(
    bool Ok,
    string Status,
    string WidgetId,
    string Title);

internal sealed record LocalApiEndpointFileDto(int Port, string BaseUrl, string Version);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false)]
[JsonSerializable(typeof(LocalApiHealthDto))]
[JsonSerializable(typeof(LocalApiSurfaceStatDto))]
[JsonSerializable(typeof(LocalApiSurfacesResponseDto))]
[JsonSerializable(typeof(LocalApiMagicItemDto))]
[JsonSerializable(typeof(LocalApiMagicItemsResponseDto))]
[JsonSerializable(typeof(LocalApiOutcomeDto))]
[JsonSerializable(typeof(LocalApiToggleOutcomeDto))]
[JsonSerializable(typeof(LocalApiErrorDetailDto))]
[JsonSerializable(typeof(LocalApiDraftErrorDto))]
[JsonSerializable(typeof(LocalApiPermissionsDto))]
[JsonSerializable(typeof(LocalApiPendingApprovalDto))]
[JsonSerializable(typeof(LocalApiInstalledDto))]
[JsonSerializable(typeof(LocalApiEndpointFileDto))]
internal partial class LocalApiJsonContext : JsonSerializerContext
{
    public static readonly LocalApiJsonContext Relaxed = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    public static readonly LocalApiJsonContext Indented = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
