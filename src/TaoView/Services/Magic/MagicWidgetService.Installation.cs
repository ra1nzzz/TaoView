using System.Collections.Immutable;
using System.IO;
using TaoView.Models;
using TaoView.Services.Magic;

namespace TaoView.Services;

public sealed partial class MagicWidgetService
{
    public MagicResult<MagicEntry> PushExternalState(Guid widgetId, IReadOnlyDictionary<string, object?> updates, bool persist = false)
    {
        InstalledRecord? rec;
        bool anyValueChanged = false;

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
                if (key.Equals("active", StringComparison.OrdinalIgnoreCase) && rawVal is bool activeFlag)
                {
                    hasExplicitActive = true;
                    explicitActiveVal = activeFlag;
                    if (rec.ExternalActiveOverride != activeFlag)
                    {
                        rec.ExternalActiveOverride = activeFlag;
                        anyValueChanged = true;
                    }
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

                if (!rec.State.Values.TryGetValue(key, out var prevVal) || !ScalarValuesEqual(prevVal, coerced))
                {
                    rec.State.Values[key] = coerced;
                    anyValueChanged = true;
                }
            }

            if (!hasExplicitActive && pushedNonEmptyText && rec.ExternalActiveOverride == false)
            {
                rec.ExternalActiveOverride = null;
                anyValueChanged = true;
            }
            else if (hasExplicitActive && explicitActiveVal && rec.ExternalActiveOverride != true)
            {
                rec.ExternalActiveOverride = true;
                anyValueChanged = true;
            }

            if (anyValueChanged)
            {
                rec.StateVersion++;
                if (persist)
                {
                    rec.StateRevision++;
                    rec.HasUnpersistedState = false;
                    _stateFlushTimer.Change(250, Timeout.Infinite);
                }
                else
                {
                    rec.HasUnpersistedState = true;
                }
            }
            else if (persist && rec.HasUnpersistedState)
            {
                // Preserve durability: a later persistent push flushes previously transient state
                rec.StateRevision++;
                rec.HasUnpersistedState = false;
                _stateFlushTimer.Change(250, Timeout.Infinite);
            }
        }

        if (anyValueChanged)
        {
            BroadcastSessionsForRecord(rec);
        }
        return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
    }

    private static bool ScalarValuesEqual(object? a, object? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a is double da && b is double db) return da.Equals(db);
        if (a is bool ba && b is bool bb) return ba == bb;
        if (a is string sa && b is string sb) return string.Equals(sa, sb, StringComparison.Ordinal);
        return Equals(a, b);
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
        List<(Guid Id, MagicWidgetMeta Meta)>? topBarDisabledToSave = null;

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
                    foreach (var other in _records.Values)
                    {
                        if (other.WidgetId != widgetId && other.Meta.Surface == MagicSurface.TopBar && other.Meta.Enabled)
                        {
                            other.Meta.Enabled = false;
                            other.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                            topBarDisabledToSave ??= new List<(Guid, MagicWidgetMeta)>(2);
                            topBarDisabledToSave.Add((other.WidgetId, other.Meta));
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

        if (topBarDisabledToSave is not null)
        {
            foreach (var (otherId, otherMeta) in topBarDisabledToSave)
                _store.SaveMetaSafe(otherId, otherMeta);
        }

        var nowUtc = DateTimeOffset.UtcNow;
        long nextRevision = 1;
        DateTimeOffset createdUtc = nowUtc;
        string? existingDockAsset = null;
        bool existingDockIsGif = false;
        InstalledRecord? previousRec;

        lock (_lock)
        {
            if (_records.TryGetValue(widgetId, out previousRec))
            {
                nextRevision = previousRec.Meta.Revision + 1;
                createdUtc = previousRec.Meta.CreatedUtc;
                cardId = previousRec.Meta.CardId;
                nextOrder = previousRec.Meta.Order;
                existingDockAsset = previousRec.Meta.DockAssetFile;
                existingDockIsGif = previousRec.Meta.DockIsAnimatedGif;
            }
        }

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

        if (!_store.TrySaveWidgetBundle(widgetId, draftEntry.Plan.FormattedManifestJson, meta, draftEntry.Plan, draftEntry.InitialState, out string saveErr))
        {
            return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.StorageFailure, null, $"保存小组件失败：{saveErr}"));
        }

        if (surface == MagicSurface.Widget)
        {
            var (spanCols, spanRows) = draftEntry.Plan.Size.ToGridSpan();
            double widthDip = Math.Round(spanCols * TaoTokens.MicroGridUnitDip);
            double heightDip = Math.Round(spanRows * TaoTokens.MicroGridUnitDip);
            string widgetIdHex = widgetId.ToString("N");

            Interlocked.Increment(ref _suppressConfigRebuildDepth);
            try
            {
                _config.Update(cfg =>
                {
                    if (commit.EnableWidgetsIfDisabled && !cfg.Widgets.Enabled)
                        cfg.Widgets.Enabled = true;

                    var existingCard = FindCardByHex(cfg, widgetIdHex);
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
                            MagicWidgetId = widgetIdHex,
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

        InstalledRecord updatedRec;
        ImmutableArray<MagicSessionImpl> sessionsToNotify;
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
            sessionsToNotify = GetInstalledSessionsLocked(widgetId);
        }

        RebuildInstalledListAndNotify();

        if (!sessionsToNotify.IsDefaultOrEmpty)
        {
            for (int i = 0; i < sessionsToNotify.Length; i++)
                sessionsToNotify[i].RebindToRecord(updatedRec);
            BroadcastSessions(updatedRec, sessionsToNotify);
        }

        if (updatedRec.Plan.DataSources.Count > 0)
        {
            _ = RefreshSourcesForRecordAsync(updatedRec, force: true, ct);
        }

        RecomputeCoordinatorSchedule();
        return Task.FromResult(new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(updatedRec)));
    }

    private void PruneExpiredDraftsLocked()
    {
        var now = DateTimeOffset.UtcNow;
        List<Guid>? expired = null;
        foreach (var kv in _drafts)
        {
            if (kv.Value.Draft.ExpiresUtc < now)
            {
                expired ??= new List<Guid>(4);
                expired.Add(kv.Key);
            }
        }
        if (expired is not null)
        {
            for (int i = 0; i < expired.Count; i++)
                _drafts.Remove(expired[i]);
        }
    }
}
