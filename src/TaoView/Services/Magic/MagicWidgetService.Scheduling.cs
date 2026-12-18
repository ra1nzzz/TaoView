using System.Collections.Immutable;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services.Magic;

namespace TaoView.Services;

public sealed partial class MagicWidgetService
{
    private void RecomputeCoordinatorSchedule()
    {
        if (_disposed) return;

        int desiredMs = Timeout.Infinite;
        lock (_lock)
        {
            for (int i = 0; i < _activeSessions.Count; i++)
            {
                var sess = _activeSessions[i];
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

        MagicSessionImpl[] sessions;
        lock (_lock)
        {
            if (_activeSessions.Count == 0) return;
            sessions = _activeSessions.ToArray();
        }

        // Deduplicate per-record countdown advances and source refreshes when multiple subscribers share a record
        HashSet<InstalledRecord>? processedRecords = sessions.Length > 1 ? new HashSet<InstalledRecord>() : null;
        bool needReschedule = false;

        for (int i = 0; i < sessions.Length; i++)
        {
            var sess = sessions[i];
            if (!sess.Activity.Visible || sess.Activity.PausedByFullscreen) continue;
            var rec = sess.Record;
            if (rec.Health == MagicHealth.Tripped) continue;
            if (processedRecords is not null && !processedRecords.Add(rec)) continue;

            bool timerRunningBefore;
            bool countdownDone;
            lock (_lock)
            {
                timerRunningBefore = MagicReducer.HasActiveRunningTimer(rec.State);
                countdownDone = MagicReducer.AdvanceCountdownCompletions(rec.State, nowUtc);
                if (countdownDone)
                {
                    rec.StateVersion++;
                    if (!sess.IsPreview)
                    {
                        rec.StateRevision++;
                        rec.HasUnpersistedState = false;
                        _stateFlushTimer.Change(250, Timeout.Infinite);
                    }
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
                BroadcastVisibleSessionsForRecord(rec, nowUtc);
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
        List<MagicDataSourceSpec>? dueSpecs = null;
        bool notifyLoading = false;

        lock (_lock)
        {
            if (rec.Health == MagicHealth.Tripped || rec.IsDeleted) return;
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
                        rec.SourceRevision++;
                        notifyLoading = true;
                    }
                    else if (spec.Kind == MagicDataSourceKind.BuiltinXTimeline)
                    {
                        notifyLoading = true;
                    }

                    dueSpecs ??= new List<MagicDataSourceSpec>(2);
                    dueSpecs.Add(spec);
                }
            }
        }

        if (dueSpecs is null || dueSpecs.Count == 0) return;
        if (notifyLoading)
            BroadcastSessionsForRecord(rec);

        // Fetch non-templated sources first so templated sources see fresh values
        if (dueSpecs.Count > 1 &&
            dueSpecs[0].RawUrlTemplate is not null &&
            dueSpecs[0].RawUrlTemplate!.Contains("{{", StringComparison.Ordinal))
        {
            dueSpecs.Sort(static (a, b) =>
            {
                int aT = a.RawUrlTemplate is not null && a.RawUrlTemplate.Contains("{{", StringComparison.Ordinal) ? 1 : 0;
                int bT = b.RawUrlTemplate is not null && b.RawUrlTemplate.Contains("{{", StringComparison.Ordinal) ? 1 : 0;
                return aT.CompareTo(bT);
            });
        }

        for (int i = 0; i < dueSpecs.Count; i++)
        {
            var spec = dueSpecs[i];
            MagicSourceDataSnapshot? prev;
            MagicWidgetStateBag? stateSnap = null;
            Dictionary<string, MagicSourceDataSnapshot>? sourcesSnap = null;
            ImmutableArray<MagicLoopbackGrant> grants = default;

            lock (_lock)
            {
                rec.Sources.TryGetValue(spec.Id, out prev);
                if (spec.Kind == MagicDataSourceKind.LoopbackHttp)
                {
                    stateSnap = rec.State.Clone();
                    sourcesSnap = new Dictionary<string, MagicSourceDataSnapshot>(rec.Sources, StringComparer.Ordinal);
                    grants = rec.Plan.Permissions.LoopbackGrants;
                }
            }

            MagicSourceDataSnapshot fetched;
            if (spec.Kind == MagicDataSourceKind.BuiltinSmtc)
            {
                fetched = await FetchSmtcSnapshotAsync(spec, ct).ConfigureAwait(false);
            }
            else if (spec.Kind == MagicDataSourceKind.LoopbackHttp)
            {
                fetched = await _loopbackBroker.FetchSourceAsync(spec, grants, stateSnap!, sourcesSnap!, prev, ct).ConfigureAwait(false);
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
                rec.SourceRevision++;
            }
            BroadcastSessionsForRecord(rec);
        }
    }

    private static async Task<MagicSourceDataSnapshot> FetchSmtcSnapshotAsync(MagicDataSourceSpec spec, CancellationToken ct)
    {
        var smtc = await SmtcMediaHelper.GetCurrentSnapshotAsync(ct).ConfigureAwait(false);
        var fields = new Dictionary<string, object>(7, StringComparer.Ordinal)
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
}
