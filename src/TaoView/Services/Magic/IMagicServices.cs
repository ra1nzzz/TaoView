using System.Collections.Immutable;
using TaoView.Models;

namespace TaoView.Services;

public interface IAgentCliService
{
    ImmutableArray<AgentCliInfo> Current { get; }
    event Action<ImmutableArray<AgentCliInfo>>? Changed;
    Task<ImmutableArray<AgentCliInfo>> DetectAsync(bool forceRefresh = false, CancellationToken ct = default);
}

public interface IMagicWidgetService
{
    ImmutableArray<MagicEntry> Installed { get; }
    event Action<ImmutableArray<MagicEntry>>? InstalledChanged;

    Task<MagicGenerationResult> GenerateAsync(
        MagicGenerateRequest request,
        IProgress<MagicGenerationProgress>? progress = null,
        CancellationToken ct = default);

    void DiscardDraft(Guid ticket);

    Task<MagicResult<MagicEntry>> CommitAsync(MagicCommitRequest commit, CancellationToken ct = default);
    Task<MagicResult<MagicEntry>> ChangeAsync(MagicChangeRequest change, CancellationToken ct = default);
    Task<MagicResult<MagicInspection>> InspectAsync(Guid widgetId, CancellationToken ct = default);

    Task<MagicResult<IMagicSession>> OpenInstalledAsync(Guid widgetId, CancellationToken ct = default);
    Task<MagicResult<IMagicSession>> OpenPreviewAsync(Guid ticket, CancellationToken ct = default);

    Task<MagicDockAssetValidationResult> ValidateAndStageDockAssetAsync(string sourceFilePath, CancellationToken ct = default);
    MagicResult<MagicEntry> PushExternalState(Guid widgetId, IReadOnlyDictionary<string, object?> updates, bool persist = false);
    Task<MagicResult<MagicDraft>> StageManifestDraftAsync(
        string rawManifestJson,
        MagicSurface? surfaceOverride = null,
        MagicTopBarSlot? topBarSlot = null,
        string? localAssetPath = null,
        MagicDockFrameStyle dockFrameStyle = MagicDockFrameStyle.Squircle,
        CancellationToken ct = default);
}

public interface IMagicSession : IAsyncDisposable
{
    MagicSnapshot Current { get; }
    event Action<MagicSnapshot>? Changed;
    void SetActivity(MagicActivity activity);
    Task<MagicResult<MagicSnapshot>> DispatchAsync(MagicInput input, CancellationToken ct = default);
    Task<MagicResult<MagicSnapshot>> TestSourcesNowAsync(CancellationToken ct = default);
    void ReportRenderFault(long snapshotSequence, string errorDetail);
}
