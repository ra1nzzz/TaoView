using System.Collections.Immutable;
using System.Diagnostics;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services.Magic;

namespace TaoView.Services;

public sealed partial class MagicWidgetService
{
    public Task<MagicResult<IMagicSession>> OpenInstalledAsync(Guid widgetId, CancellationToken ct = default)
    {
        InstalledRecord? rec;
        lock (_lock)
        {
            if (!_records.TryGetValue(widgetId, out rec))
                return Task.FromResult(new MagicResult<IMagicSession>(MagicOutcome.NotFound, null, "未找到小组件"));
        }

        // Single initial projection in constructor (eliminates redundant OpenInstalled double projection)
        var session = new MagicSessionImpl(this, rec, isPreview: false);
        lock (_lock)
        {
            AddSessionLocked(session);
        }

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
            AddSessionLocked(session);
        }

        if (previewRec.Plan.DataSources.Count > 0)
        {
            _ = RefreshSourcesForRecordAsync(previewRec, force: true, ct);
        }
        RecomputeCoordinatorSchedule();
        return Task.FromResult(new MagicResult<IMagicSession>(MagicOutcome.Ok, session));
    }

    private void AddSessionLocked(MagicSessionImpl session)
    {
        _activeSessions.Add(session);
        if (session.IsPreview)
        {
            _previewSessions.Add(session);
        }
        else
        {
            Guid wid = session.WidgetId;
            _installedSessionsByWidget[wid] = _installedSessionsByWidget.TryGetValue(wid, out var existing)
                ? existing.Add(session)
                : ImmutableArray.Create(session);
        }
    }

    private void RemoveSessionLocked(MagicSessionImpl session)
    {
        _activeSessions.Remove(session);
        if (session.IsPreview)
        {
            _previewSessions.Remove(session);
            return;
        }

        Guid wid = session.WidgetId;
        if (_installedSessionsByWidget.TryGetValue(wid, out var existing))
        {
            var next = existing.Remove(session);
            if (next.IsEmpty) _installedSessionsByWidget.Remove(wid);
            else _installedSessionsByWidget[wid] = next;
        }
    }

    private ImmutableArray<MagicSessionImpl> GetInstalledSessionsLocked(Guid widgetId) =>
        _installedSessionsByWidget.TryGetValue(widgetId, out var arr)
            ? arr
            : ImmutableArray<MagicSessionImpl>.Empty;

    private ImmutableArray<MagicSessionImpl> DetachInstalledSessionsLocked(Guid widgetId)
    {
        if (!_installedSessionsByWidget.Remove(widgetId, out var removed) || removed.IsDefaultOrEmpty)
            return ImmutableArray<MagicSessionImpl>.Empty;

        for (int i = 0; i < removed.Length; i++)
            _activeSessions.Remove(removed[i]);

        return removed;
    }

    private void BroadcastSessionsForRecord(InstalledRecord rec)
    {
        ImmutableArray<MagicSessionImpl> installedTargets;
        MagicSessionImpl? previewTarget = null;

        lock (_lock)
        {
            if (_records.TryGetValue(rec.WidgetId, out var installedRec) && ReferenceEquals(installedRec, rec))
            {
                installedTargets = GetInstalledSessionsLocked(rec.WidgetId);
            }
            else
            {
                installedTargets = ImmutableArray<MagicSessionImpl>.Empty;
                for (int i = 0; i < _previewSessions.Count; i++)
                {
                    if (ReferenceEquals(_previewSessions[i].Record, rec))
                    {
                        previewTarget = _previewSessions[i];
                        break;
                    }
                }
            }
        }

        if (!installedTargets.IsDefaultOrEmpty)
        {
            BroadcastSessions(rec, installedTargets);
        }
        if (previewTarget is not null)
        {
            previewTarget.RefreshAndBroadcast();
        }
    }

    private void BroadcastVisibleSessionsForRecord(InstalledRecord rec, DateTimeOffset nowUtc)
    {
        ImmutableArray<MagicSessionImpl> installedTargets;
        MagicSessionImpl? previewTarget = null;

        lock (_lock)
        {
            if (_records.TryGetValue(rec.WidgetId, out var installedRec) && ReferenceEquals(installedRec, rec))
            {
                installedTargets = GetInstalledSessionsLocked(rec.WidgetId);
            }
            else
            {
                installedTargets = ImmutableArray<MagicSessionImpl>.Empty;
                for (int i = 0; i < _previewSessions.Count; i++)
                {
                    if (ReferenceEquals(_previewSessions[i].Record, rec))
                    {
                        previewTarget = _previewSessions[i];
                        break;
                    }
                }
            }
        }

        if (!installedTargets.IsDefaultOrEmpty)
        {
            for (int i = 0; i < installedTargets.Length; i++)
            {
                var s = installedTargets[i];
                if (s.Activity.Visible && !s.Activity.PausedByFullscreen)
                    s.RefreshAndBroadcast(notice: null, nowUtcOverride: nowUtc);
            }
        }
        if (previewTarget is not null && previewTarget.Activity.Visible && !previewTarget.Activity.PausedByFullscreen)
        {
            previewTarget.RefreshAndBroadcast(notice: null, nowUtcOverride: nowUtc);
        }
    }

    private static void BroadcastSessions(InstalledRecord rec, ImmutableArray<MagicSessionImpl> sessions)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        for (int i = 0; i < sessions.Length; i++)
        {
            // All subscribers for the same record share one cached projection via rec.ProjectionCache
            sessions[i].RefreshAndBroadcast(notice: null, nowUtcOverride: nowUtc);
        }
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
            _current = BuildSnapshot(notice: null, nowUtcOverride: null);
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

            if (input.Trigger == MagicTrigger.ToggleFeedPin)
                return HandleToggleFeedPin(input);

            if (input.Trigger == MagicTrigger.OpenFeedItem)
                return HandleOpenFeedItem(input);

            MagicReduceEffects effects;
            string? actionFaultDetail = null;
            lock (_owner._lock)
            {
                if (_record.Health == MagicHealth.Tripped)
                    return new MagicResult<MagicSnapshot>(MagicOutcome.Invalid, _current, "小组件已安全隔离");

                var nowUtc = DateTimeOffset.UtcNow;
                var (nextState, fx) = MagicReducer.Reduce(_record.Plan, _record.State, _record.Sources, input, nowUtc);
                effects = fx;
                if (fx.HasFault)
                {
                    actionFaultDetail = fx.FaultDetail ?? "动作执行异常";
                }
                else if (fx.StateChanged)
                {
                    _record.State = nextState;
                    _record.StateVersion++;
                    if (!_isPreview)
                    {
                        _record.StateRevision++;
                        _record.HasUnpersistedState = false;
                        _owner._stateFlushTimer.Change(250, Timeout.Infinite);
                    }
                }
            }

            if (actionFaultDetail is not null)
            {
                _owner.RecordFault(_record, _isPreview, "ACTION_FAULT", actionFaultDetail);
            }

            string? banner = await ExecuteSideEffectsAsync(effects, ct).ConfigureAwait(false);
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

        private MagicResult<MagicSnapshot> HandleToggleFeedPin(MagicInput input)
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

                    if (pinNotice is not null)
                    {
                        _record.StateVersion++;
                        if (!_isPreview)
                        {
                            _record.StateRevision++;
                            _record.HasUnpersistedState = false;
                            _owner._stateFlushTimer.Change(250, Timeout.Infinite);
                        }
                    }
                }
            }

            var pinSnap = RefreshAndBroadcast(pinNotice);
            return new MagicResult<MagicSnapshot>(MagicOutcome.Ok, pinSnap);
        }

        private MagicResult<MagicSnapshot> HandleOpenFeedItem(MagicInput input)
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

        private async Task<string?> ExecuteSideEffectsAsync(MagicReduceEffects effects, CancellationToken ct)
        {
            string? banner = effects.BannerNotice;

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

            return banner;
        }

        public async Task<MagicResult<MagicSnapshot>> TestSourcesNowAsync(CancellationToken ct = default)
        {
            if (_disposed)
                return new MagicResult<MagicSnapshot>(MagicOutcome.NotFound, null, "会话已释放");

            await _owner.RefreshSourcesForRecordAsync(_record, force: true, ct).ConfigureAwait(false);

            string? sourceError = null;
            lock (_owner._lock)
            {
                foreach (var s in _record.Sources.Values)
                {
                    if (!string.IsNullOrWhiteSpace(s.LastError))
                    {
                        sourceError = s.LastError;
                        break;
                    }
                }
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

        public MagicSnapshot RefreshAndBroadcast(string? notice = null, DateTimeOffset? nowUtcOverride = null)
        {
            if (_disposed) return _current;
            var snap = BuildSnapshot(notice, nowUtcOverride);
            _current = snap;
            DispatchUi(() =>
            {
                if (!_disposed) Changed?.Invoke(snap);
            });
            return snap;
        }

        private static MagicSnapshot CreateTrippedSnapshot(
            InstalledRecord rec,
            long seq,
            string? reason,
            ImmutableArray<MagicIssue> issues,
            MagicDockItemSpec? dockSpec) =>
            new(
                WidgetId: rec.WidgetId,
                Revision: rec.Meta.Revision,
                Sequence: seq,
                Health: MagicHealth.Tripped,
                Title: rec.Plan.Title,
                Icon: rec.Plan.Icon,
                AccentColor: rec.Plan.AccentColor,
                IsSourceLoading: false,
                IsSourceStale: false,
                BannerNotice: reason ?? "小组件已安全隔离",
                Root: null,
                Issues: issues,
                Size: rec.Plan.Size,
                Surface: rec.Meta.Surface,
                TopBarSlot: rec.Meta.TopBarSlot,
                DockSpec: dockSpec);

        private static MagicSnapshot CreateHealthySnapshot(
            InstalledRecord rec,
            long seq,
            bool isLoading,
            bool isStale,
            string? notice,
            MagicViewNode? root,
            ImmutableArray<MagicIssue> issues,
            MagicDockItemSpec? dockSpec,
            bool isActiveWorking) =>
            new(
                WidgetId: rec.WidgetId,
                Revision: rec.Meta.Revision,
                Sequence: seq,
                Health: rec.Health,
                Title: rec.Plan.Title,
                Icon: rec.Plan.Icon,
                AccentColor: rec.Plan.AccentColor,
                IsSourceLoading: isLoading,
                IsSourceStale: isStale,
                BannerNotice: notice,
                Root: root,
                Issues: issues,
                Size: rec.Plan.Size,
                Surface: rec.Meta.Surface,
                TopBarSlot: rec.Meta.Surface == MagicSurface.TopBar ? MagicTopBarSlot.Center : rec.Meta.TopBarSlot,
                DockSpec: dockSpec,
                HideWhenIdle: rec.Plan.HideWhenIdle,
                IsActiveWorking: isActiveWorking,
                IsWideTextTopBar: rec.Plan.IsWideTextTopBar);

        private MagicSnapshot BuildSnapshot(string? notice, DateTimeOffset? nowUtcOverride)
        {
            var nowUtc = nowUtcOverride ?? DateTimeOffset.UtcNow;
            var rec = _record;

            long seq;
            bool isLoading = false;
            bool isStale = false;
            MagicProjectionKey key;
            string? pendingFaultCode = null;
            string? pendingFaultMessage = null;
            ImmutableArray<MagicIssue> pendingIssues = ImmutableArray<MagicIssue>.Empty;
            MagicViewNode? pendingRoot = null;

            lock (_owner._lock)
            {
                seq = ++rec.SnapshotSequence;
                foreach (var s in rec.Sources.Values)
                {
                    if (s.IsLoading) isLoading = true;
                    if (s.IsStale) isStale = true;
                }

                if (rec.Health == MagicHealth.Tripped)
                {
                    return CreateTrippedSnapshot(
                        rec, seq, rec.Meta.TrippedReason,
                        rec.RecentIssues.TakeLast(6).ToImmutableArray(),
                        _owner.BuildDockSpec(rec, _isPreview));
                }

                long clockBucket = MagicRecordProjectionCache.ComputeClockBucket(rec.Plan, rec.State, nowUtc);
                key = new MagicProjectionKey(
                    PlanRevision: rec.Meta.Revision,
                    StateVersion: rec.StateVersion,
                    SourceRevision: rec.SourceRevision,
                    ClockBucket: clockBucket,
                    IsPreview: _isPreview,
                    Health: rec.Health,
                    IsSourceLoading: isLoading,
                    IsSourceStale: isStale,
                    ExternalActiveOverride: rec.ExternalActiveOverride,
                    DockFrameStyle: rec.Meta.DockFrameStyle);

                if (rec.ProjectionCache.TryGet(in key, out var cached) && cached is not null)
                {
                    return CreateHealthySnapshot(
                        rec, seq, isLoading, isStale, notice,
                        cached.Root, cached.Issues, cached.DockSpec, cached.IsActiveWorking);
                }

                var (root, issues) = MagicReducer.ProjectViewTree(rec.Plan, rec.State, rec.Sources, nowUtc);
                if (!issues.IsDefaultOrEmpty)
                {
                    pendingFaultCode = issues[0].Code;
                    pendingFaultMessage = issues[0].Message;
                    pendingIssues = issues;
                    pendingRoot = root;
                }
                else
                {
                    rec.LastGoodRoot = root;
                    if (rec.Health == MagicHealth.Degraded &&
                        rec.FaultTimestamps.All(t => nowUtc - t > CircuitFaultWindow))
                    {
                        rec.FaultTimestamps.Clear();
                        rec.Health = MagicHealth.Healthy;
                    }

                    bool isActiveWorking = _isPreview || MagicReducer.EvaluateIsActiveWorking(
                        rec.Plan, rec.State, rec.Sources, root, nowUtc, rec.ExternalActiveOverride);
                    var dockSpec = _owner.BuildDockSpec(rec, _isPreview);

                    rec.ProjectionCache.Store(new MagicCachedProjection(key, root, issues, isActiveWorking, dockSpec));
                    return CreateHealthySnapshot(rec, seq, isLoading, isStale, notice, root, issues, dockSpec, isActiveWorking);
                }
            }

            // Record fault outside _owner._lock to preserve lock ordering (never _lock -> PersistenceGate)
            _owner.RecordFault(rec, _isPreview, pendingFaultCode!, pendingFaultMessage!);

            lock (_owner._lock)
            {
                var dockSpec = _owner.BuildDockSpec(rec, _isPreview);
                if (rec.Health == MagicHealth.Tripped)
                {
                    return CreateTrippedSnapshot(rec, seq, pendingFaultMessage, pendingIssues, dockSpec);
                }

                var fallbackRoot = rec.LastGoodRoot ?? pendingRoot;
                bool isActiveWorking = _isPreview || MagicReducer.EvaluateIsActiveWorking(
                    rec.Plan, rec.State, rec.Sources, fallbackRoot, nowUtc, rec.ExternalActiveOverride);
                return CreateHealthySnapshot(rec, seq, isLoading, isStale, notice, fallbackRoot, pendingIssues, dockSpec, isActiveWorking);
            }
        }

        public ValueTask DisposeAsync()
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            lock (_owner._lock)
            {
                _owner.RemoveSessionLocked(this);
            }
            _owner.RecomputeCoordinatorSchedule();
            return ValueTask.CompletedTask;
        }
    }
}
