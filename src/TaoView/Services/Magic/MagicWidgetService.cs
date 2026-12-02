using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaoView.Models;
using TaoView.Native;
using TaoView.Native.Magic;
using TaoView.Services.Magic;

namespace TaoView.Services;

/// <summary>
/// Full Magic Widget orchestrator:
/// - Single-flight generation via local Agent CLIs (agy -> codex -> claude -> gemini -> opencode -> kimi)
///   with auto-fallback, max-1 repair retry, 180s request cap, and zero-CLI guidance.
/// - Atomic per-widget persistence (&lt;DataDirectory&gt;\magic-widgets\&lt;id&gt;\) + right-column-first micro-grid placement.
/// - Single shared adaptive tick coordinator (0% idle CPU when no active timer/clock; 1Hz only when needed; 15s for HH:mm/date).
/// - Per-widget 3-faults/60s circuit breaker (Healthy -> Degraded -> Tripped) isolating any bad widget from TaoView host.
/// </summary>
public sealed class MagicWidgetService : IMagicWidgetService, IDisposable
{
    public const int MaxInstalledWidgets = 64;
    public const int MaxEnabledWidgets = 12;
    public const int MaxEnabledTopBarItems = 1;
    public const int MaxEnabledDockItems = 4;
    private const int PrimaryAttemptTimeoutMs = 38_000;
    private const int RepairAttemptTimeoutMs = 25_000;
    private const int TotalRequestTimeoutMs = 80_000;
    private const int MinRemainingBudgetMs = 20_000;
    private const int MaxFirstAttemptMsForRepair = 20_000;
    private const int MaxIssuesForRepair = 6;
    private const int MinRemainingBudgetForRepairMs = 25_000;
    private const int CircuitFaultThreshold = 3;
    private static readonly TimeSpan CircuitFaultWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DraftTtl = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan MinSourceRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TimeoutDemoteDuration = TimeSpan.FromMinutes(15);

    private static readonly Regex AuthFailRegex = new(
        @"authentication required|not logged in|unauthorized|\b401\b|credits_required|quota|login required|invalid api key",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IncompatibleCliRegex = new(
        @"unknown option|cannot combine|unrecognized option|unexpected argument",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RedactSecretRegex = new(
        @"(sk-[A-Za-z0-9_\-]{8,}|Bearer\s+[A-Za-z0-9._\-]+|eyJ[A-Za-z0-9_.\-]{16,}|gh[pousr]_[A-Za-z0-9_]{10,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TopBarSurfaceIntentRegex = new(
        @"顶栏|顶部栏|状态栏|topbar|top\s*bar|菜单栏",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DockSurfaceIntentRegex = new(
        @"\bdock\b|程序坞|底部栏|底座|贴纸|动图|\bgif\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static MagicSurface InferTargetSurface(MagicSurface? requested, string requirement, string? localAssetPath)
    {
        if (requested.HasValue) return requested.Value;
        if (!string.IsNullOrWhiteSpace(localAssetPath)) return MagicSurface.Dock;
        if (!string.IsNullOrWhiteSpace(requirement))
        {
            if (TopBarSurfaceIntentRegex.IsMatch(requirement)) return MagicSurface.TopBar;
            if (DockSurfaceIntentRegex.IsMatch(requirement)) return MagicSurface.Dock;
        }
        return MagicSurface.Widget;
    }

    private enum AttemptFailureKind { None, AuthFail, IncompatibleCli, EffortUnsupported, ToolLoop, Timeout, ExtractFail, ValidationFail, Other }

    private sealed record AttemptDiagRecord(
        string Provider,
        string? Version,
        int AttemptNumber,
        bool IsRepair,
        long ElapsedMs,
        int? ExitCode,
        string OutcomeCode,
        int IssuesCount,
        string Summary,
        string? StderrTail,
        string? DetailTail = null);

    private sealed class DraftEntry
    {
        public required MagicDraft Draft { get; init; }
        public required MagicCompiledPlan Plan { get; init; }
        public required MagicWidgetStateBag InitialState { get; init; }
        public required string Requirement { get; init; }
        public Guid? ReplaceWidgetId { get; init; }
        public string? StagedDockAssetPath { get; init; }
        public MagicDockFrameStyle DockFrameStyle { get; init; } = MagicDockFrameStyle.Squircle;
        public MagicSurface Surface { get; init; } = MagicSurface.Widget;
        public MagicTopBarSlot TopBarSlot { get; init; } = MagicTopBarSlot.Center;
    }

    private sealed class InstalledRecord
    {
        public required Guid WidgetId { get; init; }
        public required MagicWidgetMeta Meta { get; set; }
        public required MagicCompiledPlan Plan { get; set; }
        public required MagicWidgetStateBag State { get; set; }
        public MagicHealth Health { get; set; } = MagicHealth.Healthy;
        public List<DateTimeOffset> FaultTimestamps { get; } = new();
        public List<MagicIssue> RecentIssues { get; } = new();
        public Dictionary<string, MagicSourceDataSnapshot> Sources { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> LastSourceAttemptUtc { get; } = new(StringComparer.Ordinal);
        public MagicViewNode? LastGoodRoot { get; set; }
        public long SnapshotSequence { get; set; }
        public bool StateDirty { get; set; }
        public bool? ExternalActiveOverride { get; set; }
    }

    private readonly IConfigService _config;
    private readonly IShellCoordinator _shell;
    private readonly IDesktopItemsService _desktopItems;
    private readonly AgentCliService _agentClis;
    private readonly IMagicProcessRunner _runner;
    private readonly MagicStore _store;
    private readonly MagicSourceBroker _broker;
    private readonly MagicLoopbackBroker _loopbackBroker;
    private readonly MagicLanBroker _lanBroker;
    private readonly MagicXTimelineBroker _xTimelineBroker;

    private readonly object _lock = new();
    private readonly Dictionary<Guid, InstalledRecord> _records = new();
    private readonly Dictionary<Guid, DraftEntry> _drafts = new();
    private readonly List<MagicSessionImpl> _activeSessions = new();
    private readonly HashSet<MagicProvider> _sessionUnavailableProviders = new();
    private readonly Dictionary<MagicProvider, int> _consecutiveTimeouts = new();
    private readonly Dictionary<MagicProvider, DateTimeOffset> _demotedUntilUtc = new();
    private readonly System.Threading.Timer _coordinatorTimer;
    private readonly System.Threading.Timer _stateFlushTimer;

    private ImmutableArray<MagicEntry> _installed = ImmutableArray<MagicEntry>.Empty;
    private int _generating;
    private volatile bool _agyEffortUnsupported;
    private int _tickIntervalMs = Timeout.Infinite;
    private int _tickCounter;
    private bool _disposed;

    public ImmutableArray<MagicEntry> Installed => _installed;
    public event Action<ImmutableArray<MagicEntry>>? InstalledChanged;

    public MagicWidgetService(
        IConfigService config,
        IShellCoordinator shell,
        IDesktopItemsService desktopItems,
        IAgentCliService agentClis)
        : this(config, shell, desktopItems, (AgentCliService)agentClis, new MagicJobProcessRunner())
    {
    }

    internal MagicWidgetService(
        IConfigService config,
        IShellCoordinator shell,
        IDesktopItemsService desktopItems,
        AgentCliService agentClis,
        IMagicProcessRunner runner)
    {
        _config = config;
        _shell = shell;
        _desktopItems = desktopItems;
        _agentClis = agentClis;
        _runner = runner;
        _store = new MagicStore(config.DataDirectory);
        _broker = new MagicSourceBroker();
        _loopbackBroker = new MagicLoopbackBroker(() => _config.Current.LocalApi.Port);
        _lanBroker = new MagicLanBroker();
        _xTimelineBroker = new MagicXTimelineBroker(config.DataDirectory);

        _coordinatorTimer = new System.Threading.Timer(_ => OnCoordinatorTick(), null, Timeout.Infinite, Timeout.Infinite);
        _stateFlushTimer = new System.Threading.Timer(_ => FlushDirtyStates(), null, Timeout.Infinite, Timeout.Infinite);

        MagicJobProcessRunner.SweepStaleTempDirectoriesAsync();
        LoadInstalledFromDisk();
        _config.ConfigChanged += OnConfigChanged;
        _agentClis.Changed += OnAgentClisChanged;
    }

    private void OnAgentClisChanged(ImmutableArray<AgentCliInfo> _)
    {
        _agyEffortUnsupported = false;
        lock (_lock)
        {
            _sessionUnavailableProviders.Clear();
        }
    }

    public async Task<MagicGenerationResult> GenerateAsync(
        MagicGenerateRequest request,
        IProgress<MagicGenerationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Requirement))
        {
            return new MagicGenerationResult(
                MagicOutcome.Invalid, null, "请输入小组件需求描述",
                ImmutableArray<MagicAttempt>.Empty,
                ImmutableArray.Create(new MagicIssue("EMPTY_REQUIREMENT", "$", "需求不能为空")));
        }

        if (Interlocked.Exchange(ref _generating, 1) == 1)
        {
            return new MagicGenerationResult(
                MagicOutcome.Busy, null, "当前已有生成任务正在运行",
                ImmutableArray<MagicAttempt>.Empty, ImmutableArray<MagicIssue>.Empty);
        }

        var totalSw = Stopwatch.StartNew();
        long progressSeq = 0;
        var attempts = ImmutableArray.CreateBuilder<MagicAttempt>();
        var diagAttempts = new List<AttemptDiagRecord>();
        string trimmedReq = request.Requirement.Trim();
        MagicOutcome finalOutcome = MagicOutcome.Invalid;
        MagicSurface finalSurface = request.RequestedSurface ?? MagicSurface.Widget;
        string? finalErrorMsg = null;

        void Report(MagicProvider? provider, int attemptNum, MagicPhase phase, bool isRepair, string msg)
        {
            progress?.Report(new MagicGenerationProgress(
                request.RequestId,
                Interlocked.Increment(ref progressSeq),
                provider,
                attemptNum,
                phase,
                isRepair,
                totalSw.ElapsedMilliseconds,
                msg));
        }

        try
        {
            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(TotalRequestTimeoutMs);
            var token = totalCts.Token;

            Report(null, 0, MagicPhase.Discovering, false, "检测本机 Agent CLI…");
            var clis = await _agentClis.DetectAsync(forceRefresh: false, token).ConfigureAwait(false);

            List<AgentCliInfo> candidates;
            if (request.Provider == MagicProvider.Auto)
            {
                var nowUtc = DateTimeOffset.UtcNow;
                lock (_lock)
                {
                    // #205: Exclude OpenCode, Kimi, and session-unavailable providers from Auto chain; demote timed-out providers to tail
                    candidates = clis
                        .Where(c => c.Availability == MagicAvailability.Ready &&
                                    c.Provider != MagicProvider.OpenCode &&
                                    c.Provider != MagicProvider.Kimi &&
                                    !_sessionUnavailableProviders.Contains(c.Provider))
                        .OrderBy(c => _demotedUntilUtc.TryGetValue(c.Provider, out var until) && until > nowUtc ? 1 : 0)
                        .ToList();
                }
            }
            else if (request.Provider == MagicProvider.OpenCode)
            {
                const string opencodeMsg = "OpenCode 暂不支持无工具只读沙箱，请使用 agy / codex / claude";
                Report(request.Provider, 0, MagicPhase.Failed, false, opencodeMsg);
                finalOutcome = MagicOutcome.Unavailable;
                finalErrorMsg = opencodeMsg;
                return new MagicGenerationResult(MagicOutcome.Unavailable, null, opencodeMsg, ImmutableArray<MagicAttempt>.Empty, ImmutableArray<MagicIssue>.Empty);
            }
            else
            {
                var explicitCli = clis.FirstOrDefault(c => c.Provider == request.Provider);
                if (explicitCli is null || explicitCli.Availability != MagicAvailability.Ready)
                {
                    string reason = explicitCli is null ? "未找到指定 CLI" : $"{explicitCli.DisplayName} 当前不可用（{explicitCli.StatusText}）";
                    Report(request.Provider, 0, MagicPhase.Failed, false, reason);
                    finalOutcome = MagicOutcome.Unavailable;
                    finalErrorMsg = reason;
                    return new MagicGenerationResult(MagicOutcome.Unavailable, null, reason, ImmutableArray<MagicAttempt>.Empty, ImmutableArray<MagicIssue>.Empty);
                }
                candidates = new List<AgentCliInfo> { explicitCli };
            }

            if (candidates.Count == 0)
            {
                const string zeroMsg = "未检测到可用的本地 Agent CLI，请至少安装并登录一个（如 agy / codex / claude）";
                Report(null, 0, MagicPhase.Failed, false, zeroMsg);
                finalOutcome = MagicOutcome.Unavailable;
                finalErrorMsg = zeroMsg;
                return new MagicGenerationResult(MagicOutcome.Unavailable, null, zeroMsg, ImmutableArray<MagicAttempt>.Empty, ImmutableArray<MagicIssue>.Empty);
            }

            MagicSurface effectiveSurface = InferTargetSurface(request.RequestedSurface, trimmedReq, request.LocalAssetPath);
            finalSurface = effectiveSurface;
            MagicTopBarSlot effectiveTopBarSlot = MagicTopBarSlot.Center;

            // Validate optional Dock GIF/PNG asset early before invoking CLI
            MagicDockAssetValidationResult? stagedDockAsset = null;
            if (!string.IsNullOrWhiteSpace(request.LocalAssetPath))
            {
                stagedDockAsset = MagicDockAssetHelper.ValidateAndStage(request.LocalAssetPath, _config.DataDirectory);
                if (!stagedDockAsset.IsValid)
                {
                    string assetErr = stagedDockAsset.ErrorMessage ?? "本地图标素材校验失败";
                    Report(null, 0, MagicPhase.Failed, false, assetErr);
                    finalOutcome = MagicOutcome.Invalid;
                    finalErrorMsg = assetErr;
                    return new MagicGenerationResult(MagicOutcome.Invalid, null, assetErr, ImmutableArray<MagicAttempt>.Empty, ImmutableArray<MagicIssue>.Empty);
                }
            }

            // Stage 0: Directly fetch user-provided reference URL(s) (e.g. http://192.168.x.x:3000/llms.txt)
            // without ever invoking REA or letting the CLI enter tool loops!
            string? referenceDocContext = null;
            if (LocalAppDiscoveryService.HasExplicitUrl(trimmedReq))
            {
                Report(candidates[0].Provider, 0, MagicPhase.Discovering, false, "正在直接读取参考链接…");
                referenceDocContext = await _lanBroker
                    .FetchPromptReferencesAsync(trimmedReq, _config.Current.LocalApi.Port, token)
                    .ConfigureAwait(false);
            }

            // Stage A: Local app discovery + explicit-consent REA gate (NEVER silent setup!)
            string? localAppApiContext = null;
            MagicLocalAppProbe? appProbe = null;
            bool smtcOnlyMode = request.AllowSmtcOnlyFallback;

            if (!smtcOnlyMode && LocalAppDiscoveryService.HasLocalAppIntegrationIntent(trimmedReq))
            {
                var primaryProvider = candidates[0].Provider;
                Report(primaryProvider, 0, MagicPhase.DiscoveringApp, false, "检索本机应用与本地接口…");
                var discovery = LocalAppDiscoveryService.Discover(trimmedReq, primaryProvider);
                appProbe = discovery.Probe;

                if (discovery.Probe.HasStaticApiHints && !string.IsNullOrWhiteSpace(discovery.SanitizedApiContext))
                {
                    localAppApiContext = discovery.SanitizedApiContext;
                }
                else if (discovery.NeedsReaConsent)
                {
                    if (!request.AllowReaDeepAnalysis)
                    {
                        var consentReq = LocalAppDiscoveryService.BuildConsentRequest(
                            discovery.Probe, primaryProvider, canFallbackToSmtc: discovery.IsMediaAppIntent);
                        finalOutcome = MagicOutcome.NeedsReaConsent;
                        return new MagicGenerationResult(
                            MagicOutcome.NeedsReaConsent,
                            null,
                            "未检出明文接口文档，请选择授权深度分析或改用系统媒体接口",
                            ImmutableArray<MagicAttempt>.Empty,
                            ImmutableArray<MagicIssue>.Empty,
                            ReaConsent: consentReq,
                            AppProbe: appProbe);
                    }

                    // User explicitly approved REA deep analysis
                    var reaEnv = LocalAppDiscoveryService.CheckReaEnvironment(primaryProvider);
                    if (reaEnv.Status == ReaEnvStatus.NeedsSetup)
                    {
                        Report(primaryProvider, 0, MagicPhase.ReaSetup, false, "正在后台配置 REA 工具…");
                        var (setupOk, setupMsg) = await LocalAppDiscoveryService.RunReaSetupAsync(_runner, primaryProvider, token).ConfigureAwait(false);
                        if (!setupOk)
                        {
                            if (discovery.IsMediaAppIntent)
                            {
                                smtcOnlyMode = true;
                                Report(primaryProvider, 0, MagicPhase.FallingBack, false, $"{setupMsg}，已降级为系统媒体接口");
                            }
                            else
                            {
                                Report(primaryProvider, 0, MagicPhase.Failed, false, setupMsg);
                                finalOutcome = MagicOutcome.Unavailable;
                                return new MagicGenerationResult(MagicOutcome.Unavailable, null, setupMsg, ImmutableArray<MagicAttempt>.Empty, ImmutableArray<MagicIssue>.Empty, AppProbe: appProbe);
                            }
                        }
                    }
                    else if (reaEnv.Status == ReaEnvStatus.MissingNode)
                    {
                        if (discovery.IsMediaAppIntent)
                        {
                            smtcOnlyMode = true;
                        }
                        else
                        {
                            const string noNodeMsg = "未检测到 Node.js / npx，无法运行 REA 深度分析";
                            Report(primaryProvider, 0, MagicPhase.Failed, false, noNodeMsg);
                            finalOutcome = MagicOutcome.Unavailable;
                            return new MagicGenerationResult(MagicOutcome.Unavailable, null, noNodeMsg, ImmutableArray<MagicAttempt>.Empty, ImmutableArray<MagicIssue>.Empty, AppProbe: appProbe);
                        }
                    }

                    if (!smtcOnlyMode)
                    {
                        Report(primaryProvider, 0, MagicPhase.ReaAnalyzing, false, "正在分析本机应用…");
                        if (!string.IsNullOrWhiteSpace(discovery.Probe.InstallDir))
                        {
                            localAppApiContext = $"LOCAL APP TARGET: {discovery.Probe.AppDisplayName ?? discovery.Probe.AppQuery} at {discovery.Probe.InstallDir}. " +
                                (discovery.Probe.ListeningPorts.Length > 0 ? $"Listening ports: {string.Join(", ", discovery.Probe.ListeningPorts)}. " : "") +
                                "Prefer builtin://smtc if no confirmed loopback API port is known.";
                        }
                        else if (discovery.IsMediaAppIntent)
                        {
                            smtcOnlyMode = true;
                        }
                    }
                }
                else if (discovery.IsMediaAppIntent && string.IsNullOrWhiteSpace(discovery.Probe.AppQuery))
                {
                    smtcOnlyMode = true;
                }
            }

            string? existingManifestJson = null;
            MagicWidgetStateBag? existingState = null;
            Guid targetWidgetId = request.ReplaceWidgetId ?? Guid.NewGuid();
            if (request.ReplaceWidgetId.HasValue)
            {
                lock (_lock)
                {
                    if (_records.TryGetValue(request.ReplaceWidgetId.Value, out var rec))
                    {
                        existingManifestJson = rec.Plan.FormattedManifestJson;
                        existingState = rec.State.Clone();
                        if (!request.RequestedSurface.HasValue) effectiveSurface = rec.Meta.Surface;
                        if (!request.TopBarSlot.HasValue) effectiveTopBarSlot = rec.Meta.TopBarSlot;
                    }
                }
            }
            finalSurface = effectiveSurface;

            string requirement = trimmedReq;
            if (requirement.Length > 2000) requirement = requirement[..2000];

            bool repairUsedGlobally = false;
            int attemptCounter = 0;
            ImmutableArray<MagicIssue> lastIssues = ImmutableArray<MagicIssue>.Empty;
            string lastFailureMsg = "生成失败";
            bool anyTimedOut = false;

            for (int ci = 0; ci < candidates.Count; ci++)
            {
                if (ct.IsCancellationRequested)
                {
                    Report(null, attemptCounter, MagicPhase.Cancelled, false, "已取消生成");
                    finalOutcome = MagicOutcome.Cancelled;
                    return new MagicGenerationResult(MagicOutcome.Cancelled, null, "已取消生成", attempts.ToImmutable(), lastIssues, AppProbe: appProbe);
                }

                long remainingBudget = TotalRequestTimeoutMs - totalSw.ElapsedMilliseconds;
                if (ci > 0 && remainingBudget < MinRemainingBudgetMs)
                {
                    break;
                }

                var cliInfo = candidates[ci];
                var cliExec = _agentClis.GetExecutable(cliInfo.Provider);
                if (cliExec is null) continue;

                attemptCounter++;
                bool useTransport = MagicProviderAdapters.UsesTransportSchema(cliInfo.Provider);
                string prompt = MagicSchema.BuildGenerationPrompt(
                    requirement, request.RequestedSize, existingManifestJson, useTransport,
                    effectiveSurface, effectiveTopBarSlot, localAppApiContext, smtcOnlyMode, referenceDocContext);
                int primaryTimeout = (int)Math.Min(PrimaryAttemptTimeoutMs, Math.Max(5_000, remainingBudget));
                bool omitEffort = cliInfo.Provider == MagicProvider.Agy && _agyEffortUnsupported;

                var attemptRes = await ExecuteSingleAttemptAsync(
                    cliInfo, cliExec, prompt, targetWidgetId, request.RequestedSize,
                    effectiveSurface, effectiveTopBarSlot,
                    attemptCounter, isRepair: false, primaryTimeout, attempts, diagAttempts, Report, token,
                    omitEffortFlag: omitEffort).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    Report(cliInfo.Provider, attemptCounter, MagicPhase.Cancelled, false, "已取消生成");
                    finalOutcome = MagicOutcome.Cancelled;
                    finalErrorMsg = "已取消生成";
                    return new MagicGenerationResult(MagicOutcome.Cancelled, null, "已取消生成", attempts.ToImmutable(), lastIssues, AppProbe: appProbe);
                }

                if (attemptRes.FailureKind == AttemptFailureKind.EffortUnsupported)
                {
                    _agyEffortUnsupported = true;
                    TaoLog.Warn("MagicWidget", $"Agy rejected --effort flag ({attemptRes.ElapsedMs}ms); caching omitEffortFlag=true and retrying.");
                    long remAfterEffort = TotalRequestTimeoutMs - totalSw.ElapsedMilliseconds;
                    if (!token.IsCancellationRequested && remAfterEffort >= 15_000)
                    {
                        Report(cliInfo.Provider, attemptCounter, MagicPhase.Starting, false, "agy 当前模型不支持 --effort，自动移除该参数重试…");
                        attemptCounter++;
                        int retryTimeout = (int)Math.Min(PrimaryAttemptTimeoutMs, Math.Max(15_000, remAfterEffort));
                        attemptRes = await ExecuteSingleAttemptAsync(
                            cliInfo, cliExec, prompt, targetWidgetId, request.RequestedSize,
                            effectiveSurface, effectiveTopBarSlot,
                            attemptCounter, isRepair: false, retryTimeout, attempts, diagAttempts, Report, token,
                            omitEffortFlag: true).ConfigureAwait(false);

                        if (ct.IsCancellationRequested)
                        {
                            Report(cliInfo.Provider, attemptCounter, MagicPhase.Cancelled, false, "已取消生成");
                            finalOutcome = MagicOutcome.Cancelled;
                            finalErrorMsg = "已取消生成";
                            return new MagicGenerationResult(MagicOutcome.Cancelled, null, "已取消生成", attempts.ToImmutable(), lastIssues, AppProbe: appProbe);
                        }
                    }
                }

                if (attemptRes.Unsupported)
                {
                    const string unsupMsg = "该需求超出安全桌面小组件边界";
                    Report(cliInfo.Provider, attemptCounter, MagicPhase.Failed, false, unsupMsg);
                    finalOutcome = MagicOutcome.UnsupportedRequest;
                    finalErrorMsg = unsupMsg;
                    return new MagicGenerationResult(MagicOutcome.UnsupportedRequest, null, unsupMsg, attempts.ToImmutable(), attemptRes.Issues, AppProbe: appProbe);
                }

                // Update provider health counters on failure/success
                if (attemptRes.Ok)
                {
                    lock (_lock)
                    {
                        _consecutiveTimeouts[cliInfo.Provider] = 0;
                        _demotedUntilUtc.Remove(cliInfo.Provider);
                    }
                }
                else
                {
                    HandleProviderFailureTracking(cliInfo.Provider, attemptRes.FailureKind);
                    if (attemptRes.FailureKind == AttemptFailureKind.Timeout) anyTimedOut = true;
                }

                // #205 strict repair gate: ONLY ValidationFail AND firstAttempt < 20s AND issues <= 6 AND remainingBudget >= 25s
                long remainingAfterPrimary = TotalRequestTimeoutMs - totalSw.ElapsedMilliseconds;
                bool allowRepair = !attemptRes.Ok &&
                                   attemptRes.FailureKind == AttemptFailureKind.ValidationFail &&
                                   !repairUsedGlobally &&
                                   !string.IsNullOrEmpty(attemptRes.CandidateJson) &&
                                   !attemptRes.Issues.IsDefaultOrEmpty &&
                                   attemptRes.Issues.Length <= MaxIssuesForRepair &&
                                   attemptRes.ElapsedMs < MaxFirstAttemptMsForRepair &&
                                   remainingAfterPrimary >= MinRemainingBudgetForRepairMs &&
                                   !token.IsCancellationRequested;

                if (allowRepair)
                {
                    repairUsedGlobally = true;
                    attemptCounter++;
                    string repairPrompt = MagicSchema.BuildRepairPrompt(requirement, request.RequestedSize, attemptRes.CandidateJson!, attemptRes.Issues, useTransport);
                    int repairTimeout = (int)Math.Min(RepairAttemptTimeoutMs, Math.Max(5_000, remainingAfterPrimary));

                    attemptRes = await ExecuteSingleAttemptAsync(
                        cliInfo, cliExec, repairPrompt, targetWidgetId, request.RequestedSize,
                        effectiveSurface, effectiveTopBarSlot,
                        attemptCounter, isRepair: true, repairTimeout, attempts, diagAttempts, Report, token,
                        omitEffortFlag: cliInfo.Provider == MagicProvider.Agy && _agyEffortUnsupported).ConfigureAwait(false);

                    if (ct.IsCancellationRequested)
                    {
                        Report(cliInfo.Provider, attemptCounter, MagicPhase.Cancelled, true, "已取消生成");
                        finalOutcome = MagicOutcome.Cancelled;
                        finalErrorMsg = "已取消生成";
                        return new MagicGenerationResult(MagicOutcome.Cancelled, null, "已取消生成", attempts.ToImmutable(), lastIssues, AppProbe: appProbe);
                    }
                    if (attemptRes.Unsupported)
                    {
                        const string unsupMsg = "该需求超出安全桌面小组件边界";
                        Report(cliInfo.Provider, attemptCounter, MagicPhase.Failed, true, unsupMsg);
                        finalOutcome = MagicOutcome.UnsupportedRequest;
                        finalErrorMsg = unsupMsg;
                        return new MagicGenerationResult(MagicOutcome.UnsupportedRequest, null, unsupMsg, attempts.ToImmutable(), attemptRes.Issues, AppProbe: appProbe);
                    }
                    if (!attemptRes.Ok)
                    {
                        HandleProviderFailureTracking(cliInfo.Provider, attemptRes.FailureKind);
                        if (attemptRes.FailureKind == AttemptFailureKind.Timeout) anyTimedOut = true;
                    }
                }

                if (attemptRes.Ok && attemptRes.Plan is not null)
                {
                    var plan = attemptRes.Plan;
                    var nowUtc = DateTimeOffset.UtcNow;
                    var (initialState, resetKeys) = MagicReducer.MigrateState(plan, existingState, nowUtc);
                    var ticket = Guid.NewGuid();

                    MagicDockItemSpec? draftDockSpec = plan.DockSpec;
                    if (effectiveSurface == MagicSurface.Dock)
                    {
                        draftDockSpec = new MagicDockItemSpec(
                            FrameStyle: request.DockFrameStyle,
                            AssetFileName: stagedDockAsset is not null ? Path.GetFileName(stagedDockAsset.StagedPath) : plan.DockSpec?.AssetFileName,
                            AssetFullPath: stagedDockAsset?.StagedPath ?? plan.DockSpec?.AssetFullPath,
                            Tooltip: plan.DockSpec?.Tooltip ?? plan.Title,
                            BadgeText: plan.DockSpec?.BadgeText,
                            IsAnimatedGif: stagedDockAsset?.IsAnimatedGif ?? false);
                    }

                    var draft = new MagicDraft(
                        Ticket: ticket,
                        WidgetId: plan.WidgetId,
                        Digest: plan.Digest,
                        Size: plan.Size,
                        Title: plan.Title,
                        Icon: plan.Icon,
                        AccentColor: plan.AccentColor,
                        Permissions: plan.Permissions,
                        GeneratedBy: cliInfo.Provider,
                        ProviderVersion: cliInfo.Version,
                        ExpiresUtc: nowUtc.Add(DraftTtl),
                        ResetStateKeys: resetKeys,
                        Surface: effectiveSurface,
                        TopBarSlot: effectiveTopBarSlot,
                        DockSpec: draftDockSpec,
                        HideWhenIdle: plan.HideWhenIdle,
                        IsWideTextTopBar: plan.IsWideTextTopBar);

                    lock (_lock)
                    {
                        PruneExpiredDraftsLocked();
                        _drafts[ticket] = new DraftEntry
                        {
                            Draft = draft,
                            Plan = plan,
                            InitialState = initialState,
                            Requirement = requirement,
                            ReplaceWidgetId = request.ReplaceWidgetId,
                            StagedDockAssetPath = stagedDockAsset?.StagedPath,
                            DockFrameStyle = request.DockFrameStyle,
                            Surface = effectiveSurface,
                            TopBarSlot = effectiveTopBarSlot
                        };
                    }

                    Report(cliInfo.Provider, attemptCounter, MagicPhase.PreviewReady, false, $"已由 {cliInfo.Provider} 生成就绪");
                    finalOutcome = MagicOutcome.Ok;
                    return new MagicGenerationResult(MagicOutcome.Ok, draft, null, attempts.ToImmutable(), ImmutableArray<MagicIssue>.Empty, AppProbe: appProbe);
                }

                lastIssues = attemptRes.Issues;
                lastFailureMsg = attemptRes.Error;

                long remForNext = TotalRequestTimeoutMs - totalSw.ElapsedMilliseconds;
                if (ci + 1 < candidates.Count &&
                    request.Provider == MagicProvider.Auto &&
                    !token.IsCancellationRequested &&
                    remForNext >= MinRemainingBudgetMs)
                {
                    var nextCli = candidates[ci + 1];
                    Report(nextCli.Provider, attemptCounter, MagicPhase.FallingBack, false, $"{cliInfo.Provider} 失败，切换至 {nextCli.Provider}…");
                }
                else if ((attemptRes.FailureKind == AttemptFailureKind.Timeout || anyTimedOut) &&
                         (totalCts.IsCancellationRequested || remForNext < MinRemainingBudgetMs) &&
                         !ct.IsCancellationRequested)
                {
                    Report(cliInfo.Provider, attemptCounter, MagicPhase.Failed, false, "生成超时");
                    finalOutcome = MagicOutcome.TimedOut;
                    finalErrorMsg = "生成超时，请稍后重试";
                    return new MagicGenerationResult(MagicOutcome.TimedOut, null, "生成超时，请稍后重试", attempts.ToImmutable(), lastIssues);
                }
            }

            if (anyTimedOut && lastIssues.IsDefaultOrEmpty)
            {
                Report(null, attemptCounter, MagicPhase.Failed, false, "生成超时");
                finalOutcome = MagicOutcome.TimedOut;
                finalErrorMsg = "生成超时，请稍后重试";
                return new MagicGenerationResult(MagicOutcome.TimedOut, null, "生成超时，请稍后重试", attempts.ToImmutable(), lastIssues);
            }

            Report(null, attemptCounter, MagicPhase.Failed, false, lastFailureMsg);
            finalOutcome = MagicOutcome.Invalid;
            finalErrorMsg = lastFailureMsg;
            return new MagicGenerationResult(MagicOutcome.Invalid, null, lastFailureMsg, attempts.ToImmutable(), lastIssues);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Report(null, 0, MagicPhase.Cancelled, false, "已取消生成");
            finalOutcome = MagicOutcome.Cancelled;
            finalErrorMsg = "已取消生成";
            return new MagicGenerationResult(MagicOutcome.Cancelled, null, "已取消生成", attempts.ToImmutable(), ImmutableArray<MagicIssue>.Empty);
        }
        catch (OperationCanceledException)
        {
            Report(null, 0, MagicPhase.Failed, false, "生成超时");
            finalOutcome = MagicOutcome.TimedOut;
            finalErrorMsg = "生成超时";
            return new MagicGenerationResult(MagicOutcome.TimedOut, null, "生成超时", attempts.ToImmutable(), ImmutableArray<MagicIssue>.Empty);
        }
        finally
        {
            totalSw.Stop();
            WriteLastGenerationDiagnosticsSafe(
                trimmedReq,
                request.Provider,
                request.RequestedSize,
                finalSurface,
                finalOutcome,
                finalErrorMsg,
                totalSw.ElapsedMilliseconds,
                diagAttempts);
            Interlocked.Exchange(ref _generating, 0);
        }
    }

    private void HandleProviderFailureTracking(MagicProvider provider, AttemptFailureKind kind)
    {
        lock (_lock)
        {
            if (kind is AttemptFailureKind.AuthFail or AttemptFailureKind.IncompatibleCli)
            {
                _sessionUnavailableProviders.Add(provider);
            }
            else if (kind == AttemptFailureKind.Timeout)
            {
                int count = _consecutiveTimeouts.TryGetValue(provider, out var prev) ? prev + 1 : 1;
                _consecutiveTimeouts[provider] = count;
                if (count >= 2)
                {
                    _demotedUntilUtc[provider] = DateTimeOffset.UtcNow.Add(TimeoutDemoteDuration);
                }
            }
        }
    }

    private sealed record SingleAttemptResult(
        bool Ok,
        MagicCompiledPlan? Plan,
        bool Unsupported,
        string? CandidateJson,
        ImmutableArray<MagicIssue> Issues,
        string Error,
        AttemptFailureKind FailureKind,
        long ElapsedMs);

    private async Task<SingleAttemptResult> ExecuteSingleAttemptAsync(
        AgentCliInfo cliInfo,
        MagicCliExecutable cliExec,
        string prompt,
        Guid widgetId,
        MagicSize? requestedSize,
        MagicSurface requestedSurface,
        MagicTopBarSlot requestedTopBarSlot,
        int attemptNum,
        bool isRepair,
        int timeoutMs,
        ImmutableArray<MagicAttempt>.Builder attempts,
        List<AttemptDiagRecord> diagAttempts,
        Action<MagicProvider?, int, MagicPhase, bool, string> report,
        CancellationToken ct,
        bool omitEffortFlag = false)
    {
        string attemptDir = Path.Combine(MagicJobProcessRunner.GetTempBaseRoot(), Guid.NewGuid().ToString("N"));
        try
        {
            report(cliInfo.Provider, attemptNum, isRepair ? MagicPhase.Repairing : MagicPhase.Starting, isRepair,
                isRepair ? $"正在用 {cliInfo.Provider} 修复结构…" : $"正在用 {cliInfo.Provider} 生成…");

            var (spec, outFile) = MagicProviderAdapters.BuildProcessSpec(cliExec, prompt, attemptDir, timeoutMs, omitEffortFlag);
            report(cliInfo.Provider, attemptNum, isRepair ? MagicPhase.Repairing : MagicPhase.Generating, isRepair,
                isRepair ? $"{cliInfo.Provider} 修复中…" : $"{cliInfo.Provider} 生成中…");

            var procRes = await _runner.RunAsync(spec, ct).ConfigureAwait(false);
            string? redactedStderrTail = RedactTail(procRes.Stderr, 512);

            if (!procRes.Started)
            {
                string err = procRes.StartError ?? "启动失败";
                RecordAttempt(cliInfo, attemptNum, isRepair, "START_FAILED", null, procRes.ElapsedMs, 0, err, redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, err, AttemptFailureKind.Other, procRes.ElapsedMs);
            }
            if (procRes.Cancelled)
            {
                RecordAttempt(cliInfo, attemptNum, isRepair, "CANCELLED", procRes.ExitCode, procRes.ElapsedMs, 0, "已取消", redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, "已取消", AttemptFailureKind.Other, procRes.ElapsedMs);
            }
            if (procRes.AbortedByStderrToken)
            {
                string reason = $"检测到工具调用循环（{procRes.MatchedAbortToken ?? "ToolLoop"}），已中止";
                RecordAttempt(cliInfo, attemptNum, isRepair, "TOOL_LOOP", procRes.ExitCode, procRes.ElapsedMs, 0, reason, redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 触发工具循环", AttemptFailureKind.ToolLoop, procRes.ElapsedMs);
            }
            if (procRes.TimedOut)
            {
                RecordAttempt(cliInfo, attemptNum, isRepair, "TIMED_OUT", procRes.ExitCode, procRes.ElapsedMs, 0, "响应超时", redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 响应超时", AttemptFailureKind.Timeout, procRes.ElapsedMs);
            }
            if (procRes.OutputLimitExceeded)
            {
                RecordAttempt(cliInfo, attemptNum, isRepair, "OUTPUT_LIMIT", procRes.ExitCode, procRes.ElapsedMs, 0, "输出超限", redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, "CLI 输出超出安全上限", AttemptFailureKind.Other, procRes.ElapsedMs);
            }

            if (procRes.ExitCode != 0)
            {
                string combined = $"{procRes.Stderr}\n{procRes.Stdout}";
                string errSnippet = FirstLine(procRes.Stderr, procRes.Stdout, $"退出码 {procRes.ExitCode}");
                if (AuthFailRegex.IsMatch(combined))
                {
                    RecordAttempt(cliInfo, attemptNum, isRepair, "AUTH_FAILED", procRes.ExitCode, procRes.ElapsedMs, 0, errSnippet, redactedStderrTail, null, attempts, diagAttempts);
                    return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 未登录或凭据无效", AttemptFailureKind.AuthFail, procRes.ElapsedMs);
                }
                if (cliInfo.Provider == MagicProvider.Agy &&
                    !omitEffortFlag &&
                    MagicProviderAdapters.IsEffortUnsupportedError(procRes.Stderr, procRes.Stdout))
                {
                    RecordAttempt(cliInfo, attemptNum, isRepair, "EFFORT_UNSUPPORTED", procRes.ExitCode, procRes.ElapsedMs, 0, errSnippet, redactedStderrTail, null, attempts, diagAttempts);
                    return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 当前模型不支持 --effort，将移除该参数重试", AttemptFailureKind.EffortUnsupported, procRes.ElapsedMs);
                }
                if (procRes.ElapsedMs < 3_000 && IncompatibleCliRegex.IsMatch(combined))
                {
                    RecordAttempt(cliInfo, attemptNum, isRepair, "INCOMPATIBLE_CLI", procRes.ExitCode, procRes.ElapsedMs, 0, errSnippet, redactedStderrTail, null, attempts, diagAttempts);
                    return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 参数不兼容", AttemptFailureKind.IncompatibleCli, procRes.ElapsedMs);
                }

                RecordAttempt(cliInfo, attemptNum, isRepair, "NON_ZERO_EXIT", procRes.ExitCode, procRes.ElapsedMs, 0, errSnippet, redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 调用失败：{errSnippet}", AttemptFailureKind.Other, procRes.ElapsedMs);
            }

            report(cliInfo.Provider, attemptNum, MagicPhase.Extracting, isRepair, "解析生成结果…");
            var (extractedOk, candidateJson, isUnsupported, extractErr) =
                MagicProviderAdapters.ExtractCandidateJson(cliInfo.Provider, procRes.Stdout, outFile);

            if (isUnsupported)
            {
                RecordAttempt(cliInfo, attemptNum, isRepair, "UNSUPPORTED", 0, procRes.ElapsedMs, 0, "需求超出安全边界", redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, true, candidateJson, ImmutableArray<MagicIssue>.Empty, "该需求超出安全桌面小组件边界", AttemptFailureKind.Other, procRes.ElapsedMs);
            }
            if (!extractedOk)
            {
                if (AuthFailRegex.IsMatch(extractErr))
                {
                    RecordAttempt(cliInfo, attemptNum, isRepair, "AUTH_FAILED", 0, procRes.ElapsedMs, 0, extractErr, redactedStderrTail, null, attempts, diagAttempts);
                    return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 未登录或额度不足", AttemptFailureKind.AuthFail, procRes.ElapsedMs);
                }
                string? stdoutTail = RedactTail(procRes.Stdout, 512);
                RecordAttempt(cliInfo, attemptNum, isRepair, "EXTRACT_FAILED", 0, procRes.ElapsedMs, 0, extractErr, redactedStderrTail, stdoutTail, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, extractErr, AttemptFailureKind.ExtractFail, procRes.ElapsedMs);
            }

            report(cliInfo.Provider, attemptNum, MagicPhase.Validating, isRepair, "校验安全边界…");
            var validated = MagicValidator.ValidateAndCompile(
                candidateJson, widgetId, requestedSize, requestedSurface, requestedTopBarSlot, _config.Current.LocalApi.Port);
            if (validated.Outcome != MagicOutcome.Ok || validated.Value is null)
            {
                string vErr = validated.ErrorMessage ?? "结构校验失败";
                string? issuesDetail = validated.Issues.IsDefaultOrEmpty
                    ? null
                    : RedactTail(string.Join("; ", validated.Issues.Take(5).Select(i => $"{i.Code}@{i.Pointer}: {i.Message}")), 512);
                RecordAttempt(cliInfo, attemptNum, isRepair, "VALIDATION_FAILED", 0, procRes.ElapsedMs, validated.Issues.Length, vErr, redactedStderrTail, issuesDetail, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, candidateJson, validated.Issues, vErr, AttemptFailureKind.ValidationFail, procRes.ElapsedMs);
            }

            RecordAttempt(cliInfo, attemptNum, isRepair, "OK", 0, procRes.ElapsedMs, 0, "生成成功", redactedStderrTail, null, attempts, diagAttempts);
            return new SingleAttemptResult(true, validated.Value, false, candidateJson, ImmutableArray<MagicIssue>.Empty, string.Empty, AttemptFailureKind.None, procRes.ElapsedMs);
        }
        finally
        {
            TryDeleteDir(attemptDir);
        }
    }

    private static void RecordAttempt(
        AgentCliInfo cliInfo,
        int attemptNum,
        bool isRepair,
        string outcomeCode,
        int? exitCode,
        long elapsedMs,
        int issuesCount,
        string summary,
        string? stderrTail,
        string? detailTail,
        ImmutableArray<MagicAttempt>.Builder attempts,
        List<AttemptDiagRecord> diagAttempts)
    {
        attempts.Add(new MagicAttempt(cliInfo.Provider, cliInfo.Version, attemptNum, isRepair, outcomeCode, exitCode, elapsedMs, summary));
        diagAttempts.Add(new AttemptDiagRecord(
            cliInfo.Provider.ToString(),
            cliInfo.Version,
            attemptNum,
            isRepair,
            elapsedMs,
            exitCode,
            outcomeCode,
            issuesCount,
            summary.Length > 240 ? summary[..240] : summary,
            stderrTail,
            detailTail));
    }

    private void WriteLastGenerationDiagnosticsSafe(
        string requirement,
        MagicProvider requestedProvider,
        MagicSize? requestedSize,
        MagicSurface surface,
        MagicOutcome outcome,
        string? errorMessage,
        long totalElapsedMs,
        List<AttemptDiagRecord> attempts)
    {
        try
        {
            string dir = Path.Combine(_config.DataDirectory, "magic-widgets");
            Directory.CreateDirectory(dir);
            string targetPath = Path.Combine(dir, "last-generation.json");
            string tmpPath = targetPath + ".tmp";

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(requirement));
            string sha8 = Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
            var nowUtc = DateTimeOffset.UtcNow;
            string? redactedError = RedactTail(errorMessage, 300);

            var payload = new
            {
                timestampUtc = nowUtc,
                outcome = outcome.ToString(),
                requestedProvider = requestedProvider.ToString(),
                requestedSize = requestedSize?.ToPresetString(),
                surface = surface.ToString(),
                errorMessage = redactedError,
                promptLen = requirement.Length,
                promptSha8 = sha8,
                totalElapsedMs,
                attempts
            };

            var utf8NoBom = new UTF8Encoding(false);
            string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            if (Encoding.UTF8.GetByteCount(json) > 16_384)
            {
                var trimmedPayload = new
                {
                    timestampUtc = nowUtc,
                    outcome = outcome.ToString(),
                    requestedProvider = requestedProvider.ToString(),
                    requestedSize = requestedSize?.ToPresetString(),
                    surface = surface.ToString(),
                    errorMessage = redactedError,
                    promptLen = requirement.Length,
                    promptSha8 = sha8,
                    totalElapsedMs,
                    attempts = attempts.Select(a => a with { StderrTail = null, DetailTail = null }).ToList()
                };
                json = JsonSerializer.Serialize(trimmedPayload, new JsonSerializerOptions { WriteIndented = true });
            }

            File.WriteAllText(tmpPath, json, utf8NoBom);
            File.Move(tmpPath, targetPath, overwrite: true);

            // Append compact single-line entry to generation-history.jsonl with 512 KiB / 100-line rotation
            string historyPath = Path.Combine(dir, "generation-history.jsonl");
            if (File.Exists(historyPath) && new FileInfo(historyPath).Length > 524_288)
            {
                string[] existingLines = File.ReadAllLines(historyPath, Encoding.UTF8);
                int keepStart = Math.Max(0, existingLines.Length - 100);
                string historyTmp = historyPath + ".tmp";
                File.WriteAllLines(historyTmp, existingLines.Skip(keepStart), utf8NoBom);
                File.Move(historyTmp, historyPath, overwrite: true);
            }

            string jsonLine = JsonSerializer.Serialize(payload);
            if (Encoding.UTF8.GetByteCount(jsonLine) > 16_384)
            {
                var trimmedLinePayload = new
                {
                    timestampUtc = nowUtc,
                    outcome = outcome.ToString(),
                    requestedProvider = requestedProvider.ToString(),
                    requestedSize = requestedSize?.ToPresetString(),
                    surface = surface.ToString(),
                    errorMessage = redactedError,
                    promptLen = requirement.Length,
                    promptSha8 = sha8,
                    totalElapsedMs,
                    attempts = attempts.Select(a => a with { StderrTail = null, DetailTail = null }).ToList()
                };
                jsonLine = JsonSerializer.Serialize(trimmedLinePayload);
            }

            File.AppendAllText(historyPath, jsonLine + Environment.NewLine, utf8NoBom);

            string attemptCodes = attempts.Count == 0
                ? "none"
                : string.Join(" -> ", attempts.Select(a => $"{a.Provider}:{a.OutcomeCode}"));
            string logMsg = $"Generation {outcome} (provider={requestedProvider}, surface={surface}, elapsed={totalElapsedMs}ms, attempts=[{attemptCodes}])";
            if (!string.IsNullOrWhiteSpace(redactedError))
                logMsg += $" err={redactedError}";

            if (outcome == MagicOutcome.Ok)
                TaoLog.Info("MagicWidget", logMsg);
            else
                TaoLog.Warn("MagicWidget", logMsg);
        }
        catch { }
    }

    internal static string? RedactTail(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string tail = text.Length > maxChars ? text[^maxChars..] : text;
        return RedactSecretRegex.Replace(tail, "***").Trim();
    }

    public Task<MagicDockAssetValidationResult> ValidateAndStageDockAssetAsync(string sourceFilePath, CancellationToken ct = default)
        => Task.FromResult(MagicDockAssetHelper.ValidateAndStage(sourceFilePath, _config.DataDirectory));

    public MagicResult<MagicEntry> PushExternalState(Guid widgetId, IReadOnlyDictionary<string, object?> updates, bool persist = false)
    {
        InstalledRecord? rec;
        List<MagicSessionImpl> sessions;
        bool anyChanged = false;

        lock (_lock)
        {
            if (!_records.TryGetValue(widgetId, out rec))
                return new MagicResult<MagicEntry>(MagicOutcome.NotFound, null, "未找到小组件");
            if (rec.Health == MagicHealth.Tripped)
                return new MagicResult<MagicEntry>(MagicOutcome.Invalid, null, "小组件已安全隔离");

            bool hasExplicitActive = false;
            bool explicitActiveVal = false;
            bool pushedNonEmptyText = false;

            foreach (var (key, rawVal) in updates)
            {
                // #303: Support external Local API /state `active: true/false` even when not declared in manifest state
                if (key.Equals("active", StringComparison.OrdinalIgnoreCase) && rawVal is bool activeFlag)
                {
                    hasExplicitActive = true;
                    explicitActiveVal = activeFlag;
                    rec.ExternalActiveOverride = activeFlag;
                    anyChanged = true;
                }

                if (!rec.Plan.StateSpecs.TryGetValue(key, out var spec)) continue;
                if (spec.Kind is not (MagicValueKind.String or MagicValueKind.Number or MagicValueKind.Boolean)) continue;

                object coerced = MagicValidator.CoerceScalar(rawVal ?? spec.DefaultValue, spec.Kind);
                if (coerced is string str)
                {
                    str = MagicValidator.StripControlChars(str);
                    if (str.Length > MagicValidator.MaxStringLen) str = str[..MagicValidator.MaxStringLen];
                    coerced = str;
                    if (!string.IsNullOrWhiteSpace(str))
                        pushedNonEmptyText = true;
                }
                rec.State.Values[key] = coerced;
                anyChanged = true;
            }

            // #303: Pushing non-empty text without explicit `active: false` auto-reactivates idle-hidden TopBar items
            if (!hasExplicitActive && pushedNonEmptyText && rec.ExternalActiveOverride == false)
            {
                rec.ExternalActiveOverride = null;
            }
            else if (hasExplicitActive && explicitActiveVal)
            {
                rec.ExternalActiveOverride = true;
            }

            if (anyChanged && persist)
            {
                rec.StateDirty = true;
                _stateFlushTimer.Change(250, Timeout.Infinite);
            }
            sessions = _activeSessions.Where(s => !s.IsPreview && s.WidgetId == widgetId).ToList();
        }

        if (anyChanged)
        {
            foreach (var s in sessions) s.RefreshAndBroadcast();
        }
        return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
    }

    public Task<MagicResult<MagicDraft>> StageManifestDraftAsync(
        string rawManifestJson,
        MagicSurface? surfaceOverride = null,
        MagicTopBarSlot? topBarSlot = null,
        string? localAssetPath = null,
        MagicDockFrameStyle dockFrameStyle = MagicDockFrameStyle.Squircle,
        CancellationToken ct = default)
    {
        Guid widgetId = Guid.NewGuid();
        var validated = MagicValidator.ValidateAndCompile(
            rawManifestJson, widgetId, null, surfaceOverride, topBarSlot, _config.Current.LocalApi.Port);
        if (validated.Outcome != MagicOutcome.Ok || validated.Value is null)
            return Task.FromResult(new MagicResult<MagicDraft>(MagicOutcome.Invalid, null, validated.ErrorMessage, validated.Issues));

        var plan = validated.Value;
        MagicSurface effectiveSurface = surfaceOverride ?? plan.Surface;
        MagicTopBarSlot effectiveSlot = MagicTopBarSlot.Center;
        MagicDockItemSpec? dockSpec = plan.DockSpec;
        string? stagedAssetPath = null;

        if (!string.IsNullOrWhiteSpace(localAssetPath))
        {
            var staged = MagicDockAssetHelper.ValidateAndStage(localAssetPath, _config.DataDirectory);
            if (!staged.IsValid)
                return Task.FromResult(new MagicResult<MagicDraft>(MagicOutcome.Invalid, null, staged.ErrorMessage));
            stagedAssetPath = staged.StagedPath;
            dockSpec = new MagicDockItemSpec(
                FrameStyle: dockFrameStyle,
                AssetFileName: Path.GetFileName(staged.StagedPath),
                AssetFullPath: staged.StagedPath,
                Tooltip: plan.DockSpec?.Tooltip ?? plan.Title,
                BadgeText: plan.DockSpec?.BadgeText,
                IsAnimatedGif: staged.IsAnimatedGif);
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var initialState = MagicReducer.CreateDefaultState(plan, nowUtc);
        var ticket = Guid.NewGuid();
        var draft = new MagicDraft(
            Ticket: ticket,
            WidgetId: plan.WidgetId,
            Digest: plan.Digest,
            Size: plan.Size,
            Title: plan.Title,
            Icon: plan.Icon,
            AccentColor: plan.AccentColor,
            Permissions: plan.Permissions,
            GeneratedBy: MagicProvider.Auto,
            ProviderVersion: "local-api",
            ExpiresUtc: nowUtc.Add(DraftTtl),
            ResetStateKeys: ImmutableArray<string>.Empty,
            Surface: effectiveSurface,
            TopBarSlot: effectiveSlot,
            DockSpec: dockSpec,
            HideWhenIdle: plan.HideWhenIdle,
            IsWideTextTopBar: plan.IsWideTextTopBar);

        lock (_lock)
        {
            PruneExpiredDraftsLocked();
            _drafts[ticket] = new DraftEntry
            {
                Draft = draft,
                Plan = plan,
                InitialState = initialState,
                Requirement = "local-api",
                StagedDockAssetPath = stagedAssetPath,
                DockFrameStyle = dockFrameStyle,
                Surface = effectiveSurface,
                TopBarSlot = effectiveSlot
            };
        }

        return Task.FromResult(new MagicResult<MagicDraft>(MagicOutcome.Ok, draft));
    }

    public void DiscardDraft(Guid ticket)
    {
        lock (_lock)
        {
            _drafts.Remove(ticket);
        }
    }

    public Task<MagicResult<MagicEntry>> CommitAsync(MagicCommitRequest commit, CancellationToken ct = default)
    {
        DraftEntry? draftEntry;
        lock (_lock)
        {
            PruneExpiredDraftsLocked();
            if (!_drafts.TryGetValue(commit.Ticket, out draftEntry))
                return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.NotFound, null, "预览已过期或不存在"));
        }

        Guid widgetId = draftEntry.Plan.WidgetId;
        string cardId = "magic-" + widgetId.ToString("N")[..12];
        MagicSurface surface = draftEntry.Surface;
        // #303: TopBar has a single centered slot; always normalize to Center
        MagicTopBarSlot topBarSlot = surface == MagicSurface.TopBar
            ? MagicTopBarSlot.Center
            : (commit.OverrideTopBarSlot ?? draftEntry.TopBarSlot);
        MagicDockFrameStyle dockFrameStyle = commit.OverrideDockFrameStyle ?? draftEntry.DockFrameStyle;

        if (!draftEntry.Plan.Permissions.LoopbackGrants.IsDefaultOrEmpty &&
            draftEntry.Plan.Permissions.LoopbackGrants.Length > 0 &&
            !commit.ApproveLoopbackGrants)
        {
            return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.Invalid, null, "需明确允许本机应用接口访问权限后再启用"));
        }

        bool isUpdate;
        int nextOrder = 0;

        lock (_lock)
        {
            isUpdate = _records.ContainsKey(widgetId);
            if (!isUpdate && _records.Count >= MaxInstalledWidgets)
                return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.LimitReached, null, $"已达魔法项数量上限 ({MaxInstalledWidgets})"));

            if (!isUpdate)
            {
                if (surface == MagicSurface.Widget)
                {
                    int enabledCount = _config.Current.Widgets.Cards.Count(c => c.Type == WidgetCardType.MagicWidget && c.Enabled);
                    if (enabledCount >= MaxEnabledWidgets)
                        return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.LimitReached, null, $"桌面最多同时启用 {MaxEnabledWidgets} 张魔法卡片"));
                }
                else if (surface == MagicSurface.TopBar)
                {
                    // #303: MaxEnabledTopBarItems == 1; adding a new TopBar item seamlessly replaces any previously enabled TopBar item
                    foreach (var other in _records.Values)
                    {
                        if (other.WidgetId != widgetId && other.Meta.Surface == MagicSurface.TopBar && other.Meta.Enabled)
                        {
                            other.Meta.Enabled = false;
                            other.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                            _store.SaveMetaSafe(other.WidgetId, other.Meta);
                        }
                    }
                }
                else if (surface == MagicSurface.Dock)
                {
                    int enabledDock = _records.Values.Count(r => r.Meta.Surface == MagicSurface.Dock && r.Meta.Enabled);
                    if (enabledDock >= MaxEnabledDockItems)
                        return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.LimitReached, null, $"Dock 最多同时启用 {MaxEnabledDockItems} 个魔法图标"));
                }

                nextOrder = _records.Values.Count(r => r.Meta.Surface == surface);
            }
        }

        var nowUtc = DateTimeOffset.UtcNow;
        long nextRevision = 1;
        DateTimeOffset createdUtc = nowUtc;
        string? existingDockAsset = null;
        bool existingDockIsGif = false;
        lock (_lock)
        {
            if (_records.TryGetValue(widgetId, out var existing))
            {
                nextRevision = existing.Meta.Revision + 1;
                createdUtc = existing.Meta.CreatedUtc;
                cardId = existing.Meta.CardId;
                nextOrder = existing.Meta.Order;
                existingDockAsset = existing.Meta.DockAssetFile;
                existingDockIsGif = existing.Meta.DockIsAnimatedGif;
            }
        }

        // Persist optional Dock GIF/PNG asset atomically inside widget directory BEFORE saving meta/config
        string? committedDockAsset = existingDockAsset;
        bool committedDockIsGif = existingDockIsGif;
        if (surface == MagicSurface.Dock && !string.IsNullOrWhiteSpace(draftEntry.StagedDockAssetPath))
        {
            if (!MagicDockAssetHelper.TryCommitAssetToWidgetDir(
                draftEntry.StagedDockAssetPath,
                _store.GetWidgetDir(widgetId),
                _config.DataDirectory,
                out string assetFile,
                out bool isGif,
                out string assetErr))
            {
                return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.StorageFailure, null, $"保存 Dock 图标素材失败：{assetErr}"));
            }
            committedDockAsset = assetFile;
            committedDockIsGif = isGif;
        }

        var meta = new MagicWidgetMeta
        {
            MetaVersion = 2,
            WidgetId = widgetId.ToString("N"),
            CardId = cardId,
            Revision = nextRevision,
            Digest = draftEntry.Plan.Digest,
            Title = draftEntry.Plan.Title,
            Subtitle = draftEntry.Plan.Subtitle,
            Icon = draftEntry.Plan.Icon,
            AccentColor = draftEntry.Plan.AccentColor,
            Size = draftEntry.Plan.Size,
            Surface = surface,
            Enabled = true,
            TopBarSlot = topBarSlot,
            Order = nextOrder,
            DockAssetFile = committedDockAsset,
            DockFrameStyle = dockFrameStyle,
            DockIsAnimatedGif = committedDockIsGif,
            DockTooltip = draftEntry.Plan.DockSpec?.Tooltip ?? draftEntry.Plan.Title,
            DockBadge = draftEntry.Plan.DockSpec?.BadgeText,
            Provider = draftEntry.Draft.GeneratedBy,
            ProviderVersion = draftEntry.Draft.ProviderVersion,
            LastRequirement = draftEntry.Requirement,
            TrippedDigest = null,
            TrippedReason = null,
            CreatedUtc = createdUtc,
            UpdatedUtc = nowUtc
        };

        InstalledRecord? previousRec;
        lock (_lock)
        {
            _records.TryGetValue(widgetId, out previousRec);
        }

        // 1. Atomically write widget directory BEFORE touching config.json
        if (!_store.TrySaveWidgetBundle(widgetId, draftEntry.Plan.FormattedManifestJson, meta, draftEntry.Plan, draftEntry.InitialState, out string saveErr))
        {
            return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.StorageFailure, null, $"保存小组件失败：{saveErr}"));
        }

        // 2. ONLY Widget surface touches TaoViewConfig.Widgets.Cards!
        //    GPT P1-1: Persist config.json BEFORE consuming commit.Ticket or mutating _records so a disk failure
        //    rolls back cleanly, leaves zero orphan widget, and lets the user retry with the intact draft ticket!
        if (surface == MagicSurface.Widget)
        {
            var (spanCols, spanRows) = draftEntry.Plan.Size.ToGridSpan();
            double widthDip = Math.Round(spanCols * TaoTokens.MicroGridUnitDip);
            double heightDip = Math.Round(spanRows * TaoTokens.MicroGridUnitDip);

            Interlocked.Increment(ref _suppressConfigRebuildDepth);
            try
            {
                _config.Update(cfg =>
                {
                    if (commit.EnableWidgetsIfDisabled && !cfg.Widgets.Enabled)
                        cfg.Widgets.Enabled = true;

                    var existingCard = cfg.Widgets.Cards.FirstOrDefault(c =>
                        c.Type == WidgetCardType.MagicWidget &&
                        string.Equals(c.MagicWidgetId, widgetId.ToString("N"), StringComparison.OrdinalIgnoreCase));

                    if (existingCard is not null)
                    {
                        bool sizeChanged = existingCard.SpanCols != spanCols || existingCard.SpanRows != spanRows;
                        existingCard.SpanCols = spanCols;
                        existingCard.SpanRows = spanRows;
                        existingCard.Width = widthDip;
                        existingCard.Height = heightDip;
                        existingCard.Enabled = true;
                        if (sizeChanged)
                        {
                            var (page, col, row, sc, sr) = MagicPlacement.FindBestSlot(cfg, _shell.PrimaryDisplay, draftEntry.Plan.Size, existingCard.Id);
                            existingCard.PageId = page;
                            existingCard.Col = col;
                            existingCard.Row = row;
                            existingCard.SpanCols = sc;
                            existingCard.SpanRows = sr;
                        }
                    }
                    else
                    {
                        var (page, col, row, sc, sr) = MagicPlacement.FindBestSlot(cfg, _shell.PrimaryDisplay, draftEntry.Plan.Size);
                        cfg.Widgets.Cards.Add(new DesktopCardConfig
                        {
                            Id = cardId,
                            Type = WidgetCardType.MagicWidget,
                            MagicWidgetId = widgetId.ToString("N"),
                            Enabled = true,
                            PageId = page,
                            Col = col,
                            Row = row,
                            SpanCols = sc,
                            SpanRows = sr,
                            Width = widthDip,
                            Height = heightDip,
                            Opacity = 0.75
                        });
                    }
                });
            }
            catch (Exception ex)
            {
                // Roll back newly written widget bundle so zero orphan remains and ticket stays retryable
                if (previousRec is null)
                    _store.DeleteWidgetDirectorySafe(widgetId);
                else
                    _store.TrySaveWidgetBundle(widgetId, previousRec.Plan.FormattedManifestJson, previousRec.Meta, previousRec.Plan, previousRec.State, out _);

                return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.StorageFailure, null, $"保存桌面配置失败：{ex.Message}"));
            }
            finally
            {
                Interlocked.Decrement(ref _suppressConfigRebuildDepth);
            }
        }

        // 3. Both storage layers succeeded — now atomically consume draft ticket & publish in-memory record
        InstalledRecord updatedRec;
        List<MagicSessionImpl> sessionsToNotify;
        lock (_lock)
        {
            _drafts.Remove(commit.Ticket);
            updatedRec = new InstalledRecord
            {
                WidgetId = widgetId,
                Meta = meta,
                Plan = draftEntry.Plan,
                State = draftEntry.InitialState.Clone(),
                Health = MagicHealth.Healthy
            };
            InitializeDefaultSources(updatedRec);
            _records[widgetId] = updatedRec;
            sessionsToNotify = _activeSessions.Where(s => !s.IsPreview && s.WidgetId == widgetId).ToList();
        }

        RebuildInstalledListAndNotify();

        foreach (var sess in sessionsToNotify)
        {
            sess.RebindToRecord(updatedRec);
            sess.RefreshAndBroadcast();
        }

        if (updatedRec.Plan.DataSources.Count > 0)
        {
            _ = RefreshSourcesForRecordAsync(updatedRec, force: true, ct);
        }

        RecomputeCoordinatorSchedule();
        var entry = BuildEntry(updatedRec);
        return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.Ok, entry));
    }

    public async Task<MagicResult<MagicEntry>> ChangeAsync(MagicChangeRequest change, CancellationToken ct = default)
    {
        InstalledRecord? rec;
        lock (_lock)
        {
            if (!_records.TryGetValue(change.WidgetId, out rec))
                return new MagicResult<MagicEntry>(MagicOutcome.NotFound, null, "未找到小组件");
        }

        switch (change.Edit)
        {
            case MagicEdit.Hide:
                if (rec.Meta.Surface == MagicSurface.Widget)
                {
                    _config.Update(cfg =>
                    {
                        var c = FindCard(cfg, change.WidgetId);
                        if (c is not null) c.Enabled = false;
                    });
                }
                lock (_lock)
                {
                    rec.Meta.Enabled = false;
                    rec.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                    _store.SaveMetaSafe(rec.WidgetId, rec.Meta);
                }
                RebuildInstalledListAndNotify();
                RecomputeCoordinatorSchedule();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));

            case MagicEdit.Show:
            {
                if (rec.Meta.Surface == MagicSurface.Widget)
                {
                    int enabledCount = _config.Current.Widgets.Cards.Count(c =>
                        c.Type == WidgetCardType.MagicWidget &&
                        c.Enabled &&
                        !string.Equals(c.MagicWidgetId, change.WidgetId.ToString("N"), StringComparison.OrdinalIgnoreCase));
                    if (enabledCount >= MaxEnabledWidgets)
                        return new MagicResult<MagicEntry>(MagicOutcome.LimitReached, null, $"桌面最多同时启用 {MaxEnabledWidgets} 张魔法卡片");

                    Interlocked.Increment(ref _suppressConfigRebuildDepth);
                    try
                    {
                        _config.Update(cfg => EnsureDesktopCardInConfig(cfg, rec, enableWidgetsIfDisabled: true));
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _suppressConfigRebuildDepth);
                    }
                }
                else
                {
                    lock (_lock)
                    {
                        if (rec.Meta.Surface == MagicSurface.TopBar)
                        {
                            // #303: Single centered TopBar slot (max 1 enabled) — enabling a TopBar widget cleanly replaces the previous enabled one
                            foreach (var other in _records.Values)
                            {
                                if (other.WidgetId != change.WidgetId && other.Meta.Surface == MagicSurface.TopBar && other.Meta.Enabled)
                                {
                                    other.Meta.Enabled = false;
                                    other.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                                    _store.SaveMetaSafe(other.WidgetId, other.Meta);
                                }
                            }
                            rec.Meta.TopBarSlot = MagicTopBarSlot.Center;
                        }
                        else
                        {
                            int enabledCount = _records.Values.Count(r =>
                                r.WidgetId != change.WidgetId &&
                                r.Meta.Surface == rec.Meta.Surface &&
                                r.Meta.Enabled);
                            if (enabledCount >= MaxEnabledDockItems)
                            {
                                return new MagicResult<MagicEntry>(MagicOutcome.LimitReached, null, $"Dock 最多同时启用 {MaxEnabledDockItems} 个魔法项");
                            }
                        }
                    }
                }

                lock (_lock)
                {
                    rec.Meta.Enabled = true;
                    rec.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                    _store.SaveMetaSafe(rec.WidgetId, rec.Meta);
                }
                RebuildInstalledListAndNotify();
                RecomputeCoordinatorSchedule();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.ToggleDockFrame:
            {
                List<MagicSessionImpl> sessions;
                lock (_lock)
                {
                    rec.Meta.DockFrameStyle = change.DockFrameStyle ??
                        (rec.Meta.DockFrameStyle == MagicDockFrameStyle.Squircle ? MagicDockFrameStyle.Raw : MagicDockFrameStyle.Squircle);
                    rec.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                    _store.SaveMetaSafe(rec.WidgetId, rec.Meta);
                    sessions = _activeSessions.Where(s => !s.IsPreview && s.WidgetId == change.WidgetId).ToList();
                }
                foreach (var s in sessions) s.RefreshAndBroadcast();
                RebuildInstalledListAndNotify();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.SetTopBarSlot:
            {
                List<MagicSessionImpl> sessions;
                lock (_lock)
                {
                    // #303: Legacy CenterLeft/CenterRight calls normalize cleanly to single Center slot
                    rec.Meta.TopBarSlot = MagicTopBarSlot.Center;
                    rec.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                    _store.SaveMetaSafe(rec.WidgetId, rec.Meta);
                    sessions = _activeSessions.Where(s => !s.IsPreview && s.WidgetId == change.WidgetId).ToList();
                }
                foreach (var s in sessions) s.RefreshAndBroadcast();
                RebuildInstalledListAndNotify();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.MoveOrder:
            {
                int delta = change.OrderDelta ?? 0;
                if (delta != 0)
                {
                    lock (_lock)
                    {
                        var siblings = _records.Values
                            .Where(r => r.Meta.Surface == rec.Meta.Surface)
                            .OrderBy(r => r.Meta.Order)
                            .ThenBy(r => r.Meta.CreatedUtc)
                            .ToList();
                        int curIdx = siblings.FindIndex(r => r.WidgetId == rec.WidgetId);
                        if (curIdx >= 0)
                        {
                            int nextIdx = Math.Clamp(curIdx + delta, 0, siblings.Count - 1);
                            if (nextIdx != curIdx)
                            {
                                var moved = siblings[curIdx];
                                siblings.RemoveAt(curIdx);
                                siblings.Insert(nextIdx, moved);
                                for (int i = 0; i < siblings.Count; i++)
                                {
                                    siblings[i].Meta.Order = i;
                                    _store.SaveMetaSafe(siblings[i].WidgetId, siblings[i].Meta);
                                }
                            }
                        }
                    }
                    RebuildInstalledListAndNotify();
                }
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.Delete:
            {
                // Remove config reference FIRST, then detach sessions, then delete folder
                _config.Update(cfg =>
                {
                    cfg.Widgets.Cards.RemoveAll(c =>
                        c.Type == WidgetCardType.MagicWidget &&
                        string.Equals(c.MagicWidgetId, change.WidgetId.ToString("N"), StringComparison.OrdinalIgnoreCase));
                });

                List<MagicSessionImpl> sessions;
                lock (_lock)
                {
                    _records.Remove(change.WidgetId);
                    sessions = _activeSessions.Where(s => !s.IsPreview && s.WidgetId == change.WidgetId).ToList();
                    foreach (var s in sessions) _activeSessions.Remove(s);
                }
                foreach (var s in sessions) await s.DisposeAsync().ConfigureAwait(false);

                _store.DeleteWidgetDirectorySafe(change.WidgetId);
                RebuildInstalledListAndNotify();
                RecomputeCoordinatorSchedule();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.ResetState:
            {
                var nowUtc = DateTimeOffset.UtcNow;
                List<MagicSessionImpl> sessions;
                lock (_lock)
                {
                    rec.State = MagicReducer.CreateDefaultState(rec.Plan, nowUtc);
                    rec.Health = MagicHealth.Healthy;
                    rec.FaultTimestamps.Clear();
                    rec.RecentIssues.Clear();
                    rec.Meta.TrippedDigest = null;
                    rec.Meta.TrippedReason = null;
                    rec.Meta.UpdatedUtc = nowUtc;
                    _store.TrySaveState(rec.WidgetId, rec.Plan, rec.State, out _);
                    _store.SaveMetaSafe(rec.WidgetId, rec.Meta);
                    sessions = _activeSessions.Where(s => !s.IsPreview && s.WidgetId == change.WidgetId).ToList();
                }
                foreach (var s in sessions) s.RefreshAndBroadcast();
                RebuildInstalledListAndNotify();
                RecomputeCoordinatorSchedule();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.Retry:
            {
                List<MagicSessionImpl> sessions;
                lock (_lock)
                {
                    rec.Health = MagicHealth.Healthy;
                    rec.FaultTimestamps.Clear();
                    rec.RecentIssues.Clear();
                    rec.Meta.TrippedDigest = null;
                    rec.Meta.TrippedReason = null;
                    _store.SaveMetaSafe(rec.WidgetId, rec.Meta);
                    sessions = _activeSessions.Where(s => !s.IsPreview && s.WidgetId == change.WidgetId).ToList();
                }
                foreach (var s in sessions) s.RefreshAndBroadcast();
                RebuildInstalledListAndNotify();
                RecomputeCoordinatorSchedule();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.Resize:
            {
                var targetSize = change.NewSize ?? MagicSize.Wide17x8;
                var recompiled = MagicValidator.ValidateAndCompile(rec.Plan.CanonicalManifestJson, rec.WidgetId, targetSize);
                if (recompiled.Outcome != MagicOutcome.Ok || recompiled.Value is null)
                    return new MagicResult<MagicEntry>(MagicOutcome.Invalid, null, recompiled.ErrorMessage);

                var nowUtc = DateTimeOffset.UtcNow;
                lock (_lock)
                {
                    rec.Plan = recompiled.Value;
                    rec.Meta.Size = targetSize;
                    rec.Meta.Digest = recompiled.Value.Digest;
                    rec.Meta.Revision++;
                    rec.Meta.UpdatedUtc = nowUtc;
                    _store.TrySaveWidgetBundle(rec.WidgetId, recompiled.Value.FormattedManifestJson, rec.Meta, recompiled.Value, rec.State, out _);
                }

                var (spanCols, spanRows) = targetSize.ToGridSpan();
                _config.Update(cfg =>
                {
                    var card = FindCard(cfg, change.WidgetId);
                    if (card is null) return;
                    var (page, col, row, sc, sr) = MagicPlacement.FindBestSlot(cfg, _shell.PrimaryDisplay, targetSize, card.Id);
                    card.PageId = page;
                    card.Col = col;
                    card.Row = row;
                    card.SpanCols = sc;
                    card.SpanRows = sr;
                    card.Width = spanCols <= 8 ? 139 : 295;
                    card.Height = spanRows <= 8 ? 139 : 295;
                });

                RebuildInstalledListAndNotify();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.RefreshSources:
                await RefreshSourcesForRecordAsync(rec, force: true, ct).ConfigureAwait(false);
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));

            default:
                return new MagicResult<MagicEntry>(MagicOutcome.Invalid, null, "不支持的编辑操作");
        }
    }

    public Task<MagicResult<MagicInspection>> InspectAsync(Guid widgetId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_records.TryGetValue(widgetId, out var rec))
                return Task.FromResult(new MagicResult<MagicInspection>(MagicOutcome.NotFound, null, "未找到小组件"));

            var inspection = new MagicInspection(
                Entry: BuildEntry(rec),
                Digest: rec.Plan.Digest,
                FormattedManifestJson: rec.Plan.FormattedManifestJson,
                Permissions: rec.Plan.Permissions,
                LastRequirement: rec.Meta.LastRequirement,
                RecentIssues: rec.RecentIssues.TakeLast(12).ToImmutableArray());
            return Task.FromResult(new MagicResult<MagicInspection>(MagicOutcome.Ok, inspection));
        }
    }

    public Task<MagicResult<IMagicSession>> OpenInstalledAsync(Guid widgetId, CancellationToken ct = default)
    {
        InstalledRecord? rec;
        lock (_lock)
        {
            if (!_records.TryGetValue(widgetId, out rec))
                return Task.FromResult(new MagicResult<IMagicSession>(MagicOutcome.NotFound, null, "未找到小组件"));
        }

        var session = new MagicSessionImpl(this, rec, isPreview: false);
        lock (_lock)
        {
            _activeSessions.Add(session);
        }

        session.RefreshAndBroadcast();
        if (rec.Plan.DataSources.Count > 0)
        {
            _ = RefreshSourcesForRecordAsync(rec, force: false, ct);
        }
        RecomputeCoordinatorSchedule();
        return Task.FromResult(new MagicResult<IMagicSession>(MagicOutcome.Ok, session));
    }

    public Task<MagicResult<IMagicSession>> OpenPreviewAsync(Guid ticket, CancellationToken ct = default)
    {
        DraftEntry? draftEntry;
        lock (_lock)
        {
            PruneExpiredDraftsLocked();
            if (!_drafts.TryGetValue(ticket, out draftEntry))
                return Task.FromResult(new MagicResult<IMagicSession>(MagicOutcome.NotFound, null, "预览已过期"));
        }

        var previewRec = new InstalledRecord
        {
            WidgetId = draftEntry.Plan.WidgetId,
            Meta = new MagicWidgetMeta
            {
                MetaVersion = 2,
                WidgetId = draftEntry.Plan.WidgetId.ToString("N"),
                CardId = "preview",
                Revision = 1,
                Digest = draftEntry.Plan.Digest,
                Title = draftEntry.Plan.Title,
                Subtitle = draftEntry.Plan.Subtitle,
                Icon = draftEntry.Plan.Icon,
                AccentColor = draftEntry.Plan.AccentColor,
                Size = draftEntry.Plan.Size,
                Surface = draftEntry.Surface,
                Enabled = true,
                TopBarSlot = draftEntry.TopBarSlot,
                DockAssetFile = draftEntry.StagedDockAssetPath,
                DockFrameStyle = draftEntry.DockFrameStyle,
                DockIsAnimatedGif = draftEntry.Draft.DockSpec?.IsAnimatedGif ?? false,
                DockTooltip = draftEntry.Draft.DockSpec?.Tooltip ?? draftEntry.Plan.Title,
                DockBadge = draftEntry.Draft.DockSpec?.BadgeText,
                Provider = draftEntry.Draft.GeneratedBy
            },
            Plan = draftEntry.Plan,
            State = draftEntry.InitialState.Clone(),
            Health = MagicHealth.Healthy
        };
        InitializeDefaultSources(previewRec);

        var session = new MagicSessionImpl(this, previewRec, isPreview: true);
        lock (_lock)
        {
            _activeSessions.Add(session);
        }

        session.RefreshAndBroadcast();
        if (previewRec.Plan.DataSources.Count > 0)
        {
            _ = RefreshSourcesForRecordAsync(previewRec, force: true, ct);
        }
        RecomputeCoordinatorSchedule();
        return Task.FromResult(new MagicResult<IMagicSession>(MagicOutcome.Ok, session));
    }

    private void LoadInstalledFromDisk()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            _records.Clear();
            foreach (Guid id in _store.EnumerateStoredWidgetIds())
            {
                if (_records.Count >= MaxInstalledWidgets) break;
                if (!_store.TryLoadWidget(id, out string manifestJson, out var meta)) continue;

                if (meta.Surface == MagicSurface.TopBar && meta.TopBarSlot != MagicTopBarSlot.Center)
                {
                    meta.TopBarSlot = MagicTopBarSlot.Center;
                    _store.SaveMetaSafe(id, meta);
                }

                var compiled = MagicValidator.ValidateAndCompile(
                    manifestJson, id, null, meta.Surface, meta.Surface == MagicSurface.TopBar ? MagicTopBarSlot.Center : meta.TopBarSlot, _config.Current.LocalApi.Port);
                if (compiled.Outcome != MagicOutcome.Ok || compiled.Value is null) continue;

                var plan = compiled.Value;
                var state = _store.LoadStateOrDefault(id, plan, nowUtc);
                bool wasRendererCctorBug = !string.IsNullOrEmpty(meta.TrippedReason) &&
                    (meta.TrippedReason.Contains("type initializer for 'TaoView.Controls.Magic.MagicWidgetRenderer'", StringComparison.OrdinalIgnoreCase) ||
                     meta.TrippedReason.Contains("TypeInitializationException", StringComparison.OrdinalIgnoreCase));
                if (wasRendererCctorBug)
                {
                    meta.TrippedDigest = null;
                    meta.TrippedReason = null;
                    _store.SaveMetaSafe(id, meta);
                }
                bool tripped = !string.IsNullOrEmpty(meta.TrippedDigest) &&
                               string.Equals(meta.TrippedDigest, plan.Digest, StringComparison.OrdinalIgnoreCase);

                var rec = new InstalledRecord
                {
                    WidgetId = id,
                    Meta = meta,
                    Plan = plan,
                    State = state,
                    Health = tripped ? MagicHealth.Tripped : MagicHealth.Healthy
                };
                if (tripped && !string.IsNullOrEmpty(meta.TrippedReason))
                {
                    rec.RecentIssues.Add(new MagicIssue("CIRCUIT_TRIPPED", "$", meta.TrippedReason));
                }
                InitializeDefaultSources(rec);
                _records[id] = rec;
            }

            // #303: Enforce MaxEnabledTopBarItems == 1 on legacy disk upgrade (keep most recently updated TopBar item enabled)
            var enabledTopBars = _records.Values
                .Where(r => r.Meta.Surface == MagicSurface.TopBar && r.Meta.Enabled)
                .OrderByDescending(r => r.Meta.UpdatedUtc)
                .ToList();
            for (int i = MaxEnabledTopBarItems; i < enabledTopBars.Count; i++)
            {
                enabledTopBars[i].Meta.Enabled = false;
                _store.SaveMetaSafe(enabledTopBars[i].WidgetId, enabledTopBars[i].Meta);
            }
        }

        // Self-heal desktop card entries for previously enabled Magic Widgets whose config.json entry was lost (e.g. v3 downgrade/upgrade)
        List<InstalledRecord>? missingDesktopCards = null;
        var curCfg = _config.Current;
        int curEnabledMagic = curCfg.Widgets.Cards.Count(c => c.Type == WidgetCardType.MagicWidget && c.Enabled);
        lock (_lock)
        {
            foreach (var rec in _records.Values.OrderBy(r => r.Meta.Order).ThenByDescending(r => r.Meta.UpdatedUtc))
            {
                if (rec.Meta.Surface != MagicSurface.Widget || !rec.Meta.Enabled) continue;
                if (FindCard(curCfg, rec.WidgetId) is not null) continue;
                if (curEnabledMagic >= MaxEnabledWidgets) break;
                missingDesktopCards ??= new List<InstalledRecord>();
                missingDesktopCards.Add(rec);
                curEnabledMagic++;
            }
        }
        if (missingDesktopCards is { Count: > 0 })
        {
            Interlocked.Increment(ref _suppressConfigRebuildDepth);
            try
            {
                _config.Update(cfg =>
                {
                    int enabledMagic = cfg.Widgets.Cards.Count(c => c.Type == WidgetCardType.MagicWidget && c.Enabled);
                    foreach (var rec in missingDesktopCards)
                    {
                        if (FindCard(cfg, rec.WidgetId) is null && enabledMagic >= MaxEnabledWidgets) break;
                        EnsureDesktopCardInConfig(cfg, rec, enableWidgetsIfDisabled: false);
                        enabledMagic = cfg.Widgets.Cards.Count(c => c.Type == WidgetCardType.MagicWidget && c.Enabled);
                    }
                });
            }
            catch
            {
                // Best-effort startup heal; user can still toggle cleanly in Settings later
            }
            finally
            {
                Interlocked.Decrement(ref _suppressConfigRebuildDepth);
            }
        }

        RebuildInstalledListAndNotify();
    }

    private int _suppressConfigRebuildDepth;

    private void OnConfigChanged(TaoViewConfig cfg)
    {
        if (Volatile.Read(ref _suppressConfigRebuildDepth) > 0) return;
        RebuildInstalledListAndNotify(onlyIfChanged: true);
    }

    private void RebuildInstalledListAndNotify(bool onlyIfChanged = false)
    {
        ImmutableArray<MagicEntry> list;
        lock (_lock)
        {
            list = _records.Values
                .OrderBy(r => r.Meta.Surface)
                .ThenBy(r => r.Meta.Order)
                .ThenByDescending(r => r.Meta.UpdatedUtc)
                .Select(BuildEntry)
                .ToImmutableArray();
        }
        // GPT R10: Pure card grid position/coordinate saves (or unrelated config edits) do not change
        // MagicEntry metadata — skip redundant InstalledChanged so WidgetsWindow's 240ms SnapCanvasElement isn't killed!
        if (onlyIfChanged && list.SequenceEqual(_installed))
            return;

        _installed = list;
        DispatchUi(() => InstalledChanged?.Invoke(list));
    }

    private MagicEntry BuildEntry(InstalledRecord rec)
    {
        var card = rec.Meta.Surface == MagicSurface.Widget ? FindCard(_config.Current, rec.WidgetId) : null;
        bool enabled = rec.Meta.Surface == MagicSurface.Widget
            ? (card?.Enabled ?? false)
            : rec.Meta.Enabled;

        return new MagicEntry(
            WidgetId: rec.WidgetId,
            CardId: card?.Id ?? rec.Meta.CardId,
            Revision: rec.Meta.Revision,
            Title: rec.Plan.Title,
            Subtitle: rec.Plan.Subtitle,
            Icon: rec.Plan.Icon,
            AccentColor: rec.Plan.AccentColor,
            Size: rec.Plan.Size,
            Enabled: enabled,
            Health: rec.Health,
            HasDataSources: rec.Plan.DataSources.Count > 0,
            Provider: rec.Meta.Provider,
            UpdatedUtc: rec.Meta.UpdatedUtc,
            Surface: rec.Meta.Surface,
            TopBarSlot: rec.Meta.Surface == MagicSurface.TopBar ? MagicTopBarSlot.Center : rec.Meta.TopBarSlot,
            Order: rec.Meta.Order,
            DockSpec: BuildDockSpec(rec, isPreview: false),
            HideWhenIdle: rec.Plan.HideWhenIdle,
            IsWideTextTopBar: rec.Plan.IsWideTextTopBar);
    }

    private MagicDockItemSpec? BuildDockSpec(InstalledRecord rec, bool isPreview)
    {
        if (rec.Meta.Surface != MagicSurface.Dock) return null;

        string? assetFullPath = null;
        string? assetFileName = null;
        if (!string.IsNullOrWhiteSpace(rec.Meta.DockAssetFile))
        {
            if (isPreview && Path.IsPathRooted(rec.Meta.DockAssetFile))
            {
                assetFullPath = File.Exists(rec.Meta.DockAssetFile) ? rec.Meta.DockAssetFile : null;
                assetFileName = Path.GetFileName(rec.Meta.DockAssetFile);
            }
            else
            {
                assetFileName = Path.GetFileName(rec.Meta.DockAssetFile);
                string candidate = Path.Combine(_store.GetWidgetDir(rec.WidgetId), assetFileName);
                assetFullPath = File.Exists(candidate) ? candidate : null;
            }
        }

        return new MagicDockItemSpec(
            FrameStyle: rec.Meta.DockFrameStyle,
            AssetFileName: assetFileName,
            AssetFullPath: assetFullPath,
            Tooltip: rec.Meta.DockTooltip ?? rec.Plan.DockSpec?.Tooltip ?? rec.Plan.Title,
            BadgeText: rec.Meta.DockBadge ?? rec.Plan.DockSpec?.BadgeText,
            IsAnimatedGif: rec.Meta.DockIsAnimatedGif || (assetFileName?.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ?? false));
    }

    private static DesktopCardConfig? FindCard(TaoViewConfig cfg, Guid widgetId) =>
        cfg.Widgets.Cards.FirstOrDefault(c =>
            c.Type == WidgetCardType.MagicWidget &&
            string.Equals(c.MagicWidgetId, widgetId.ToString("N"), StringComparison.OrdinalIgnoreCase));

    private void EnsureDesktopCardInConfig(TaoViewConfig cfg, InstalledRecord rec, bool enableWidgetsIfDisabled)
    {
        if (enableWidgetsIfDisabled && !cfg.Widgets.Enabled)
            cfg.Widgets.Enabled = true;

        var existing = FindCard(cfg, rec.WidgetId);
        var (defSpanCols, defSpanRows) = rec.Plan.Size.ToGridSpan();
        if (existing is not null)
        {
            if (existing.SpanCols <= 0 || existing.SpanRows <= 0)
            {
                existing.SpanCols = defSpanCols;
                existing.SpanRows = defSpanRows;
            }
            if (existing.Width <= 0 || existing.Height <= 0)
            {
                existing.Width = Math.Round(existing.SpanCols * TaoTokens.MicroGridUnitDip);
                existing.Height = Math.Round(existing.SpanRows * TaoTokens.MicroGridUnitDip);
            }
            existing.Enabled = true;
            return;
        }

        var (page, col, row, sc, sr) = MagicPlacement.FindBestSlot(cfg, _shell.PrimaryDisplay, rec.Plan.Size);
        string cardId = string.IsNullOrWhiteSpace(rec.Meta.CardId)
            ? $"card-magic-{rec.WidgetId:N}"
            : rec.Meta.CardId;
        cfg.Widgets.Cards.Add(new DesktopCardConfig
        {
            Id = cardId,
            Type = WidgetCardType.MagicWidget,
            MagicWidgetId = rec.WidgetId.ToString("N"),
            Enabled = true,
            PageId = page,
            Col = col,
            Row = row,
            SpanCols = sc,
            SpanRows = sr,
            Width = Math.Round(sc * TaoTokens.MicroGridUnitDip),
            Height = Math.Round(sr * TaoTokens.MicroGridUnitDip),
            Opacity = 0.80
        });
    }

    private static void InitializeDefaultSources(InstalledRecord rec)
    {
        rec.Sources.Clear();
        foreach (var (id, spec) in rec.Plan.DataSources)
        {
            rec.Sources[id] = MagicSourceBroker.CreateDefaultSnapshot(spec, isLoading: false);
        }
    }

    private void RecomputeCoordinatorSchedule()
    {
        if (_disposed) return;

        int desiredMs = Timeout.Infinite;
        lock (_lock)
        {
            foreach (var sess in _activeSessions)
            {
                if (!sess.Activity.Visible || sess.Activity.PausedByFullscreen) continue;
                if (sess.Record.Health == MagicHealth.Tripped) continue;

                var plan = sess.Record.Plan;
                if (plan.BaseTickRequirement == MagicTickRequirement.HighFreq1Hz ||
                    plan.HasFastLocalSources ||
                    MagicReducer.HasActiveRunningTimer(sess.Record.State))
                {
                    desiredMs = 1000;
                    break;
                }

                if (plan.BaseTickRequirement == MagicTickRequirement.LowFreq15s ||
                    plan.DataSources.Count > 0)
                {
                    desiredMs = 15_000;
                }
            }
        }

        if (desiredMs != _tickIntervalMs)
        {
            _tickIntervalMs = desiredMs;
            _coordinatorTimer.Change(desiredMs, desiredMs);
        }
    }

    private void OnCoordinatorTick()
    {
        if (_disposed) return;
        var nowUtc = DateTimeOffset.UtcNow;
        int tick = Interlocked.Increment(ref _tickCounter);
        bool is15sBeat = _tickIntervalMs >= 15_000 || (tick % 15 == 0);

        List<MagicSessionImpl> sessions;
        lock (_lock)
        {
            sessions = _activeSessions.ToList();
        }

        bool needReschedule = false;
        foreach (var sess in sessions)
        {
            if (!sess.Activity.Visible || sess.Activity.PausedByFullscreen) continue;
            var rec = sess.Record;
            if (rec.Health == MagicHealth.Tripped) continue;

            bool timerRunningBefore = MagicReducer.HasActiveRunningTimer(rec.State);
            bool countdownDone;
            lock (_lock)
            {
                countdownDone = MagicReducer.AdvanceCountdownCompletions(rec.State, nowUtc);
                if (countdownDone && !sess.IsPreview)
                {
                    rec.StateDirty = true;
                    _stateFlushTimer.Change(250, Timeout.Infinite);
                }
            }

            if (countdownDone) needReschedule = true;

            bool needsViewRefresh =
                timerRunningBefore ||
                countdownDone ||
                rec.Plan.BaseTickRequirement == MagicTickRequirement.HighFreq1Hz ||
                (is15sBeat && rec.Plan.BaseTickRequirement == MagicTickRequirement.LowFreq15s);

            if (needsViewRefresh)
            {
                sess.RefreshAndBroadcast();
            }

            if (rec.Plan.DataSources.Count > 0 && (rec.Plan.HasFastLocalSources || (is15sBeat && !sess.IsPreview)))
            {
                _ = RefreshSourcesForRecordAsync(rec, force: false, CancellationToken.None);
            }
        }

        if (needReschedule) RecomputeCoordinatorSchedule();
    }

    private async Task RefreshSourcesForRecordAsync(InstalledRecord rec, bool force, CancellationToken ct)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var dueSpecs = new List<MagicDataSourceSpec>();

        lock (_lock)
        {
            if (rec.Health == MagicHealth.Tripped) return;
            foreach (var (id, spec) in rec.Plan.DataSources)
            {
                rec.Sources.TryGetValue(id, out var prev);
                rec.LastSourceAttemptUtc.TryGetValue(id, out var lastTry);

                int minInterval = spec.Kind is MagicDataSourceKind.BuiltinSmtc or MagicDataSourceKind.LoopbackHttp
                    ? Math.Max(1, spec.RefreshSeconds)
                    : (int)MinSourceRefreshInterval.TotalSeconds;

                int cooldownSec = force
                    ? minInterval
                    : prev is { ConsecutiveFailures: > 0 } && spec.Kind is MagicDataSourceKind.PublicHttps or MagicDataSourceKind.LanHttp
                        ? Math.Min(3600, Math.Max(spec.RefreshSeconds, 30 * (1 << Math.Min(prev.ConsecutiveFailures, 7))))
                        : Math.Max(minInterval, spec.RefreshSeconds);

                if (lastTry == default || (nowUtc - lastTry).TotalSeconds >= cooldownSec || (force && prev?.LastSuccessUtc is null))
                {
                    rec.LastSourceAttemptUtc[id] = nowUtc;
                    if (spec.Kind is MagicDataSourceKind.PublicHttps or MagicDataSourceKind.LanHttp)
                    {
                        rec.Sources[id] = new MagicSourceDataSnapshot
                        {
                            SourceId = id,
                            Fields = prev?.Fields ?? MagicSourceBroker.CreateDefaultSnapshot(spec, true).Fields,
                            Series = prev?.Series ?? ImmutableArray<double>.Empty,
                            Items = prev?.Items ?? ImmutableArray<MagicFeedItemRecord>.Empty,
                            IsLoading = true,
                            IsStale = prev?.IsStale ?? false,
                            LastSuccessUtc = prev?.LastSuccessUtc,
                            LastError = prev?.LastError,
                            ConsecutiveFailures = prev?.ConsecutiveFailures ?? 0,
                            LastResolvedUrl = prev?.LastResolvedUrl
                        };
                    }
                    dueSpecs.Add(spec);
                }
            }
        }

        if (dueSpecs.Count == 0) return;
        if (dueSpecs.Any(s => s.Kind is MagicDataSourceKind.PublicHttps or MagicDataSourceKind.LanHttp or MagicDataSourceKind.BuiltinXTimeline))
            BroadcastSessionsForRecord(rec);

        // Fetch non-templated sources first so templated sources (e.g. /api/lyric?id={{source.st.songId}}) see fresh values!
        var orderedSpecs = dueSpecs
            .OrderBy(s => s.RawUrlTemplate is not null && s.RawUrlTemplate.Contains("{{", StringComparison.Ordinal) ? 1 : 0)
            .ToList();

        foreach (var spec in orderedSpecs)
        {
            MagicSourceDataSnapshot? prev;
            MagicWidgetStateBag stateSnap;
            Dictionary<string, MagicSourceDataSnapshot> sourcesSnap;
            ImmutableArray<MagicLoopbackGrant> grants;
            lock (_lock)
            {
                rec.Sources.TryGetValue(spec.Id, out prev);
                stateSnap = rec.State.Clone();
                sourcesSnap = new Dictionary<string, MagicSourceDataSnapshot>(rec.Sources, StringComparer.Ordinal);
                grants = rec.Plan.Permissions.LoopbackGrants;
            }

            MagicSourceDataSnapshot fetched;
            if (spec.Kind == MagicDataSourceKind.BuiltinSmtc)
            {
                fetched = await FetchSmtcSnapshotAsync(spec, ct).ConfigureAwait(false);
            }
            else if (spec.Kind == MagicDataSourceKind.LoopbackHttp)
            {
                fetched = await _loopbackBroker.FetchSourceAsync(spec, grants, stateSnap, sourcesSnap, prev, ct).ConfigureAwait(false);
            }
            else if (spec.Kind == MagicDataSourceKind.LanHttp)
            {
                fetched = await _lanBroker.FetchSourceAsync(spec, prev, _config.Current.LocalApi.Port, ct).ConfigureAwait(false);
            }
            else if (spec.Kind == MagicDataSourceKind.BuiltinXTimeline)
            {
                fetched = await _xTimelineBroker.FetchAsync(spec, prev, forceLiveFetch: force, ct).ConfigureAwait(false);
            }
            else
            {
                fetched = await _broker.FetchAsync(spec, prev, ct).ConfigureAwait(false);
            }

            lock (_lock)
            {
                rec.Sources[spec.Id] = fetched;
            }
            BroadcastSessionsForRecord(rec);
        }
    }

    private static async Task<MagicSourceDataSnapshot> FetchSmtcSnapshotAsync(MagicDataSourceSpec spec, CancellationToken ct)
    {
        var smtc = await SmtcMediaHelper.GetCurrentSnapshotAsync(ct).ConfigureAwait(false);
        var fields = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["title"] = smtc.Title,
            ["artist"] = smtc.Artist,
            ["album"] = smtc.Album,
            ["isPlaying"] = smtc.IsPlaying,
            ["positionSeconds"] = smtc.PositionSeconds,
            ["durationSeconds"] = smtc.DurationSeconds,
            ["sourceAppId"] = smtc.SourceAppId
        };

        return new MagicSourceDataSnapshot
        {
            SourceId = spec.Id,
            Fields = fields,
            Series = ImmutableArray<double>.Empty,
            Items = ImmutableArray<MagicFeedItemRecord>.Empty,
            IsLoading = false,
            IsStale = false,
            LastSuccessUtc = DateTimeOffset.UtcNow,
            LastError = null,
            ConsecutiveFailures = 0
        };
    }

    private void BroadcastSessionsForRecord(InstalledRecord rec)
    {
        List<MagicSessionImpl> sessions;
        lock (_lock)
        {
            sessions = _activeSessions.Where(s => ReferenceEquals(s.Record, rec)).ToList();
        }
        foreach (var s in sessions) s.RefreshAndBroadcast();
    }

    private void RecordFault(InstalledRecord rec, bool isPreview, string code, string detail)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        bool becameTripped = false;

        lock (_lock)
        {
            rec.FaultTimestamps.RemoveAll(t => nowUtc - t > CircuitFaultWindow);
            rec.FaultTimestamps.Add(nowUtc);
            rec.RecentIssues.Add(new MagicIssue(code, "$", detail));
            if (rec.RecentIssues.Count > 24) rec.RecentIssues.RemoveAt(0);

            if (rec.FaultTimestamps.Count >= CircuitFaultThreshold)
            {
                rec.Health = MagicHealth.Tripped;
                rec.Meta.TrippedDigest = rec.Plan.Digest;
                rec.Meta.TrippedReason = detail;
                if (!isPreview) _store.SaveMetaSafe(rec.WidgetId, rec.Meta);
                becameTripped = true;
            }
            else if (rec.Health == MagicHealth.Healthy)
            {
                rec.Health = MagicHealth.Degraded;
            }
        }

        if (becameTripped)
        {
            if (!isPreview) RebuildInstalledListAndNotify();
            RecomputeCoordinatorSchedule();
        }
    }

    private void FlushDirtyStates()
    {
        List<(Guid Id, MagicCompiledPlan Plan, MagicWidgetStateBag State, InstalledRecord Rec)> dirty = new();
        lock (_lock)
        {
            foreach (var rec in _records.Values)
            {
                if (rec.StateDirty)
                {
                    rec.StateDirty = false;
                    dirty.Add((rec.WidgetId, rec.Plan, rec.State.Clone(), rec));
                }
            }
        }

        foreach (var item in dirty)
        {
            if (!_store.TrySaveState(item.Id, item.Plan, item.State, out string err))
            {
                RecordFault(item.Rec, isPreview: false, "STATE_SAVE_ERROR", err);
            }
        }
    }

    private void PruneExpiredDraftsLocked()
    {
        var now = DateTimeOffset.UtcNow;
        var expired = _drafts.Where(kv => kv.Value.Draft.ExpiresUtc < now).Select(kv => kv.Key).ToList();
        foreach (var k in expired) _drafts.Remove(k);
    }

    private static string FirstLine(string stderr, string stdout, string fallback)
    {
        string text = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
        foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string t = line.Trim();
            if (t.Length > 0) return t.Length > 96 ? t[..96] + "…" : t;
        }
        return fallback;
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static void DispatchUi(Action action)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _config.ConfigChanged -= OnConfigChanged;
        _agentClis.Changed -= OnAgentClisChanged;
        _coordinatorTimer.Dispose();
        _stateFlushTimer.Dispose();
        FlushDirtyStates();
        _broker.Dispose();
        _loopbackBroker.Dispose();
        _lanBroker.Dispose();
        _xTimelineBroker.Dispose();
    }

    private sealed class MagicSessionImpl : IMagicSession
    {
        private readonly MagicWidgetService _owner;
        private readonly bool _isPreview;
        private InstalledRecord _record;
        private MagicSnapshot _current;
        private bool _disposed;

        public Guid WidgetId => _record.WidgetId;
        public bool IsPreview => _isPreview;
        public InstalledRecord Record => _record;
        public MagicActivity Activity { get; private set; } = new(true, false);
        public MagicSnapshot Current => _current;
        public event Action<MagicSnapshot>? Changed;

        public MagicSessionImpl(MagicWidgetService owner, InstalledRecord record, bool isPreview)
        {
            _owner = owner;
            _record = record;
            _isPreview = isPreview;
            _current = BuildSnapshot(notice: null);
        }

        public void RebindToRecord(InstalledRecord rec) => _record = rec;

        public void SetActivity(MagicActivity activity)
        {
            Activity = activity;
            _owner.RecomputeCoordinatorSchedule();
        }

        public async Task<MagicResult<MagicSnapshot>> DispatchAsync(MagicInput input, CancellationToken ct = default)
        {
            if (_disposed)
                return new MagicResult<MagicSnapshot>(MagicOutcome.NotFound, null, "会话已释放");

            // Pin / unpin a feed item so it stays permanently across rolling refreshes!
            if (input.Trigger == MagicTrigger.ToggleFeedPin)
            {
                string? sourceId = input.SourceId;
                string? itemKey = input.ItemKey;
                string? pinNotice = null;

                lock (_owner._lock)
                {
                    if (_record.Health == MagicHealth.Tripped)
                        return new MagicResult<MagicSnapshot>(MagicOutcome.Invalid, _current, "小组件已安全隔离");

                    if (!string.IsNullOrEmpty(sourceId) && !string.IsNullOrEmpty(itemKey))
                    {
                        int existingIdx = _record.State.PinnedFeedItems.FindIndex(
                            p => string.Equals(p.SourceId, sourceId, StringComparison.Ordinal) &&
                                 string.Equals(p.ItemKey, itemKey, StringComparison.Ordinal));
                        if (existingIdx >= 0)
                        {
                            _record.State.PinnedFeedItems.RemoveAt(existingIdx);
                            pinNotice = "已取消钉住";
                        }
                        else if (_record.Sources.TryGetValue(sourceId, out var srcSnap) && !srcSnap.Items.IsDefaultOrEmpty)
                        {
                            var found = srcSnap.Items.FirstOrDefault(i => string.Equals(i.ItemKey, itemKey, StringComparison.Ordinal));
                            if (found is not null)
                            {
                                if (_record.State.PinnedFeedItems.Count >= 15)
                                {
                                    pinNotice = "最多可同时钉住 15 条消息";
                                }
                                else
                                {
                                    _record.State.PinnedFeedItems.Add(new MagicPinnedFeedItem(
                                        SourceId: found.SourceId,
                                        ItemKey: found.ItemKey,
                                        Title: found.Title,
                                        Url: found.ValidatedUrl?.AbsoluteUri,
                                        PublishedUtc: found.PublishedUtc,
                                        SourceName: found.SourceName,
                                        PinnedAtUtc: DateTimeOffset.UtcNow));
                                    pinNotice = "已钉住该条（刷新不移除）";
                                }
                            }
                        }

                        if (!_isPreview && pinNotice is not null)
                        {
                            _record.StateDirty = true;
                            _owner._stateFlushTimer.Change(250, Timeout.Infinite);
                        }
                    }
                }

                var pinSnap = RefreshAndBroadcast(pinNotice);
                return new MagicResult<MagicSnapshot>(MagicOutcome.Ok, pinSnap);
            }

            // #205: Dynamic feed item link opening — server-side lookup by (sourceId, itemKey) + double TryValidatePublicHttpsUri!
            if (input.Trigger == MagicTrigger.OpenFeedItem)
            {
                string? sourceId = input.SourceId;
                string? itemKey = input.ItemKey;
                if ((string.IsNullOrEmpty(sourceId) || string.IsNullOrEmpty(itemKey)) &&
                    !string.IsNullOrWhiteSpace(input.Text))
                {
                    var parts = input.Text.Split('|', 2);
                    if (parts.Length == 2)
                    {
                        sourceId = parts[0];
                        itemKey = parts[1];
                    }
                }

                Uri? validatedUri = null;
                lock (_owner._lock)
                {
                    if (_record.Health == MagicHealth.Tripped)
                        return new MagicResult<MagicSnapshot>(MagicOutcome.Invalid, _current, "小组件已安全隔离");

                    if (!string.IsNullOrEmpty(sourceId) && !string.IsNullOrEmpty(itemKey))
                    {
                        Uri? candidateUri = null;
                        if (_record.Sources.TryGetValue(sourceId, out var srcSnap) && !srcSnap.Items.IsDefaultOrEmpty)
                        {
                            var found = srcSnap.Items.FirstOrDefault(i => string.Equals(i.ItemKey, itemKey, StringComparison.Ordinal));
                            candidateUri = found?.ValidatedUrl;
                        }
                        if (candidateUri is null)
                        {
                            var pinned = _record.State.PinnedFeedItems.FirstOrDefault(
                                p => string.Equals(p.SourceId, sourceId, StringComparison.Ordinal) &&
                                     string.Equals(p.ItemKey, itemKey, StringComparison.Ordinal));
                            if (!string.IsNullOrWhiteSpace(pinned?.Url) && Uri.TryCreate(pinned.Url, UriKind.Absolute, out var pu))
                            {
                                candidateUri = pu;
                            }
                        }

                        if (candidateUri is not null)
                        {
                            if (MagicValidator.TryValidatePublicHttpsUri(candidateUri.AbsoluteUri, out var rechecked, out _))
                            {
                                validatedUri = rechecked;
                            }
                            else if (_record.Plan.DataSources.TryGetValue(sourceId, out var srcSpec) &&
                                     srcSpec.Kind == MagicDataSourceKind.LanHttp &&
                                     MagicLanBroker.TryValidateLanUri(candidateUri.AbsoluteUri, _owner._config.Current.LocalApi.Port, out var recheckedLan, out _) &&
                                     MagicLanBroker.IsSameLanOrigin(recheckedLan, srcSpec.Url))
                            {
                                validatedUri = recheckedLan;
                            }
                        }
                    }
                }

                string? feedBanner = null;
                if (validatedUri is not null)
                {
                    if (_isPreview)
                    {
                        feedBanner = $"预览态链接：{validatedUri.IdnHost}";
                    }
                    else
                    {
                        try { Process.Start(new ProcessStartInfo(validatedUri.AbsoluteUri) { UseShellExecute = true }); } catch { }
                    }
                }

                var feedSnap = feedBanner is not null ? RefreshAndBroadcast(feedBanner) : _current;
                return new MagicResult<MagicSnapshot>(MagicOutcome.Ok, feedSnap);
            }

            MagicReduceEffects effects;
            lock (_owner._lock)
            {
                if (_record.Health == MagicHealth.Tripped)
                    return new MagicResult<MagicSnapshot>(MagicOutcome.Invalid, _current, "小组件已安全隔离");

                var nowUtc = DateTimeOffset.UtcNow;
                var (nextState, fx) = MagicReducer.Reduce(_record.Plan, _record.State, _record.Sources, input, nowUtc);
                effects = fx;
                if (fx.HasFault)
                {
                    _owner.RecordFault(_record, _isPreview, "ACTION_FAULT", fx.FaultDetail ?? "动作执行异常");
                }
                else if (fx.StateChanged)
                {
                    _record.State = nextState;
                    if (!_isPreview)
                    {
                        _record.StateDirty = true;
                        _owner._stateFlushTimer.Change(250, Timeout.Infinite);
                    }
                }
            }

            string? banner = effects.BannerNotice;

            // Side-effects: copyText & openUrl (strictly validated against ApprovedUrls!)
            if (effects.CopyText is not null)
            {
                if (_isPreview)
                {
                    banner = $"预览态已模拟复制：{effects.CopyText}";
                }
                else
                {
                    string textToCopy = effects.CopyText;
                    DispatchUi(() =>
                    {
                        try { System.Windows.Clipboard.SetText(textToCopy); } catch { }
                    });
                    banner = "已复制到剪贴板";
                }
            }

            if (effects.OpenUrl is not null &&
                _record.Plan.Permissions.ApprovedUrls.Any(u => string.Equals(u.AbsoluteUri, effects.OpenUrl.AbsoluteUri, StringComparison.OrdinalIgnoreCase)))
            {
                if (_isPreview)
                {
                    banner = $"预览态链接：{effects.OpenUrl.Host}";
                }
                else
                {
                    try { Process.Start(new ProcessStartInfo(effects.OpenUrl.AbsoluteUri) { UseShellExecute = true }); } catch { }
                }
            }

            if (!string.IsNullOrWhiteSpace(effects.MediaCommand))
            {
                if (_isPreview)
                {
                    banner = $"预览态媒体控制：{effects.MediaCommand}";
                }
                else
                {
                    _ = await SmtcMediaHelper.SendMediaCommandAsync(effects.MediaCommand, ct).ConfigureAwait(false);
                }
            }

            if (!effects.HttpRequests.IsDefaultOrEmpty && effects.HttpRequests.Length > 0)
            {
                if (_isPreview)
                {
                    banner = $"预览态本机请求：{effects.HttpRequests[0].HttpMethod} {effects.HttpRequests[0].HttpUrl}";
                }
                else
                {
                    MagicWidgetStateBag stSnap;
                    Dictionary<string, MagicSourceDataSnapshot> srcSnap;
                    ImmutableArray<MagicLoopbackGrant> grants;
                    lock (_owner._lock)
                    {
                        stSnap = _record.State.Clone();
                        srcSnap = new Dictionary<string, MagicSourceDataSnapshot>(_record.Sources, StringComparer.Ordinal);
                        grants = _record.Plan.Permissions.LoopbackGrants;
                    }
                    foreach (var httpAct in effects.HttpRequests)
                    {
                        var (ok, err) = await _owner._loopbackBroker.ExecuteActionAsync(httpAct, grants, stSnap, srcSnap, ct).ConfigureAwait(false);
                        if (!ok && !string.IsNullOrEmpty(err))
                            banner = err;
                    }
                }
            }

            if (effects.OpenXLogin)
            {
                if (_isPreview)
                {
                    banner = "添加至桌面后点击登录 X 账号";
                }
                else
                {
                    banner = "正在打开 X 登录窗口…";
                    _owner._xTimelineBroker.OpenInteractiveLogin(_rawJson =>
                    {
                        _ = Task.Run(() => _owner.RefreshSourcesForRecordAsync(_record, force: true, CancellationToken.None));
                    });
                }
            }

            var snap = RefreshAndBroadcast(banner);
            _owner.RecomputeCoordinatorSchedule();

            if (!effects.RefreshSourceIds.IsDefaultOrEmpty ||
                (!_isPreview && (!string.IsNullOrWhiteSpace(effects.MediaCommand) || (!effects.HttpRequests.IsDefaultOrEmpty && effects.HttpRequests.Length > 0))))
            {
                await _owner.RefreshSourcesForRecordAsync(_record, force: true, ct).ConfigureAwait(false);
                snap = _current;
            }

            return new MagicResult<MagicSnapshot>(MagicOutcome.Ok, snap);
        }

        public async Task<MagicResult<MagicSnapshot>> TestSourcesNowAsync(CancellationToken ct = default)
        {
            if (_disposed)
                return new MagicResult<MagicSnapshot>(MagicOutcome.NotFound, null, "会话已释放");

            await _owner.RefreshSourcesForRecordAsync(_record, force: true, ct).ConfigureAwait(false);

            string? sourceError = null;
            lock (_owner._lock)
            {
                sourceError = _record.Sources.Values
                    .Select(s => s.LastError)
                    .FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));
            }

            if (!string.IsNullOrWhiteSpace(sourceError))
                return new MagicResult<MagicSnapshot>(MagicOutcome.Invalid, _current, sourceError);

            return new MagicResult<MagicSnapshot>(MagicOutcome.Ok, _current);
        }

        public void ReportRenderFault(long snapshotSequence, string errorDetail)
        {
            if (_disposed) return;
            _owner.RecordFault(_record, _isPreview, "RENDER_FAULT", string.IsNullOrWhiteSpace(errorDetail) ? "渲染异常" : errorDetail);
            RefreshAndBroadcast();
        }

        public MagicSnapshot RefreshAndBroadcast(string? notice = null)
        {
            var snap = BuildSnapshot(notice);
            _current = snap;
            DispatchUi(() => Changed?.Invoke(snap));
            return snap;
        }

        private MagicSnapshot BuildSnapshot(string? notice)
        {
            var nowUtc = DateTimeOffset.UtcNow;
            lock (_owner._lock)
            {
                long seq = ++_record.SnapshotSequence;
                bool isLoading = _record.Sources.Values.Any(s => s.IsLoading);
                bool isStale = _record.Sources.Values.Any(s => s.IsStale);

                if (_record.Health == MagicHealth.Tripped)
                {
                    return new MagicSnapshot(
                        WidgetId: _record.WidgetId,
                        Revision: _record.Meta.Revision,
                        Sequence: seq,
                        Health: MagicHealth.Tripped,
                        Title: _record.Plan.Title,
                        Icon: _record.Plan.Icon,
                        AccentColor: _record.Plan.AccentColor,
                        IsSourceLoading: false,
                        IsSourceStale: false,
                        BannerNotice: _record.Meta.TrippedReason ?? "小组件已安全隔离",
                        Root: null,
                        Issues: _record.RecentIssues.TakeLast(6).ToImmutableArray(),
                        Size: _record.Plan.Size,
                        Surface: _record.Meta.Surface,
                        TopBarSlot: _record.Meta.TopBarSlot,
                        DockSpec: _owner.BuildDockSpec(_record, _isPreview));
                }

                var (root, issues) = MagicReducer.ProjectViewTree(_record.Plan, _record.State, _record.Sources, nowUtc);
                if (!issues.IsDefaultOrEmpty)
                {
                    _owner.RecordFault(_record, _isPreview, issues[0].Code, issues[0].Message);
                    if (_record.Health == MagicHealth.Tripped)
                    {
                        return new MagicSnapshot(
                            WidgetId: _record.WidgetId,
                            Revision: _record.Meta.Revision,
                            Sequence: seq,
                            Health: MagicHealth.Tripped,
                            Title: _record.Plan.Title,
                            Icon: _record.Plan.Icon,
                            AccentColor: _record.Plan.AccentColor,
                            IsSourceLoading: false,
                            IsSourceStale: false,
                            BannerNotice: issues[0].Message,
                            Root: null,
                            Issues: issues,
                            Size: _record.Plan.Size,
                            Surface: _record.Meta.Surface,
                            TopBarSlot: _record.Meta.TopBarSlot,
                            DockSpec: _owner.BuildDockSpec(_record, _isPreview));
                    }
                    // Retain last good root on transient Degraded fault
                    root = _record.LastGoodRoot ?? root;
                }
                else
                {
                    _record.LastGoodRoot = root;
                    // Auto-recover Degraded -> Healthy if no faults in last 60s
                    if (_record.Health == MagicHealth.Degraded &&
                        _record.FaultTimestamps.All(t => nowUtc - t > CircuitFaultWindow))
                    {
                        _record.FaultTimestamps.Clear();
                        _record.Health = MagicHealth.Healthy;
                    }
                }

                bool isActiveWorking = _isPreview || MagicReducer.EvaluateIsActiveWorking(
                    _record.Plan, _record.State, _record.Sources, root, nowUtc, _record.ExternalActiveOverride);

                return new MagicSnapshot(
                    WidgetId: _record.WidgetId,
                    Revision: _record.Meta.Revision,
                    Sequence: seq,
                    Health: _record.Health,
                    Title: _record.Plan.Title,
                    Icon: _record.Plan.Icon,
                    AccentColor: _record.Plan.AccentColor,
                    IsSourceLoading: isLoading,
                    IsSourceStale: isStale,
                    BannerNotice: notice,
                    Root: root,
                    Issues: issues,
                    Size: _record.Plan.Size,
                    Surface: _record.Meta.Surface,
                    TopBarSlot: _record.Meta.Surface == MagicSurface.TopBar ? MagicTopBarSlot.Center : _record.Meta.TopBarSlot,
                    DockSpec: _owner.BuildDockSpec(_record, _isPreview),
                    HideWhenIdle: _record.Plan.HideWhenIdle,
                    IsActiveWorking: isActiveWorking,
                    IsWideTextTopBar: _record.Plan.IsWideTextTopBar);
            }
        }

        public ValueTask DisposeAsync()
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            lock (_owner._lock)
            {
                _owner._activeSessions.Remove(this);
            }
            _owner.RecomputeCoordinatorSchedule();
            return ValueTask.CompletedTask;
        }
    }
}
