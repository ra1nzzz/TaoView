using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using TaoView.Models;
using TaoView.Services.Magic;

namespace TaoView.Services;

public sealed partial class MagicWidgetService
{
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

            string? referenceDocContext = null;
            if (LocalAppDiscoveryService.HasExplicitUrl(trimmedReq))
            {
                Report(candidates[0].Provider, 0, MagicPhase.Discovering, false, "正在直接读取参考链接…");
                referenceDocContext = await _lanBroker
                    .FetchPromptReferencesAsync(trimmedReq, _config.Current.LocalApi.Port, token)
                    .ConfigureAwait(false);
            }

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

            string requirement = trimmedReq.Length > 2000 ? trimmedReq[..2000] : trimmedReq;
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
                if (ci > 0 && remainingBudget < MinRemainingBudgetMs) break;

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

    public Task<MagicDockAssetValidationResult> ValidateAndStageDockAssetAsync(string sourceFilePath, CancellationToken ct = default)
        => Task.FromResult(MagicDockAssetHelper.ValidateAndStage(sourceFilePath, _config.DataDirectory));
}
