using System.Collections.Immutable;
using TaoView.Models;
using TaoView.Services.Magic;

namespace TaoView.Services;

public sealed partial class MagicWidgetService
{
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
            {
                if (rec.Meta.Surface == MagicSurface.Widget)
                {
                    string hex = rec.WidgetIdHex;
                    _config.Update(cfg =>
                    {
                        var c = FindCardByHex(cfg, hex);
                        if (c is not null) c.Enabled = false;
                    });
                }
                MagicWidgetMeta metaSnap;
                lock (_lock)
                {
                    rec.Meta.Enabled = false;
                    rec.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                    metaSnap = rec.Meta;
                }
                lock (rec.PersistenceGate)
                {
                    if (!rec.IsDeleted) _store.SaveMetaSafe(rec.WidgetId, metaSnap);
                }
                RebuildInstalledListAndNotify();
                RecomputeCoordinatorSchedule();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.Show:
            {
                List<(Guid Id, MagicWidgetMeta Meta)>? disabledTopBars = null;
                if (rec.Meta.Surface == MagicSurface.Widget)
                {
                    string hex = rec.WidgetIdHex;
                    int enabledCount = _config.Current.Widgets.Cards.Count(c =>
                        c.Type == WidgetCardType.MagicWidget &&
                        c.Enabled &&
                        !string.Equals(c.MagicWidgetId, hex, StringComparison.OrdinalIgnoreCase));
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
                            foreach (var other in _records.Values)
                            {
                                if (other.WidgetId != change.WidgetId && other.Meta.Surface == MagicSurface.TopBar && other.Meta.Enabled)
                                {
                                    other.Meta.Enabled = false;
                                    other.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                                    disabledTopBars ??= new List<(Guid, MagicWidgetMeta)>(2);
                                    disabledTopBars.Add((other.WidgetId, other.Meta));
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

                if (disabledTopBars is not null)
                {
                    foreach (var (otherId, otherMeta) in disabledTopBars)
                        _store.SaveMetaSafe(otherId, otherMeta);
                }

                MagicWidgetMeta showMeta;
                lock (_lock)
                {
                    rec.Meta.Enabled = true;
                    rec.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                    showMeta = rec.Meta;
                }
                lock (rec.PersistenceGate)
                {
                    if (!rec.IsDeleted) _store.SaveMetaSafe(rec.WidgetId, showMeta);
                }
                RebuildInstalledListAndNotify();
                RecomputeCoordinatorSchedule();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.ToggleDockFrame:
            {
                MagicWidgetMeta metaSnap;
                lock (_lock)
                {
                    rec.Meta.DockFrameStyle = change.DockFrameStyle ??
                        (rec.Meta.DockFrameStyle == MagicDockFrameStyle.Squircle ? MagicDockFrameStyle.Raw : MagicDockFrameStyle.Squircle);
                    rec.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                    rec.ProjectionCache.Invalidate();
                    metaSnap = rec.Meta;
                }
                lock (rec.PersistenceGate)
                {
                    if (!rec.IsDeleted) _store.SaveMetaSafe(rec.WidgetId, metaSnap);
                }
                BroadcastSessionsForRecord(rec);
                RebuildInstalledListAndNotify();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.SetTopBarSlot:
            {
                MagicWidgetMeta metaSnap;
                lock (_lock)
                {
                    rec.Meta.TopBarSlot = MagicTopBarSlot.Center;
                    rec.Meta.UpdatedUtc = DateTimeOffset.UtcNow;
                    rec.ProjectionCache.Invalidate();
                    metaSnap = rec.Meta;
                }
                lock (rec.PersistenceGate)
                {
                    if (!rec.IsDeleted) _store.SaveMetaSafe(rec.WidgetId, metaSnap);
                }
                BroadcastSessionsForRecord(rec);
                RebuildInstalledListAndNotify();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.MoveOrder:
            {
                int delta = change.OrderDelta ?? 0;
                if (delta != 0)
                {
                    List<(Guid Id, MagicWidgetMeta Meta)>? toPersist = null;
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
                                toPersist = new List<(Guid, MagicWidgetMeta)>(siblings.Count);
                                for (int i = 0; i < siblings.Count; i++)
                                {
                                    siblings[i].Meta.Order = i;
                                    toPersist.Add((siblings[i].WidgetId, siblings[i].Meta));
                                }
                            }
                        }
                    }
                    if (toPersist is not null)
                    {
                        foreach (var (sid, smeta) in toPersist)
                            _store.SaveMetaSafe(sid, smeta);
                    }
                    RebuildInstalledListAndNotify();
                }
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.Delete:
            {
                string hex = rec.WidgetIdHex;
                _config.Update(cfg =>
                {
                    cfg.Widgets.Cards.RemoveAll(c =>
                        c.Type == WidgetCardType.MagicWidget &&
                        string.Equals(c.MagicWidgetId, hex, StringComparison.OrdinalIgnoreCase));
                });

                ImmutableArray<MagicSessionImpl> sessions;
                lock (_lock)
                {
                    rec.IsDeleted = true;
                    _records.Remove(change.WidgetId);
                    sessions = DetachInstalledSessionsLocked(change.WidgetId);
                }
                for (int i = 0; i < sessions.Length; i++)
                    await sessions[i].DisposeAsync().ConfigureAwait(false);

                lock (rec.PersistenceGate)
                {
                    _store.DeleteWidgetDirectorySafe(change.WidgetId);
                }
                RebuildInstalledListAndNotify();
                RecomputeCoordinatorSchedule();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.ResetState:
            {
                var nowUtc = DateTimeOffset.UtcNow;
                MagicCompiledPlan planSnap;
                MagicWidgetStateBag stateSnap;
                MagicWidgetMeta metaSnap;
                long resetRev;
                lock (_lock)
                {
                    rec.State = MagicReducer.CreateDefaultState(rec.Plan, nowUtc);
                    rec.Health = MagicHealth.Healthy;
                    rec.FaultTimestamps.Clear();
                    rec.RecentIssues.Clear();
                    rec.Meta.TrippedDigest = null;
                    rec.Meta.TrippedReason = null;
                    rec.Meta.UpdatedUtc = nowUtc;
                    resetRev = ++rec.StateRevision;
                    rec.StateVersion++;
                    rec.HasUnpersistedState = false;
                    rec.ProjectionCache.Invalidate();
                    planSnap = rec.Plan;
                    stateSnap = rec.State.Clone();
                    metaSnap = rec.Meta;
                }
                lock (rec.PersistenceGate)
                {
                    if (!rec.IsDeleted)
                    {
                        if (_store.TrySaveState(rec.WidgetId, planSnap, stateSnap, out _))
                        {
                            lock (_lock)
                            {
                                if (rec.FlushedStateRevision < resetRev)
                                    rec.FlushedStateRevision = resetRev;
                            }
                        }
                        _store.SaveMetaSafe(rec.WidgetId, metaSnap);
                    }
                }
                BroadcastSessionsForRecord(rec);
                RebuildInstalledListAndNotify();
                RecomputeCoordinatorSchedule();
                return new MagicResult<MagicEntry>(MagicOutcome.Ok, BuildEntry(rec));
            }

            case MagicEdit.Retry:
            {
                MagicWidgetMeta metaSnap;
                lock (_lock)
                {
                    rec.Health = MagicHealth.Healthy;
                    rec.FaultTimestamps.Clear();
                    rec.RecentIssues.Clear();
                    rec.Meta.TrippedDigest = null;
                    rec.Meta.TrippedReason = null;
                    rec.ProjectionCache.Invalidate();
                    metaSnap = rec.Meta;
                }
                lock (rec.PersistenceGate)
                {
                    if (!rec.IsDeleted) _store.SaveMetaSafe(rec.WidgetId, metaSnap);
                }
                BroadcastSessionsForRecord(rec);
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
                MagicWidgetMeta metaSnap;
                MagicWidgetStateBag stateSnap;
                lock (_lock)
                {
                    rec.Plan = recompiled.Value;
                    rec.Meta.Size = targetSize;
                    rec.Meta.Digest = recompiled.Value.Digest;
                    rec.Meta.Revision++;
                    rec.Meta.UpdatedUtc = nowUtc;
                    rec.ProjectionCache.Invalidate();
                    metaSnap = rec.Meta;
                    stateSnap = rec.State.Clone();
                }
                lock (rec.PersistenceGate)
                {
                    if (!rec.IsDeleted)
                        _store.TrySaveWidgetBundle(rec.WidgetId, recompiled.Value.FormattedManifestJson, metaSnap, recompiled.Value, stateSnap, out _);
                }

                var (spanCols, spanRows) = targetSize.ToGridSpan();
                string hex = rec.WidgetIdHex;
                _config.Update(cfg =>
                {
                    var card = FindCardByHex(cfg, hex);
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
}
