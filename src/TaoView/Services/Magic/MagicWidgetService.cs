using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using TaoView.Models;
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
    private const int TotalRequestTimeoutMs = 180_000;
    private const int CircuitFaultThreshold = 3;
    private static readonly TimeSpan CircuitFaultWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DraftTtl = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan MinSourceRefreshInterval = TimeSpan.FromSeconds(30);

    private sealed class DraftEntry
    {
        public required MagicDraft Draft { get; init; }
        public required MagicCompiledPlan Plan { get; init; }
        public required MagicWidgetStateBag InitialState { get; init; }
        public required string Requirement { get; init; }
        public Guid? ReplaceWidgetId { get; init; }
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
    }

    private readonly IConfigService _config;
    private readonly IShellCoordinator _shell;
    private readonly IDesktopItemsService _desktopItems;
    private readonly AgentCliService _agentClis;
    private readonly IMagicProcessRunner _runner;
    private readonly MagicStore _store;
    private readonly MagicSourceBroker _broker;

    private readonly object _lock = new();
    private readonly Dictionary<Guid, InstalledRecord> _records = new();
    private readonly Dictionary<Guid, DraftEntry> _drafts = new();
    private readonly List<MagicSessionImpl> _activeSessions = new();
    private readonly System.Threading.Timer _coordinatorTimer;
    private readonly System.Threading.Timer _stateFlushTimer;

    private ImmutableArray<MagicEntry> _installed = ImmutableArray<MagicEntry>.Empty;
    private int _generating;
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

        _coordinatorTimer = new System.Threading.Timer(_ => OnCoordinatorTick(), null, Timeout.Infinite, Timeout.Infinite);
        _stateFlushTimer = new System.Threading.Timer(_ => FlushDirtyStates(), null, Timeout.Infinite, Timeout.Infinite);

        MagicJobProcessRunner.SweepStaleTempDirectoriesAsync();
        LoadInstalledFromDisk();
        _config.ConfigChanged += OnConfigChanged;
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
                candidates = clis
                    .Where(c => c.Availability == MagicAvailability.Ready && c.Provider != MagicProvider.OpenCode)
                    .ToList();
            }
            else if (request.Provider == MagicProvider.OpenCode)
            {
                const string opencodeMsg = "OpenCode 暂不支持无工具只读沙箱，请使用 agy / codex / claude";
                Report(request.Provider, 0, MagicPhase.Failed, false, opencodeMsg);
                return new MagicGenerationResult(MagicOutcome.Unavailable, null, opencodeMsg, ImmutableArray<MagicAttempt>.Empty, ImmutableArray<MagicIssue>.Empty);
            }
            else
            {
                var explicitCli = clis.FirstOrDefault(c => c.Provider == request.Provider);
                if (explicitCli is null || explicitCli.Availability != MagicAvailability.Ready)
                {
                    string reason = explicitCli is null ? "未找到指定 CLI" : $"{explicitCli.DisplayName} 当前不可用（{explicitCli.StatusText}）";
                    Report(request.Provider, 0, MagicPhase.Failed, false, reason);
                    return new MagicGenerationResult(MagicOutcome.Unavailable, null, reason, ImmutableArray<MagicAttempt>.Empty, ImmutableArray<MagicIssue>.Empty);
                }
                candidates = new List<AgentCliInfo> { explicitCli };
            }

            if (candidates.Count == 0)
            {
                const string zeroMsg = "未检测到可用的本地 Agent CLI，请至少安装一个（如 agy / codex / claude）";
                Report(null, 0, MagicPhase.Failed, false, zeroMsg);
                return new MagicGenerationResult(MagicOutcome.Unavailable, null, zeroMsg, ImmutableArray<MagicAttempt>.Empty, ImmutableArray<MagicIssue>.Empty);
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
                    }
                }
            }

            string requirement = request.Requirement.Trim();
            if (requirement.Length > 2000) requirement = requirement[..2000];

            bool repairUsedGlobally = false;
            int attemptCounter = 0;
            ImmutableArray<MagicIssue> lastIssues = ImmutableArray<MagicIssue>.Empty;
            string lastFailureMsg = "生成失败";

            for (int ci = 0; ci < candidates.Count; ci++)
            {
                if (ct.IsCancellationRequested)
                {
                    Report(null, attemptCounter, MagicPhase.Cancelled, false, "已取消生成");
                    return new MagicGenerationResult(MagicOutcome.Cancelled, null, "已取消生成", attempts.ToImmutable(), lastIssues);
                }

                var cliInfo = candidates[ci];
                var cliExec = _agentClis.GetExecutable(cliInfo.Provider);
                if (cliExec is null) continue;

                attemptCounter++;
                bool useTransport = MagicProviderAdapters.UsesTransportSchema(cliInfo.Provider);
                string prompt = MagicSchema.BuildGenerationPrompt(requirement, request.RequestedSize, existingManifestJson, useTransport);

                var (success, plan, unsupported, repairCandidateJson, issues, errMsg, isTimedOut) =
                    await ExecuteSingleAttemptAsync(
                        cliInfo, cliExec, prompt, targetWidgetId, request.RequestedSize,
                        attemptCounter, isRepair: false, attempts, Report, token).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    Report(cliInfo.Provider, attemptCounter, MagicPhase.Cancelled, false, "已取消生成");
                    return new MagicGenerationResult(MagicOutcome.Cancelled, null, "已取消生成", attempts.ToImmutable(), lastIssues);
                }

                if (unsupported)
                {
                    const string unsupMsg = "该需求超出安全桌面小组件边界";
                    Report(cliInfo.Provider, attemptCounter, MagicPhase.Failed, false, unsupMsg);
                    return new MagicGenerationResult(MagicOutcome.UnsupportedRequest, null, unsupMsg, attempts.ToImmutable(), issues);
                }

                // Max-1 repair retry on schema/validation error for the same CLI
                if (!success && !repairUsedGlobally && !string.IsNullOrEmpty(repairCandidateJson) && !issues.IsDefaultOrEmpty && !token.IsCancellationRequested)
                {
                    repairUsedGlobally = true;
                    attemptCounter++;
                    string repairPrompt = MagicSchema.BuildRepairPrompt(requirement, request.RequestedSize, repairCandidateJson, issues, useTransport);

                    (success, plan, unsupported, _, issues, errMsg, isTimedOut) =
                        await ExecuteSingleAttemptAsync(
                            cliInfo, cliExec, repairPrompt, targetWidgetId, request.RequestedSize,
                            attemptCounter, isRepair: true, attempts, Report, token).ConfigureAwait(false);

                    if (ct.IsCancellationRequested)
                    {
                        Report(cliInfo.Provider, attemptCounter, MagicPhase.Cancelled, true, "已取消生成");
                        return new MagicGenerationResult(MagicOutcome.Cancelled, null, "已取消生成", attempts.ToImmutable(), lastIssues);
                    }
                    if (unsupported)
                    {
                        const string unsupMsg = "该需求超出安全桌面小组件边界";
                        Report(cliInfo.Provider, attemptCounter, MagicPhase.Failed, true, unsupMsg);
                        return new MagicGenerationResult(MagicOutcome.UnsupportedRequest, null, unsupMsg, attempts.ToImmutable(), issues);
                    }
                }

                if (success && plan is not null)
                {
                    var nowUtc = DateTimeOffset.UtcNow;
                    var (initialState, resetKeys) = MagicReducer.MigrateState(plan, existingState, nowUtc);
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
                        GeneratedBy: cliInfo.Provider,
                        ProviderVersion: cliInfo.Version,
                        ExpiresUtc: nowUtc.Add(DraftTtl),
                        ResetStateKeys: resetKeys);

                    lock (_lock)
                    {
                        PruneExpiredDraftsLocked();
                        _drafts[ticket] = new DraftEntry
                        {
                            Draft = draft,
                            Plan = plan,
                            InitialState = initialState,
                            Requirement = requirement,
                            ReplaceWidgetId = request.ReplaceWidgetId
                        };
                    }

                    Report(cliInfo.Provider, attemptCounter, MagicPhase.PreviewReady, false, $"已由 {cliInfo.Provider} 生成就绪");
                    return new MagicGenerationResult(MagicOutcome.Ok, draft, null, attempts.ToImmutable(), ImmutableArray<MagicIssue>.Empty);
                }

                lastIssues = issues;
                lastFailureMsg = errMsg;

                if (ci + 1 < candidates.Count && request.Provider == MagicProvider.Auto && !token.IsCancellationRequested)
                {
                    var nextCli = candidates[ci + 1];
                    Report(nextCli.Provider, attemptCounter, MagicPhase.FallingBack, false, $"{cliInfo.Provider} 失败，切换至 {nextCli.Provider}…");
                }
                else if (isTimedOut && totalCts.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    Report(cliInfo.Provider, attemptCounter, MagicPhase.Failed, false, "生成超时");
                    return new MagicGenerationResult(MagicOutcome.TimedOut, null, "生成超时，请稍后重试", attempts.ToImmutable(), lastIssues);
                }
            }

            Report(null, attemptCounter, MagicPhase.Failed, false, lastFailureMsg);
            return new MagicGenerationResult(MagicOutcome.Invalid, null, lastFailureMsg, attempts.ToImmutable(), lastIssues);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Report(null, 0, MagicPhase.Cancelled, false, "已取消生成");
            return new MagicGenerationResult(MagicOutcome.Cancelled, null, "已取消生成", attempts.ToImmutable(), ImmutableArray<MagicIssue>.Empty);
        }
        catch (OperationCanceledException)
        {
            Report(null, 0, MagicPhase.Failed, false, "生成超时");
            return new MagicGenerationResult(MagicOutcome.TimedOut, null, "生成超时", attempts.ToImmutable(), ImmutableArray<MagicIssue>.Empty);
        }
        finally
        {
            Interlocked.Exchange(ref _generating, 0);
        }
    }

    private async Task<(bool Ok, MagicCompiledPlan? Plan, bool Unsupported, string? CandidateJson, ImmutableArray<MagicIssue> Issues, string Error, bool TimedOut)>
        ExecuteSingleAttemptAsync(
            AgentCliInfo cliInfo,
            MagicCliExecutable cliExec,
            string prompt,
            Guid widgetId,
            MagicSize? requestedSize,
            int attemptNum,
            bool isRepair,
            ImmutableArray<MagicAttempt>.Builder attempts,
            Action<MagicProvider?, int, MagicPhase, bool, string> report,
            CancellationToken ct)
    {
        string attemptDir = Path.Combine(MagicJobProcessRunner.GetTempBaseRoot(), Guid.NewGuid().ToString("N"));
        try
        {
            report(cliInfo.Provider, attemptNum, isRepair ? MagicPhase.Repairing : MagicPhase.Starting, isRepair,
                isRepair ? $"正在用 {cliInfo.Provider} 修复结构…" : $"正在用 {cliInfo.Provider} 生成…");

            var (spec, outFile) = MagicProviderAdapters.BuildProcessSpec(cliExec, prompt, attemptDir);
            report(cliInfo.Provider, attemptNum, isRepair ? MagicPhase.Repairing : MagicPhase.Generating, isRepair,
                isRepair ? $"{cliInfo.Provider} 修复中…" : $"{cliInfo.Provider} 生成中…");

            var procRes = await _runner.RunAsync(spec, ct).ConfigureAwait(false);
            if (!procRes.Started)
            {
                string err = procRes.StartError ?? "启动失败";
                attempts.Add(new MagicAttempt(cliInfo.Provider, cliInfo.Version, attemptNum, isRepair, "START_FAILED", null, procRes.ElapsedMs, err));
                return (false, null, false, null, ImmutableArray<MagicIssue>.Empty, err, false);
            }
            if (procRes.Cancelled)
            {
                attempts.Add(new MagicAttempt(cliInfo.Provider, cliInfo.Version, attemptNum, isRepair, "CANCELLED", procRes.ExitCode, procRes.ElapsedMs, "已取消"));
                return (false, null, false, null, ImmutableArray<MagicIssue>.Empty, "已取消", false);
            }
            if (procRes.TimedOut)
            {
                attempts.Add(new MagicAttempt(cliInfo.Provider, cliInfo.Version, attemptNum, isRepair, "TIMED_OUT", procRes.ExitCode, procRes.ElapsedMs, "响应超时"));
                return (false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 响应超时", true);
            }
            if (procRes.OutputLimitExceeded)
            {
                attempts.Add(new MagicAttempt(cliInfo.Provider, cliInfo.Version, attemptNum, isRepair, "OUTPUT_LIMIT", procRes.ExitCode, procRes.ElapsedMs, "输出超限"));
                return (false, null, false, null, ImmutableArray<MagicIssue>.Empty, "CLI 输出超出安全上限", false);
            }
            if (procRes.ExitCode != 0)
            {
                string errSnippet = FirstLine(procRes.Stderr, procRes.Stdout, $"退出码 {procRes.ExitCode}");
                attempts.Add(new MagicAttempt(cliInfo.Provider, cliInfo.Version, attemptNum, isRepair, "NON_ZERO_EXIT", procRes.ExitCode, procRes.ElapsedMs, errSnippet));
                return (false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 调用失败：{errSnippet}", false);
            }

            report(cliInfo.Provider, attemptNum, MagicPhase.Extracting, isRepair, "解析生成结果…");
            var (extractedOk, candidateJson, isUnsupported, extractErr) =
                MagicProviderAdapters.ExtractCandidateJson(cliInfo.Provider, procRes.Stdout, outFile);

            if (isUnsupported)
            {
                attempts.Add(new MagicAttempt(cliInfo.Provider, cliInfo.Version, attemptNum, isRepair, "UNSUPPORTED", 0, procRes.ElapsedMs, "需求超出安全边界"));
                return (false, null, true, candidateJson, ImmutableArray<MagicIssue>.Empty, "该需求超出安全桌面小组件边界", false);
            }
            if (!extractedOk)
            {
                attempts.Add(new MagicAttempt(cliInfo.Provider, cliInfo.Version, attemptNum, isRepair, "EXTRACT_FAILED", 0, procRes.ElapsedMs, extractErr));
                return (false, null, false, null, ImmutableArray<MagicIssue>.Empty, extractErr, false);
            }

            report(cliInfo.Provider, attemptNum, MagicPhase.Validating, isRepair, "校验安全边界…");
            var validated = MagicValidator.ValidateAndCompile(candidateJson, widgetId, requestedSize);
            if (validated.Outcome != MagicOutcome.Ok || validated.Value is null)
            {
                string vErr = validated.ErrorMessage ?? "结构校验失败";
                attempts.Add(new MagicAttempt(cliInfo.Provider, cliInfo.Version, attemptNum, isRepair, "VALIDATION_FAILED", 0, procRes.ElapsedMs, vErr));
                return (false, null, false, candidateJson, validated.Issues, vErr, false);
            }

            attempts.Add(new MagicAttempt(cliInfo.Provider, cliInfo.Version, attemptNum, isRepair, "OK", 0, procRes.ElapsedMs, "生成成功"));
            return (true, validated.Value, false, candidateJson, ImmutableArray<MagicIssue>.Empty, string.Empty, false);
        }
        finally
        {
            TryDeleteDir(attemptDir);
        }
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
        bool isUpdate;

        lock (_lock)
        {
            isUpdate = _records.ContainsKey(widgetId);
            if (!isUpdate && _records.Count >= MaxInstalledWidgets)
                return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.LimitReached, null, $"已达 Magic 小组件数量上限 ({MaxInstalledWidgets})"));

            int enabledCount = _config.Current.Widgets.Cards.Count(c => c.Type == WidgetCardType.MagicWidget && c.Enabled);
            if (!isUpdate && enabledCount >= MaxEnabledWidgets)
                return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.LimitReached, null, $"桌面最多同时启用 {MaxEnabledWidgets} 张 Magic 小组件"));
        }

        var nowUtc = DateTimeOffset.UtcNow;
        long nextRevision = 1;
        DateTimeOffset createdUtc = nowUtc;
        lock (_lock)
        {
            if (_records.TryGetValue(widgetId, out var existing))
            {
                nextRevision = existing.Meta.Revision + 1;
                createdUtc = existing.Meta.CreatedUtc;
                cardId = existing.Meta.CardId;
            }
        }

        var meta = new MagicWidgetMeta
        {
            WidgetId = widgetId.ToString("N"),
            CardId = cardId,
            Revision = nextRevision,
            Digest = draftEntry.Plan.Digest,
            Title = draftEntry.Plan.Title,
            Subtitle = draftEntry.Plan.Subtitle,
            Icon = draftEntry.Plan.Icon,
            AccentColor = draftEntry.Plan.AccentColor,
            Size = draftEntry.Plan.Size,
            Provider = draftEntry.Draft.GeneratedBy,
            ProviderVersion = draftEntry.Draft.ProviderVersion,
            LastRequirement = draftEntry.Requirement,
            TrippedDigest = null,
            TrippedReason = null,
            CreatedUtc = createdUtc,
            UpdatedUtc = nowUtc
        };

        // 1. Atomically write widget directory BEFORE touching config.json
        if (!_store.TrySaveWidgetBundle(widgetId, draftEntry.Plan.FormattedManifestJson, meta, draftEntry.Plan, draftEntry.InitialState, out string saveErr))
        {
            return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.StorageFailure, null, $"保存小组件失败：{saveErr}"));
        }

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

        // 2. Update TaoViewConfig non-destructively (right-column-first placement for new cards)
        var (spanCols, spanRows) = draftEntry.Plan.Size.ToGridSpan();
        double widthDip = spanCols <= 8 ? 139 : 295;
        double heightDip = spanRows <= 8 ? 139 : 295;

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
                _config.Update(cfg =>
                {
                    var c = FindCard(cfg, change.WidgetId);
                    if (c is not null) c.Enabled = false;
                });
                RebuildInstalledListAndNotify();
                RecomputeCoordinatorSchedule();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));

            case MagicEdit.Show:
            {
                int enabledCount = _config.Current.Widgets.Cards.Count(c =>
                    c.Type == WidgetCardType.MagicWidget &&
                    c.Enabled &&
                    !string.Equals(c.MagicWidgetId, change.WidgetId.ToString("N"), StringComparison.OrdinalIgnoreCase));
                if (enabledCount >= MaxEnabledWidgets)
                    return new MagicResult<MagicEntry>(MagicOutcome.LimitReached, null, $"桌面最多同时启用 {MaxEnabledWidgets} 张 Magic 小组件");

                _config.Update(cfg =>
                {
                    var c = FindCard(cfg, change.WidgetId);
                    if (c is not null) c.Enabled = true;
                });
                RebuildInstalledListAndNotify();
                RecomputeCoordinatorSchedule();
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
                WidgetId = draftEntry.Plan.WidgetId.ToString("N"),
                CardId = "preview",
                Revision = 1,
                Digest = draftEntry.Plan.Digest,
                Title = draftEntry.Plan.Title,
                Subtitle = draftEntry.Plan.Subtitle,
                Icon = draftEntry.Plan.Icon,
                AccentColor = draftEntry.Plan.AccentColor,
                Size = draftEntry.Plan.Size,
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

                var compiled = MagicValidator.ValidateAndCompile(manifestJson, id);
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
        }
        RebuildInstalledListAndNotify();
    }

    private void OnConfigChanged(TaoViewConfig cfg) => RebuildInstalledListAndNotify();

    private void RebuildInstalledListAndNotify()
    {
        ImmutableArray<MagicEntry> list;
        lock (_lock)
        {
            list = _records.Values
                .OrderByDescending(r => r.Meta.UpdatedUtc)
                .Select(BuildEntry)
                .ToImmutableArray();
        }
        _installed = list;
        DispatchUi(() => InstalledChanged?.Invoke(list));
    }

    private MagicEntry BuildEntry(InstalledRecord rec)
    {
        var card = FindCard(_config.Current, rec.WidgetId);
        return new MagicEntry(
            WidgetId: rec.WidgetId,
            CardId: card?.Id ?? rec.Meta.CardId,
            Revision: rec.Meta.Revision,
            Title: rec.Plan.Title,
            Subtitle: rec.Plan.Subtitle,
            Icon: rec.Plan.Icon,
            AccentColor: rec.Plan.AccentColor,
            Size: rec.Plan.Size,
            Enabled: card?.Enabled ?? false,
            Health: rec.Health,
            HasDataSources: rec.Plan.DataSources.Count > 0,
            Provider: rec.Meta.Provider,
            UpdatedUtc: rec.Meta.UpdatedUtc);
    }

    private static DesktopCardConfig? FindCard(TaoViewConfig cfg, Guid widgetId) =>
        cfg.Widgets.Cards.FirstOrDefault(c =>
            c.Type == WidgetCardType.MagicWidget &&
            string.Equals(c.MagicWidgetId, widgetId.ToString("N"), StringComparison.OrdinalIgnoreCase));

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

            if (is15sBeat && !sess.IsPreview && rec.Plan.DataSources.Count > 0)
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

                int cooldownSec = force
                    ? (int)MinSourceRefreshInterval.TotalSeconds
                    : prev is { ConsecutiveFailures: > 0 }
                        ? Math.Min(3600, Math.Max(spec.RefreshSeconds, 30 * (1 << Math.Min(prev.ConsecutiveFailures, 7))))
                        : Math.Max((int)MinSourceRefreshInterval.TotalSeconds, spec.RefreshSeconds);

                if (lastTry == default || (nowUtc - lastTry).TotalSeconds >= cooldownSec || (force && prev?.LastSuccessUtc is null))
                {
                    rec.LastSourceAttemptUtc[id] = nowUtc;
                    rec.Sources[id] = new MagicSourceDataSnapshot
                    {
                        SourceId = id,
                        Fields = prev?.Fields ?? MagicSourceBroker.CreateDefaultSnapshot(spec, true).Fields,
                        Series = prev?.Series ?? ImmutableArray<double>.Empty,
                        IsLoading = true,
                        IsStale = prev?.IsStale ?? false,
                        LastSuccessUtc = prev?.LastSuccessUtc,
                        LastError = prev?.LastError,
                        ConsecutiveFailures = prev?.ConsecutiveFailures ?? 0
                    };
                    dueSpecs.Add(spec);
                }
            }
        }

        if (dueSpecs.Count == 0) return;
        BroadcastSessionsForRecord(rec);

        foreach (var spec in dueSpecs)
        {
            MagicSourceDataSnapshot? prev;
            lock (_lock) rec.Sources.TryGetValue(spec.Id, out prev);

            var fetched = await _broker.FetchAsync(spec, prev, ct).ConfigureAwait(false);
            lock (_lock)
            {
                rec.Sources[spec.Id] = fetched;
            }
            BroadcastSessionsForRecord(rec);
        }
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
        _coordinatorTimer.Dispose();
        _stateFlushTimer.Dispose();
        FlushDirtyStates();
        _broker.Dispose();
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

            var snap = RefreshAndBroadcast(banner);
            _owner.RecomputeCoordinatorSchedule();

            if (!effects.RefreshSourceIds.IsDefaultOrEmpty)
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
                        Issues: _record.RecentIssues.TakeLast(6).ToImmutableArray());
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
                            Issues: issues);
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
                    Issues: issues);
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
