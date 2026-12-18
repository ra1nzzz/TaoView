using System.Diagnostics;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public sealed partial class NotesService
{
    internal Func<string, string> TokenProtector { get; set; } = DpapiHelper.ProtectToBase64;

    public void SaveToken(string? plaintextToken)
    {
        string trimmed = (plaintextToken ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            ClearToken();
            return;
        }

        string encrypted = TokenProtector(trimmed);
        if (string.IsNullOrWhiteSpace(encrypted))
            throw new InvalidOperationException("DPAPI 加密访问令牌失败，已保留原有密钥配置。");

        _config.Update(cfg =>
        {
            cfg.NotesSync.EncryptedTokenBase64 = encrypted;
        });
        PublishSyncState(BuildSyncState(isSyncing: false, lastSucceeded: true));
    }

    public void ClearToken()
    {
        _config.Update(cfg =>
        {
            cfg.NotesSync.EncryptedTokenBase64 = string.Empty;
        });
        PublishSyncState(BuildSyncState(isSyncing: false, lastSucceeded: true));
    }

    public string GetMaskedTokenPreview()
    {
        string plain = DecryptToken();
        if (string.IsNullOrEmpty(plain)) return string.Empty;
        if (plain.Length <= 8) return new string('•', plain.Length);
        return $"{plain[..4]}••••••••{plain[^4..]}";
    }

    public Task<IReadOnlyList<GitHubRouteProbeResult>> ProbeRoutesAsync(CancellationToken ct = default)
        => TrackAsyncOp(() => ProbeRoutesCoreAsync(ct));

    private async Task<IReadOnlyList<GitHubRouteProbeResult>> ProbeRoutesCoreAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposedFlag) != 0) return Array.Empty<GitHubRouteProbeResult>();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var probes = await _syncEngine.ProbeAllRoutesAsync(_config.Current.NotesSync, linked.Token).ConfigureAwait(false);
        _lastProbes = probes;
        PublishSyncState(BuildSyncState(isSyncing: false, lastSucceeded: _syncState.LastSucceeded));
        return probes;
    }

    public Task<NotesSyncResult> TestConnectionAndProbeAsync(CancellationToken ct = default)
        => TrackAsyncOp(() => TestConnectionAndProbeCoreAsync(ct));

    private async Task<NotesSyncResult> TestConnectionAndProbeCoreAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposedFlag) != 0)
            return new NotesSyncResult { Succeeded = false, Message = "服务已关闭" };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        PublishSyncState(BuildSyncState(isSyncing: true, lastSucceeded: _syncState.LastSucceeded, overrideMessage: "正在并发测速与测试连接…"));
        var (result, probes) = await _syncEngine.TestConnectionAsync(_config.Current.NotesSync, DecryptToken(), linked.Token).ConfigureAwait(false);
        _lastProbes = probes;

        if (Volatile.Read(ref _disposedFlag) == 0)
        {
            _config.Update(cfg =>
            {
                if (!string.IsNullOrEmpty(result.RouteId))
                    cfg.NotesSync.LastSyncRoute = result.RouteDisplayName;
                if (result.LatencyMs > 0)
                    cfg.NotesSync.LastSyncLatencyMs = result.LatencyMs;
                cfg.NotesSync.LastSyncMessage = result.Message;
            });

            PublishSyncState(BuildSyncState(
                isSyncing: false,
                lastSucceeded: result.Succeeded,
                overrideMessage: result.Message,
                routeId: result.RouteId,
                routeName: result.RouteDisplayName,
                latencyMs: result.LatencyMs));
        }
        return result;
    }

    public Task<NotesSyncResult> SyncNowAsync(CancellationToken ct = default)
        => TrackAsyncOp(() => SyncNowCoreAsync(ct));

    private async Task<NotesSyncResult> SyncNowCoreAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposedFlag) != 0)
            return new NotesSyncResult { Succeeded = false, Message = "服务已关闭" };

        FlushLocalStore();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        CancellationToken token = linked.Token;

        try
        {
            await _syncGate.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new NotesSyncResult { Succeeded = false, Message = "同步已取消" };
        }
        catch (ObjectDisposedException)
        {
            return new NotesSyncResult { Succeeded = false, Message = "服务已关闭" };
        }

        try
        {
            if (Volatile.Read(ref _disposedFlag) != 0 || token.IsCancellationRequested)
                return new NotesSyncResult { Succeeded = false, Message = "同步已取消" };

            var settings = _config.Current.NotesSync;
            string patToken = DecryptToken();

            PublishSyncState(BuildSyncState(isSyncing: true, lastSucceeded: _syncState.LastSucceeded, overrideMessage: "正在与 GitHub 私有仓库同步…"));

            List<QuickNoteEntry> localSnapshot;
            lock (_lock)
            {
                int count = _store.Notes.Count;
                localSnapshot = new List<QuickNoteEntry>(count);
                for (int i = 0; i < count; i++)
                    localSnapshot.Add(NotesHistoryIndex.CloneNote(_store.Notes[i]));
            }

            var (result, merged) = await _syncEngine.SyncNotesAsync(settings, patToken, localSnapshot, token).ConfigureAwait(false);
            if (Volatile.Read(ref _disposedFlag) != 0)
                return result;

            if (result.Succeeded && merged is not null)
            {
                QuickNoteEntry activeAfter;
                IReadOnlyList<QuickNoteEntry>? historyAfter = null;
                bool needHistory = HistoryChanged is not null;

                lock (_lock)
                {
                    var combined = GitHubNotesSyncService.MergeNotes(_store.Notes, merged);
                    var normalizedWrapper = new LocalNotesStore { Notes = combined };
                    NotesStorePersistence.NormalizeStoreNotes(normalizedWrapper);
                    _store.Notes = combined;
                    _index.Rebuild(_store.Notes);
                    activeAfter = NotesHistoryIndex.CloneNote(EnsureActiveNoteLocked());
                    MarkDirtyLocked();
                    if (needHistory)
                        historyAfter = _index.CreateHistorySnapshotCopy();
                }

                TrySaveStoreOutsideLock(out _);

                _config.Update(cfg =>
                {
                    cfg.NotesSync.LastSyncUtc = result.TimestampUtc;
                    cfg.NotesSync.LastSyncRoute = result.RouteDisplayName;
                    cfg.NotesSync.LastSyncLatencyMs = result.LatencyMs;
                    cfg.NotesSync.LastSyncMessage = result.Message;
                });

                DispatchUi(() =>
                {
                    ActiveNoteChanged?.Invoke(activeAfter);
                    NoteContentChanged?.Invoke(new NoteContentChangedEventArgs(activeAfter, "cloud-sync"));
                    if (historyAfter is not null)
                        HistoryChanged?.Invoke(historyAfter);
                });
            }
            else
            {
                _config.Update(cfg =>
                {
                    cfg.NotesSync.LastSyncMessage = result.Message;
                    if (!string.IsNullOrEmpty(result.RouteDisplayName))
                        cfg.NotesSync.LastSyncRoute = result.RouteDisplayName;
                    if (result.LatencyMs > 0)
                        cfg.NotesSync.LastSyncLatencyMs = result.LatencyMs;
                });
            }

            PublishSyncState(BuildSyncState(
                isSyncing: false,
                lastSucceeded: result.Succeeded,
                overrideMessage: result.Message,
                routeId: result.RouteId,
                routeName: result.RouteDisplayName,
                latencyMs: result.LatencyMs));

            return result;
        }
        catch (OperationCanceledException)
        {
            return new NotesSyncResult { Succeeded = false, Message = "同步已取消" };
        }
        finally
        {
            try { _syncGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private Task<T> TrackAsyncOp<T>(Func<Task<T>> op)
    {
        lock (_syncTrackLock)
        {
            if (Volatile.Read(ref _disposedFlag) != 0)
            {
                return Task.FromCanceled<T>(new CancellationToken(true));
            }
        }
        Task<T> task = op();
        lock (_syncTrackLock)
        {
            if (Volatile.Read(ref _disposedFlag) == 0 && !task.IsCompleted)
            {
                _activeAsyncOps.Add(task);
            }
        }
        _ = task.ContinueWith(t =>
        {
            lock (_syncTrackLock)
            {
                _activeAsyncOps.Remove(t);
            }
        }, TaskScheduler.Default);
        return task;
    }

    public void OpenCreateRepoPage() => OpenUrl(CreateRepoUrl);

    public void OpenCreateTokenPage() => OpenUrl(CreateTokenUrl);

    private void OnConfigChanged(TaoViewConfig cfg)
    {
        if (Volatile.Read(ref _disposedFlag) != 0) return;
        PublishSyncState(BuildSyncState(isSyncing: _syncState.IsSyncing, lastSucceeded: _syncState.LastSucceeded));
    }

    private void ScheduleAutoSyncIfEnabled()
    {
        if (Volatile.Read(ref _disposedFlag) != 0) return;
        var s = _config.Current.NotesSync;
        if (s.Enabled && s.AutoSyncOnEdit && HasTokenConfigured && GitHubNotesSyncService.TryParseRepo(s.Repository, out _, out _))
        {
            try { _syncDebounceTimer.Change(4500, Timeout.Infinite); } catch { }
        }
    }

    private async Task TriggerBackgroundSyncAsync()
    {
        if (Volatile.Read(ref _disposedFlag) != 0) return;
        var s = _config.Current.NotesSync;
        if (!s.Enabled || !HasTokenConfigured || !GitHubNotesSyncService.TryParseRepo(s.Repository, out _, out _))
            return;

        try
        {
            await SyncNowAsync(_disposeCts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private string DecryptToken() =>
        DpapiHelper.UnprotectFromBase64(_config.Current.NotesSync.EncryptedTokenBase64);

    private NotesSyncState BuildSyncState(
        bool isSyncing,
        bool lastSucceeded,
        string? overrideMessage = null,
        string? routeId = null,
        string? routeName = null,
        int? latencyMs = null)
    {
        var s = _config.Current.NotesSync;
        return new NotesSyncState
        {
            IsSyncing = isSyncing,
            IsEnabled = s.Enabled,
            HasTokenConfigured = HasTokenConfigured,
            ActiveRouteId = routeId ?? s.PreferredRoute,
            ActiveRouteName = !string.IsNullOrEmpty(routeName)
                ? routeName
                : (string.IsNullOrEmpty(s.LastSyncRoute)
                    ? GitHubNotesSyncService.GetRouteDisplayName(s.PreferredRoute)
                    : s.LastSyncRoute),
            LastLatencyMs = latencyMs ?? s.LastSyncLatencyMs,
            LastSyncUtc = s.LastSyncUtc,
            StatusMessage = overrideMessage ?? (string.IsNullOrEmpty(s.LastSyncMessage)
                ? (s.Enabled ? "已开启 GitHub 同步" : "本地保存（未开启云同步）")
                : s.LastSyncMessage),
            LastSucceeded = lastSucceeded,
            LastProbes = _lastProbes
        };
    }

    private void PublishSyncState(NotesSyncState state)
    {
        _syncState = state;
        DispatchUi(() => SyncStateChanged?.Invoke(state));
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }
}
