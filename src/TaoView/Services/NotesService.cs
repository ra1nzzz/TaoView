using System.Diagnostics;
using System.IO;
using System.Text.Json;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

/// <summary>
/// Multi-note local store (%LOCALAPPDATA%\TaoView\notes.json) with automatic lossless migration from legacy quick-notes.txt,
/// DPAPI-encrypted PAT management, debounced local saves, and multi-route GitHub private repository sync.
/// </summary>
public sealed class NotesService : INotesService, IDisposable
{
    public const string CreateRepoUrl = "https://github.com/new";
    public const string CreateTokenUrl = "https://github.com/settings/personal-access-tokens/new";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private sealed class LocalNotesStore
    {
        public int Version { get; set; } = 1;
        public string ActiveNoteId { get; set; } = string.Empty;
        public List<QuickNoteEntry> Notes { get; set; } = new();
    }

    private readonly IConfigService _config;
    private readonly GitHubNotesSyncService _syncEngine;
    private readonly string _notesStorePath;
    private readonly object _lock = new();
    private readonly System.Threading.Timer _saveDebounceTimer;
    private readonly System.Threading.Timer _syncDebounceTimer;
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    private LocalNotesStore _store;
    private NotesSyncState _syncState;
    private IReadOnlyList<GitHubRouteProbeResult> _lastProbes = Array.Empty<GitHubRouteProbeResult>();
    private bool _disposed;

    public QuickNoteEntry ActiveNote => GetActiveNote();
    public IReadOnlyList<QuickNoteEntry> HistoryNotes => GetHistoryNotes();
    public NotesSyncState SyncState => _syncState;
    public bool HasTokenConfigured => !string.IsNullOrWhiteSpace(_config.Current.NotesSync.EncryptedTokenBase64);

    public event Action<QuickNoteEntry>? ActiveNoteChanged;
    public event Action<IReadOnlyList<QuickNoteEntry>>? HistoryChanged;
    public event Action<NotesSyncState>? SyncStateChanged;

    public NotesService(IConfigService config, GitHubNotesSyncService syncEngine)
    {
        _config = config;
        _syncEngine = syncEngine;
        _notesStorePath = Path.Combine(config.DataDirectory, "notes.json");

        _store = LoadOrMigrateStore();
        _syncState = BuildSyncState(isSyncing: false, lastSucceeded: true);

        _saveDebounceTimer = new System.Threading.Timer(_ => FlushLocalStore(), null, Timeout.Infinite, Timeout.Infinite);
        _syncDebounceTimer = new System.Threading.Timer(_ => _ = TriggerBackgroundSyncAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _config.ConfigChanged += OnConfigChanged;
    }

    public QuickNoteEntry GetActiveNote()
    {
        lock (_lock)
        {
            return CloneNote(EnsureActiveNoteLocked());
        }
    }

    public IReadOnlyList<QuickNoteEntry> GetHistoryNotes()
    {
        lock (_lock)
        {
            return _store.Notes
                .Where(n => !n.IsDeleted)
                .OrderByDescending(n => n.UpdatedAtUtc)
                .Select(CloneNote)
                .ToList();
        }
    }

    public QuickNoteEntry CreateNewNote()
    {
        QuickNoteEntry created;
        IReadOnlyList<QuickNoteEntry> history;

        lock (_lock)
        {
            // Reuse active note if it is already completely empty to avoid cluttering history with empty drafts
            var current = _store.Notes.FirstOrDefault(n => !n.IsDeleted && n.Id == _store.ActiveNoteId);
            if (current is not null && string.IsNullOrWhiteSpace(current.Content))
            {
                current.UpdatedAtUtc = DateTime.UtcNow;
                SaveStoreInternal(_store);
                created = CloneNote(current);
                history = GetHistoryLocked();
            }
            else
            {
                var now = DateTime.UtcNow;
                var fresh = new QuickNoteEntry
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Title = "新建便签",
                    Content = string.Empty,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    IsDeleted = false
                };
                _store.Notes.Insert(0, fresh);
                _store.ActiveNoteId = fresh.Id;
                SaveStoreInternal(_store);
                created = CloneNote(fresh);
                history = GetHistoryLocked();
            }
        }

        DispatchUi(() =>
        {
            ActiveNoteChanged?.Invoke(created);
            HistoryChanged?.Invoke(history);
        });
        return created;
    }

    public QuickNoteEntry? SelectNote(string noteId)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return null;

        QuickNoteEntry? selected = null;
        IReadOnlyList<QuickNoteEntry>? history = null;
        lock (_lock)
        {
            var found = _store.Notes.FirstOrDefault(n => !n.IsDeleted && n.Id.Equals(noteId, StringComparison.OrdinalIgnoreCase));
            if (found is null) return null;

            _store.ActiveNoteId = found.Id;
            SaveStoreInternal(_store);
            selected = CloneNote(found);
            history = GetHistoryLocked();
        }

        DispatchUi(() =>
        {
            ActiveNoteChanged?.Invoke(selected);
            HistoryChanged?.Invoke(history);
        });
        return selected;
    }

    public void UpdateActiveNoteContent(string content)
    {
        string normalized = content ?? string.Empty;
        IReadOnlyList<QuickNoteEntry> history;

        lock (_lock)
        {
            var active = EnsureActiveNoteLocked();
            if (active.Content == normalized) return;

            active.Content = normalized;
            active.Title = DeriveTitle(normalized);
            active.UpdatedAtUtc = DateTime.UtcNow;
            active.IsDeleted = false;
            history = GetHistoryLocked();
        }

        // Debounce disk write (350ms) and optional GitHub cloud sync (4.5s)
        _saveDebounceTimer.Change(350, Timeout.Infinite);
        ScheduleAutoSyncIfEnabled();

        DispatchUi(() => HistoryChanged?.Invoke(history));
    }

    public bool DeleteNote(string noteId)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return false;

        QuickNoteEntry nextActive;
        IReadOnlyList<QuickNoteEntry> history;

        lock (_lock)
        {
            var target = _store.Notes.FirstOrDefault(n => !n.IsDeleted && n.Id.Equals(noteId, StringComparison.OrdinalIgnoreCase));
            if (target is null) return false;

            target.IsDeleted = true;
            target.UpdatedAtUtc = DateTime.UtcNow;

            if (_store.ActiveNoteId.Equals(target.Id, StringComparison.OrdinalIgnoreCase))
            {
                var replacement = _store.Notes
                    .Where(n => !n.IsDeleted)
                    .OrderByDescending(n => n.UpdatedAtUtc)
                    .FirstOrDefault();

                if (replacement is null)
                {
                    var now = DateTime.UtcNow;
                    replacement = new QuickNoteEntry
                    {
                        Id = Guid.NewGuid().ToString("N")[..12],
                        Title = "新建便签",
                        Content = string.Empty,
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now
                    };
                    _store.Notes.Insert(0, replacement);
                }

                _store.ActiveNoteId = replacement.Id;
            }

            SaveStoreInternal(_store);
            nextActive = CloneNote(EnsureActiveNoteLocked());
            history = GetHistoryLocked();
        }

        ScheduleAutoSyncIfEnabled();

        DispatchUi(() =>
        {
            ActiveNoteChanged?.Invoke(nextActive);
            HistoryChanged?.Invoke(history);
        });
        return true;
    }

    private const int MaxVersionsPerNote = 30;

    public IReadOnlyList<QuickNoteVersion> GetNoteVersions(string noteId)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return Array.Empty<QuickNoteVersion>();
        lock (_lock)
        {
            var note = _store.Notes.FirstOrDefault(n => !n.IsDeleted && n.Id.Equals(noteId, StringComparison.OrdinalIgnoreCase));
            if (note is null || note.Versions is null || note.Versions.Count == 0)
                return Array.Empty<QuickNoteVersion>();

            return note.Versions
                .OrderByDescending(v => v.VersionNumber)
                .Select(CloneVersion)
                .ToList();
        }
    }

    public QuickNoteEntry? ApplyVersionedUpdate(string noteId, string newContent, string source, string summary)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return null;
        string normalized = newContent ?? string.Empty;
        string cleanSource = string.IsNullOrWhiteSpace(source) ? "ai-apply" : source.Trim();
        string cleanSummary = string.IsNullOrWhiteSpace(summary) ? "版本化修改" : summary.Trim();

        QuickNoteEntry? updated = null;
        IReadOnlyList<QuickNoteEntry>? history = null;
        bool isActive = false;

        lock (_lock)
        {
            var note = _store.Notes.FirstOrDefault(n => !n.IsDeleted && n.Id.Equals(noteId, StringComparison.OrdinalIgnoreCase));
            if (note is null) return null;

            note.Versions ??= new List<QuickNoteVersion>();
            var now = DateTime.UtcNow;

            // 1. Always preserve pre-modification baseline snapshot if latest saved version differs from current content!
            EnsureBaselineSnapshotLocked(note, now, baselineLabel: cleanSource == "rollback" ? "回滚前自动快照" : "修改前自动基线");

            // 2. Advance version number and record new version snapshot
            int nextVer = Math.Max(note.CurrentVersionNumber, note.Versions.Count > 0 ? note.Versions.Max(v => v.VersionNumber) : 0) + 1;
            note.Content = normalized;
            note.Title = DeriveTitle(normalized);
            note.UpdatedAtUtc = now;
            note.IsDeleted = false;
            note.CurrentVersionNumber = nextVer;

            note.Versions.Add(new QuickNoteVersion
            {
                VersionId = Guid.NewGuid().ToString("N")[..10],
                VersionNumber = nextVer,
                Title = note.Title,
                Content = normalized,
                CreatedAtUtc = now,
                Source = cleanSource,
                Summary = cleanSummary
            });

            TrimVersionsLocked(note);
            SaveStoreInternal(_store);

            updated = CloneNote(note);
            history = GetHistoryLocked();
            isActive = _store.ActiveNoteId.Equals(note.Id, StringComparison.OrdinalIgnoreCase);
        }

        ScheduleAutoSyncIfEnabled();

        DispatchUi(() =>
        {
            if (isActive && updated is not null) ActiveNoteChanged?.Invoke(updated);
            if (history is not null) HistoryChanged?.Invoke(history);
        });
        return updated;
    }

    public QuickNoteEntry? RollbackNoteToVersion(string noteId, string versionId)
    {
        if (string.IsNullOrWhiteSpace(noteId) || string.IsNullOrWhiteSpace(versionId)) return null;

        string targetContent;
        int targetVersionNum;
        lock (_lock)
        {
            var note = _store.Notes.FirstOrDefault(n => !n.IsDeleted && n.Id.Equals(noteId, StringComparison.OrdinalIgnoreCase));
            var ver = note?.Versions?.FirstOrDefault(v => v.VersionId.Equals(versionId, StringComparison.OrdinalIgnoreCase));
            if (note is null || ver is null) return null;
            targetContent = ver.Content ?? string.Empty;
            targetVersionNum = ver.VersionNumber;
        }

        return ApplyVersionedUpdate(noteId, targetContent, "rollback", $"回滚至 v{targetVersionNum}");
    }

    public QuickNoteEntry? SaveManualCheckpoint(string noteId, string? summary = null)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return null;
        string cleanSummary = string.IsNullOrWhiteSpace(summary) ? "手动保存快照" : summary.Trim();

        QuickNoteEntry? updated = null;
        IReadOnlyList<QuickNoteEntry>? history = null;
        bool isActive = false;

        lock (_lock)
        {
            var note = _store.Notes.FirstOrDefault(n => !n.IsDeleted && n.Id.Equals(noteId, StringComparison.OrdinalIgnoreCase));
            if (note is null) return null;

            note.Versions ??= new List<QuickNoteVersion>();
            var now = DateTime.UtcNow;
            int nextVer = Math.Max(note.CurrentVersionNumber, note.Versions.Count > 0 ? note.Versions.Max(v => v.VersionNumber) : 0) + 1;
            if (note.Versions.Count == 0 && note.CurrentVersionNumber <= 1)
                nextVer = 1;

            note.CurrentVersionNumber = nextVer;
            note.Versions.Add(new QuickNoteVersion
            {
                VersionId = Guid.NewGuid().ToString("N")[..10],
                VersionNumber = nextVer,
                Title = note.Title,
                Content = note.Content ?? string.Empty,
                CreatedAtUtc = now,
                Source = "manual",
                Summary = cleanSummary
            });

            TrimVersionsLocked(note);
            SaveStoreInternal(_store);

            updated = CloneNote(note);
            history = GetHistoryLocked();
            isActive = _store.ActiveNoteId.Equals(note.Id, StringComparison.OrdinalIgnoreCase);
        }

        DispatchUi(() =>
        {
            if (isActive && updated is not null) ActiveNoteChanged?.Invoke(updated);
            if (history is not null) HistoryChanged?.Invoke(history);
        });
        return updated;
    }

    private static void EnsureBaselineSnapshotLocked(QuickNoteEntry note, DateTime nowUtc, string baselineLabel)
    {
        var latest = note.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault();
        if (latest is not null && string.Equals(latest.Content, note.Content ?? string.Empty, StringComparison.Ordinal))
            return;

        int baseVer = note.Versions.Count == 0
            ? Math.Max(1, note.CurrentVersionNumber)
            : Math.Max(note.CurrentVersionNumber, note.Versions.Max(v => v.VersionNumber)) + 1;

        note.CurrentVersionNumber = baseVer;
        note.Versions.Add(new QuickNoteVersion
        {
            VersionId = Guid.NewGuid().ToString("N")[..10],
            VersionNumber = baseVer,
            Title = note.Title,
            Content = note.Content ?? string.Empty,
            CreatedAtUtc = nowUtc.AddMilliseconds(-1),
            Source = "auto-before-ai",
            Summary = baselineLabel
        });
    }

    private static void TrimVersionsLocked(QuickNoteEntry note)
    {
        if (note.Versions.Count <= MaxVersionsPerNote) return;
        note.Versions = note.Versions
            .OrderByDescending(v => v.VersionNumber)
            .Take(MaxVersionsPerNote)
            .OrderBy(v => v.VersionNumber)
            .ToList();
    }

    internal Func<string, string> TokenProtector { get; set; } = DpapiHelper.ProtectToBase64;

    public void SaveToken(string? plaintextToken)
    {
        string trimmed = (plaintextToken ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            ClearToken();
            return;
        }

        // GPT R05: Single DPAPI encrypt with strict non-empty guard — NEVER overwrite existing valid ciphertext on failure!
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

    public async Task<IReadOnlyList<GitHubRouteProbeResult>> ProbeRoutesAsync(CancellationToken ct = default)
    {
        var probes = await _syncEngine.ProbeAllRoutesAsync(_config.Current.NotesSync, ct).ConfigureAwait(false);
        _lastProbes = probes;
        PublishSyncState(BuildSyncState(isSyncing: false, lastSucceeded: _syncState.LastSucceeded));
        return probes;
    }

    public async Task<NotesSyncResult> TestConnectionAndProbeAsync(CancellationToken ct = default)
    {
        PublishSyncState(BuildSyncState(isSyncing: true, lastSucceeded: _syncState.LastSucceeded, overrideMessage: "正在并发测速与测试连接…"));
        var (result, probes) = await _syncEngine.TestConnectionAsync(_config.Current.NotesSync, DecryptToken(), ct).ConfigureAwait(false);
        _lastProbes = probes;

        _config.Update(cfg =>
        {
            if (!string.IsNullOrEmpty(result.RouteId))
                cfg.NotesSync.LastSyncRoute = result.RouteDisplayName;
            if (result.LatencyMs > 0)
                cfg.NotesSync.LastSyncLatencyMs = result.LatencyMs;
            cfg.NotesSync.LastSyncMessage = result.Message;
        });

        PublishSyncState(BuildSyncState(isSyncing: false, lastSucceeded: result.Succeeded, overrideMessage: result.Message, routeId: result.RouteId, routeName: result.RouteDisplayName, latencyMs: result.LatencyMs));
        return result;
    }

    public async Task<NotesSyncResult> SyncNowAsync(CancellationToken ct = default)
    {
        FlushLocalStore();

        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = _config.Current.NotesSync;
            string token = DecryptToken();

            PublishSyncState(BuildSyncState(isSyncing: true, lastSucceeded: _syncState.LastSucceeded, overrideMessage: "正在与 GitHub 私有仓库同步…"));

            List<QuickNoteEntry> localSnapshot;
            lock (_lock)
            {
                localSnapshot = _store.Notes.Select(CloneNote).ToList();
            }

            var (result, merged) = await _syncEngine.SyncNotesAsync(settings, token, localSnapshot, ct).ConfigureAwait(false);

            if (result.Succeeded && merged is not null)
            {
                QuickNoteEntry activeAfter;
                IReadOnlyList<QuickNoteEntry> historyAfter;

                lock (_lock)
                {
                    // Re-merge with any local edits made while network I/O was in flight
                    var combined = GitHubNotesSyncService.MergeNotes(_store.Notes, merged);
                    _store.Notes = combined;
                    activeAfter = CloneNote(EnsureActiveNoteLocked());
                    SaveStoreInternal(_store);
                    historyAfter = GetHistoryLocked();
                }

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
        finally
        {
            _syncGate.Release();
        }
    }

    public void OpenCreateRepoPage() => OpenUrl(CreateRepoUrl);

    public void OpenCreateTokenPage() => OpenUrl(CreateTokenUrl);

    private void OnConfigChanged(TaoViewConfig cfg)
    {
        PublishSyncState(BuildSyncState(isSyncing: _syncState.IsSyncing, lastSucceeded: _syncState.LastSucceeded));
    }

    private void ScheduleAutoSyncIfEnabled()
    {
        var s = _config.Current.NotesSync;
        if (s.Enabled && s.AutoSyncOnEdit && HasTokenConfigured && GitHubNotesSyncService.TryParseRepo(s.Repository, out _, out _))
        {
            _syncDebounceTimer.Change(4500, Timeout.Infinite);
        }
    }

    private async Task TriggerBackgroundSyncAsync()
    {
        if (_disposed) return;
        var s = _config.Current.NotesSync;
        if (!s.Enabled || !HasTokenConfigured || !GitHubNotesSyncService.TryParseRepo(s.Repository, out _, out _))
            return;

        try
        {
            await SyncNowAsync().ConfigureAwait(false);
        }
        catch { }
    }

    private void FlushLocalStore()
    {
        lock (_lock)
        {
            SaveStoreInternal(_store);
        }
    }

    private LocalNotesStore LoadOrMigrateStore()
    {
        try
        {
            if (File.Exists(_notesStorePath))
            {
                string json = File.ReadAllText(_notesStorePath);
                var loaded = JsonSerializer.Deserialize<LocalNotesStore>(json, JsonOptions);
                if (loaded is not null)
                {
                    loaded.Notes ??= new List<QuickNoteEntry>();
                    EnsureStoreHasActiveNote(loaded);
                    return loaded;
                }
            }
        }
        catch { }

        // Lossless migration from legacy single-note quick-notes.txt into first historical note!
        var store = new LocalNotesStore();
        string legacyText = _config.LoadQuickNotes();
        var now = DateTime.UtcNow;
        var initial = new QuickNoteEntry
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Title = DeriveTitle(legacyText),
            Content = legacyText,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            IsDeleted = false
        };
        store.Notes.Add(initial);
        store.ActiveNoteId = initial.Id;
        SaveStoreInternal(store);
        return store;
    }

    private QuickNoteEntry EnsureActiveNoteLocked()
    {
        EnsureStoreHasActiveNote(_store);
        return _store.Notes.First(n => !n.IsDeleted && n.Id.Equals(_store.ActiveNoteId, StringComparison.OrdinalIgnoreCase));
    }

    private static void EnsureStoreHasActiveNote(LocalNotesStore store)
    {
        var active = store.Notes.FirstOrDefault(n => !n.IsDeleted && n.Id.Equals(store.ActiveNoteId, StringComparison.OrdinalIgnoreCase));
        if (active is not null) return;

        var newest = store.Notes.Where(n => !n.IsDeleted).OrderByDescending(n => n.UpdatedAtUtc).FirstOrDefault();
        if (newest is not null)
        {
            store.ActiveNoteId = newest.Id;
            return;
        }

        var now = DateTime.UtcNow;
        var fresh = new QuickNoteEntry
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Title = "新建便签",
            Content = string.Empty,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        store.Notes.Insert(0, fresh);
        store.ActiveNoteId = fresh.Id;
    }

    private IReadOnlyList<QuickNoteEntry> GetHistoryLocked() =>
        _store.Notes
            .Where(n => !n.IsDeleted)
            .OrderByDescending(n => n.UpdatedAtUtc)
            .Select(CloneNote)
            .ToList();

    private void SaveStoreInternal(LocalNotesStore store)
    {
        try
        {
            string tmp = _notesStorePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(store, JsonOptions));
            File.Move(tmp, _notesStorePath, overwrite: true);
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
            ActiveRouteName = !string.IsNullOrEmpty(routeName) ? routeName : (string.IsNullOrEmpty(s.LastSyncRoute) ? GitHubNotesSyncService.GetRouteDisplayName(s.PreferredRoute) : s.LastSyncRoute),
            LastLatencyMs = latencyMs ?? s.LastSyncLatencyMs,
            LastSyncUtc = s.LastSyncUtc,
            StatusMessage = overrideMessage ?? (string.IsNullOrEmpty(s.LastSyncMessage) ? (s.Enabled ? "已开启 GitHub 同步" : "本地保存（未开启云同步）") : s.LastSyncMessage),
            LastSucceeded = lastSucceeded,
            LastProbes = _lastProbes
        };
    }

    private void PublishSyncState(NotesSyncState state)
    {
        _syncState = state;
        DispatchUi(() => SyncStateChanged?.Invoke(state));
    }

    private static string DeriveTitle(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "新建便签";
        foreach (string rawLine in content.Replace("\r\n", "\n").Split('\n'))
        {
            string line = rawLine.Trim().TrimStart('#', '-', '*', '•', ' ');
            if (line.Length == 0) continue;
            return line.Length > 28 ? line[..28] + "…" : line;
        }
        return "新建便签";
    }

    private static QuickNoteEntry CloneNote(QuickNoteEntry n) => new()
    {
        Id = n.Id,
        Title = n.Title,
        Content = n.Content,
        CreatedAtUtc = n.CreatedAtUtc,
        UpdatedAtUtc = n.UpdatedAtUtc,
        IsDeleted = n.IsDeleted,
        RemoteSha = n.RemoteSha,
        CurrentVersionNumber = n.CurrentVersionNumber > 0 ? n.CurrentVersionNumber : 1,
        Versions = n.Versions?.Select(CloneVersion).ToList() ?? new List<QuickNoteVersion>()
    };

    private static QuickNoteVersion CloneVersion(QuickNoteVersion v) => new()
    {
        VersionId = v.VersionId,
        VersionNumber = v.VersionNumber,
        Title = v.Title,
        Content = v.Content,
        CreatedAtUtc = v.CreatedAtUtc,
        Source = v.Source,
        Summary = v.Summary
    };

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private static void DispatchUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _config.ConfigChanged -= OnConfigChanged;
        _saveDebounceTimer.Dispose();
        _syncDebounceTimer.Dispose();
        FlushLocalStore();
        _syncGate.Dispose();
        _syncEngine.Dispose();
    }
}
