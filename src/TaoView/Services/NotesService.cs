using System.IO;
using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Multi-note local store (%LOCALAPPDATA%\TaoView\notes.json) with lossless migration from legacy quick-notes.txt,
/// corruption recovery mode, revision-checked multi-editor saves, DPAPI PAT management, and GitHub private sync.
/// </summary>
public sealed partial class NotesService : INotesService, IDisposable
{
    public const string CreateRepoUrl = "https://github.com/new";
    public const string CreateTokenUrl = "https://github.com/settings/personal-access-tokens/new";

    private const int MaxVersionsPerNote = 30;

    private readonly IConfigService _config;
    private readonly GitHubNotesSyncService _syncEngine;
    private readonly NotesStorePersistence _persistence;
    private readonly NotesHistoryIndex _index = new();
    private readonly object _lock = new();
    private readonly object _persistGate = new();
    private readonly object _syncTrackLock = new();
    private readonly List<Task> _activeAsyncOps = new();
    private readonly System.Threading.Timer _saveDebounceTimer;
    private readonly System.Threading.Timer _syncDebounceTimer;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private LocalNotesStore _store;
    private NotesSyncState _syncState;
    private NotesStorageStatus _storageStatus;
    private IReadOnlyList<GitHubRouteProbeResult> _lastProbes = Array.Empty<GitHubRouteProbeResult>();
    private bool _isInRecoveryMode;
    private string? _recoveryWarning;
    private string? _lastSaveError;
    private bool _hasPendingDiskSave;
    private long _storeRevision;
    private long _persistedRevision;
    private int _disposedFlag;

    public QuickNoteEntry ActiveNote => GetActiveNote();
    public IReadOnlyList<QuickNoteEntry> HistoryNotes => GetHistoryNotes();
    public NotesSyncState SyncState => _syncState;
    public NotesStorageStatus StorageStatus => _storageStatus;
    public bool HasTokenConfigured => !string.IsNullOrWhiteSpace(_config.Current.NotesSync.EncryptedTokenBase64);

    public event Action<QuickNoteEntry>? ActiveNoteChanged;
    public event Action<NoteContentChangedEventArgs>? NoteContentChanged;
    public event Action<IReadOnlyList<QuickNoteEntry>>? HistoryChanged;
    public event Action<NotesSyncState>? SyncStateChanged;
    public event Action<NotesStorageStatus>? StorageStatusChanged;

    public NotesService(IConfigService config, GitHubNotesSyncService syncEngine)
    {
        _config = config;
        _syncEngine = syncEngine;
        _persistence = new NotesStorePersistence(config.DataDirectory);

        _store = _persistence.LoadOrMigrateStore(_config.LoadQuickNotes, out _isInRecoveryMode, out _recoveryWarning);
        _index.Rebuild(_store.Notes);

        _storageStatus = new NotesStorageStatus(_isInRecoveryMode, _recoveryWarning, _lastSaveError);
        _syncState = BuildSyncState(isSyncing: false, lastSucceeded: true);

        _saveDebounceTimer = new System.Threading.Timer(_ => FlushLocalStore(), null, Timeout.Infinite, Timeout.Infinite);
        _syncDebounceTimer = new System.Threading.Timer(_ => _ = TriggerBackgroundSyncAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _config.ConfigChanged += OnConfigChanged;
    }

    public QuickNoteEntry GetActiveNote()
    {
        lock (_lock) return NotesHistoryIndex.CloneNote(EnsureActiveNoteLocked());
    }

    public IReadOnlyList<QuickNoteEntry> GetHistoryNotes()
    {
        lock (_lock) return _index.CreateHistorySnapshotCopy();
    }

    public QuickNoteEntry CreateNewNote()
    {
        QuickNoteEntry created;
        IReadOnlyList<QuickNoteEntry>? history = null;
        bool needHistory = HistoryChanged is not null;

        lock (_lock)
        {
            if (_index.TryGetActive(_store.ActiveNoteId, out var current) && string.IsNullOrWhiteSpace(current.Content))
            {
                current.UpdatedAtUtc = DateTime.UtcNow;
                _index.OnNoteUpdated(current);
                MarkDirtyLocked();
                created = NotesHistoryIndex.CloneNote(current);
            }
            else
            {
                var fresh = CreateFreshEmptyNote();
                _store.Notes.Insert(0, fresh);
                _store.ActiveNoteId = fresh.Id;
                _index.OnNoteAdded(fresh);
                MarkDirtyLocked();
                created = NotesHistoryIndex.CloneNote(fresh);
            }
            if (needHistory) history = _index.CreateHistorySnapshotCopy();
        }

        TrySaveStoreOutsideLock(out _);
        DispatchActiveAndHistory(created, history);
        return created;
    }

    public QuickNoteEntry? SelectNote(string noteId)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return null;

        QuickNoteEntry selected;
        IReadOnlyList<QuickNoteEntry>? history = null;
        bool needHistory = HistoryChanged is not null;

        lock (_lock)
        {
            if (!_index.TryGetActive(noteId, out var found)) return null;
            _store.ActiveNoteId = found.Id;
            MarkDirtyLocked();
            selected = NotesHistoryIndex.CloneNote(found);
            if (needHistory) history = _index.CreateHistorySnapshotCopy();
        }

        TrySaveStoreOutsideLock(out _);
        DispatchActiveAndHistory(selected, history);
        return selected;
    }

    public void UpdateActiveNoteContent(string content)
    {
        string activeId;
        long activeRev;
        lock (_lock)
        {
            var active = EnsureActiveNoteLocked();
            activeId = active.Id;
            activeRev = active.Revision;
        }
        SaveNoteContent(activeId, content, activeRev, sourceEditorId: null, flushImmediately: false);
    }

    public NoteUpdateResult SaveNoteContent(
        string noteId, string content, long expectedRevision,
        string? sourceEditorId = null, bool flushImmediately = false)
    {
        if (string.IsNullOrWhiteSpace(noteId))
            return new NoteUpdateResult(NoteSaveOutcome.NoteNotFound, null, ErrorMessage: "便签 ID 为空");

        string normalized = content ?? string.Empty;
        QuickNoteEntry? updatedSnap = null;
        QuickNoteEntry? conflictCopySnap = null;
        IReadOnlyList<QuickNoteEntry>? history = null;
        bool needHistory = HistoryChanged is not null;
        bool shouldFlushNow = false;
        bool isNoChange = false;
        bool isConflict = false;

        lock (_lock)
        {
            if (!_index.TryGetActive(noteId, out var note))
                return new NoteUpdateResult(NoteSaveOutcome.NoteNotFound, null, ErrorMessage: "未找到目标便签");

            if (note.Revision <= 0) note.Revision = 1;

            if (string.Equals(note.Content, normalized, StringComparison.Ordinal))
            {
                isNoChange = true;
                shouldFlushNow = flushImmediately && _hasPendingDiskSave;
                updatedSnap = NotesHistoryIndex.CloneNote(note);
            }
            else if (expectedRevision > 0 && note.Revision != expectedRevision)
            {
                var now = DateTime.UtcNow;
                var conflictEntry = new QuickNoteEntry
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Title = $"{DeriveTitle(normalized)}（冲突副本）",
                    Content = normalized,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    IsDeleted = false,
                    Revision = 1
                };
                _store.Notes.Insert(0, conflictEntry);
                _index.OnNoteAdded(conflictEntry);
                MarkDirtyLocked();
                isConflict = true;
                shouldFlushNow = true;
                updatedSnap = NotesHistoryIndex.CloneNote(note);
                conflictCopySnap = NotesHistoryIndex.CloneNote(conflictEntry);
                if (needHistory) history = _index.CreateHistorySnapshotCopy();
            }
            else
            {
                note.Content = normalized;
                note.Title = DeriveTitle(normalized);
                note.UpdatedAtUtc = DateTime.UtcNow;
                note.IsDeleted = false;
                note.Revision++;
                _index.OnNoteUpdated(note);
                MarkDirtyLocked();

                if (flushImmediately)
                {
                    SetSaveDebounceTimerSafe(Timeout.Infinite);
                    shouldFlushNow = true;
                }
                else
                {
                    SetSaveDebounceTimerSafe(350);
                }

                updatedSnap = NotesHistoryIndex.CloneNote(note);
                if (needHistory) history = _index.CreateHistorySnapshotCopy();
            }
        }

        string? saveError = null;
        if (isNoChange)
        {
            if (shouldFlushNow && !TrySaveStoreOutsideLock(out saveError))
                return new NoteUpdateResult(NoteSaveOutcome.StorageError, updatedSnap, ErrorMessage: saveError);
            return new NoteUpdateResult(NoteSaveOutcome.NoChange, updatedSnap);
        }

        NoteSaveOutcome outcome = shouldFlushNow
            ? (TrySaveStoreOutsideLock(out saveError)
                ? (isConflict ? NoteSaveOutcome.ConflictCreatedCopy : NoteSaveOutcome.Saved)
                : NoteSaveOutcome.StorageError)
            : NoteSaveOutcome.Saved;

        if (outcome is NoteSaveOutcome.Saved or NoteSaveOutcome.ConflictCreatedCopy)
            ScheduleAutoSyncIfEnabled();

        DispatchUi(() =>
        {
            if (updatedSnap is not null)
                NoteContentChanged?.Invoke(new NoteContentChangedEventArgs(updatedSnap, sourceEditorId));
            if (history is not null)
                HistoryChanged?.Invoke(history);
        });

        return new NoteUpdateResult(outcome, updatedSnap, conflictCopySnap, saveError);
    }

    public bool FlushPendingSaveNow()
    {
        SetSaveDebounceTimerSafe(Timeout.Infinite);
        bool pending;
        lock (_lock) pending = _hasPendingDiskSave;
        return !pending || TrySaveStoreOutsideLock(out _);
    }

    public bool TryRestoreFromBackup()
    {
        if (!_persistence.BackupFileExists) return false;
        lock (_persistGate)
        {
            try
            {
                if (!_persistence.TryLoadBackupStore(out var loaded)) return false;
                _persistence.ArchiveCorruptStoreFile();
                if (!_persistence.TryWritePrimaryStoreRaw(loaded, out var err))
                    throw new IOException(err ?? "Failed to restore backup store.");
                _persistence.DeleteRecoveryDraftSafe();

                return CompleteRecoveryTransition(loaded, capturedRev: null);
            }
            catch (Exception ex)
            {
                PublishRecoveryError(ex.Message);
                return false;
            }
        }
    }

    public bool ResetCorruptedStoreForFreshStart()
    {
        lock (_persistGate)
        {
            try
            {
                ImmutableNotesStore snapshot;
                long capturedRev;
                lock (_lock)
                {
                    EnsureActiveNoteLocked();
                    capturedRev = ++_storeRevision;
                    snapshot = _index.CaptureImmutableStore(_store.Version, _store.ActiveNoteId, _store.Notes);
                }

                _persistence.ArchiveCorruptStoreFile();
                if (!_persistence.TryWritePrimaryStoreRaw(snapshot, out var err))
                    throw new IOException(err ?? "Failed to reset notes store.");
                _persistence.DeleteRecoveryDraftSafe();

                return CompleteRecoveryTransition(replacementStore: null, capturedRev);
            }
            catch (Exception ex)
            {
                PublishRecoveryError(ex.Message);
                return false;
            }
        }
    }

    public bool DeleteNote(string noteId)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return false;

        QuickNoteEntry nextActive;
        IReadOnlyList<QuickNoteEntry>? history = null;
        bool needHistory = HistoryChanged is not null;

        lock (_lock)
        {
            if (!_index.TryGetActive(noteId, out var target)) return false;

            target.IsDeleted = true;
            target.UpdatedAtUtc = DateTime.UtcNow;
            _index.OnNoteDeleted(target);

            if (_store.ActiveNoteId.Equals(target.Id, StringComparison.OrdinalIgnoreCase))
            {
                var replacement = _index.GetMostRecentActive();
                if (replacement is null)
                {
                    replacement = CreateFreshEmptyNote();
                    _store.Notes.Insert(0, replacement);
                    _index.OnNoteAdded(replacement);
                }
                _store.ActiveNoteId = replacement.Id;
            }

            MarkDirtyLocked();
            nextActive = NotesHistoryIndex.CloneNote(EnsureActiveNoteLocked());
            if (needHistory) history = _index.CreateHistorySnapshotCopy();
        }

        TrySaveStoreOutsideLock(out _);
        ScheduleAutoSyncIfEnabled();
        DispatchActiveAndHistory(nextActive, history);
        return true;
    }

    public IReadOnlyList<QuickNoteVersion> GetNoteVersions(string noteId)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return Array.Empty<QuickNoteVersion>();
        lock (_lock)
        {
            return _index.TryGetActive(noteId, out var note)
                ? NotesHistoryIndex.CreateVersionsDescendingCopy(note)
                : Array.Empty<QuickNoteVersion>();
        }
    }

    public QuickNoteEntry? ApplyVersionedUpdate(string noteId, string newContent, string source, string summary)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return null;
        string normalized = newContent ?? string.Empty;
        string cleanSource = string.IsNullOrWhiteSpace(source) ? "ai-apply" : source.Trim();
        string cleanSummary = string.IsNullOrWhiteSpace(summary) ? "版本化修改" : summary.Trim();

        QuickNoteEntry updated;
        IReadOnlyList<QuickNoteEntry>? history = null;
        bool needHistory = HistoryChanged is not null;
        bool isActive;

        lock (_lock)
        {
            if (!_index.TryGetActive(noteId, out var note)) return null;
            note.Versions ??= new List<QuickNoteVersion>();
            var now = DateTime.UtcNow;

            NotesStorePersistence.EnsureBaselineSnapshot(
                note, now, cleanSource == "rollback" ? "回滚前自动快照" : "修改前自动基线");

            int nextVer = Math.Max(note.CurrentVersionNumber, NotesStorePersistence.GetMaxVersionNumber(note.Versions)) + 1;
            note.Content = normalized;
            note.Title = DeriveTitle(normalized);
            note.UpdatedAtUtc = now;
            note.IsDeleted = false;
            note.CurrentVersionNumber = nextVer;
            note.Revision++;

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

            NotesStorePersistence.TrimVersions(note, MaxVersionsPerNote);
            _index.OnNoteUpdated(note);
            MarkDirtyLocked();

            updated = NotesHistoryIndex.CloneNote(note);
            if (needHistory) history = _index.CreateHistorySnapshotCopy();
            isActive = _store.ActiveNoteId.Equals(note.Id, StringComparison.OrdinalIgnoreCase);
        }

        TrySaveStoreOutsideLock(out _);
        ScheduleAutoSyncIfEnabled();

        DispatchUi(() =>
        {
            NoteContentChanged?.Invoke(new NoteContentChangedEventArgs(updated, "versioned-apply"));
            if (isActive) ActiveNoteChanged?.Invoke(updated);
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
            if (!_index.TryGetActive(noteId, out var note)) return null;
            var ver = NotesStorePersistence.FindVersionById(note, versionId);
            if (ver is null) return null;
            targetContent = ver.Content ?? string.Empty;
            targetVersionNum = ver.VersionNumber;
        }

        return ApplyVersionedUpdate(noteId, targetContent, "rollback", $"回滚至 v{targetVersionNum}");
    }

    public QuickNoteEntry? SaveManualCheckpoint(string noteId, string? summary = null)
    {
        if (string.IsNullOrWhiteSpace(noteId)) return null;
        string cleanSummary = string.IsNullOrWhiteSpace(summary) ? "手动保存快照" : summary.Trim();

        QuickNoteEntry updated;
        IReadOnlyList<QuickNoteEntry>? history = null;
        bool needHistory = HistoryChanged is not null;
        bool isActive;

        lock (_lock)
        {
            if (!_index.TryGetActive(noteId, out var note)) return null;
            note.Versions ??= new List<QuickNoteVersion>();
            var now = DateTime.UtcNow;
            int nextVer = Math.Max(note.CurrentVersionNumber, NotesStorePersistence.GetMaxVersionNumber(note.Versions)) + 1;
            if (note.Versions.Count == 0 && note.CurrentVersionNumber <= 1) nextVer = 1;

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

            NotesStorePersistence.TrimVersions(note, MaxVersionsPerNote);
            _index.OnNoteUpdated(note);
            MarkDirtyLocked();

            updated = NotesHistoryIndex.CloneNote(note);
            if (needHistory) history = _index.CreateHistorySnapshotCopy();
            isActive = _store.ActiveNoteId.Equals(note.Id, StringComparison.OrdinalIgnoreCase);
        }

        TrySaveStoreOutsideLock(out _);
        DispatchUi(() =>
        {
            if (isActive) ActiveNoteChanged?.Invoke(updated);
            if (history is not null) HistoryChanged?.Invoke(history);
        });
        return updated;
    }

    private bool CompleteRecoveryTransition(LocalNotesStore? replacementStore, long? capturedRev)
    {
        QuickNoteEntry activeSnap;
        IReadOnlyList<QuickNoteEntry>? historySnap = null;
        NotesStorageStatus statusSnap;
        bool needHistory = HistoryChanged is not null;

        lock (_lock)
        {
            if (replacementStore is not null)
            {
                _store = replacementStore;
                _index.Rebuild(_store.Notes);
                _hasPendingDiskSave = false;
                _persistedRevision = ++_storeRevision;
            }
            else if (capturedRev.HasValue)
            {
                _persistedRevision = Math.Max(_persistedRevision, capturedRev.Value);
                if (_storeRevision == capturedRev.Value) _hasPendingDiskSave = false;
            }

            _isInRecoveryMode = false;
            _recoveryWarning = null;
            _lastSaveError = null;
            activeSnap = NotesHistoryIndex.CloneNote(EnsureActiveNoteLocked());
            if (needHistory) historySnap = _index.CreateHistorySnapshotCopy();
            statusSnap = BuildStorageStatusLocked();
        }

        PublishStorageStatus(statusSnap);
        DispatchActiveAndHistory(activeSnap, historySnap);
        return true;
    }

    private void PublishRecoveryError(string message)
    {
        NotesStorageStatus statusSnap;
        lock (_lock)
        {
            _lastSaveError = message;
            statusSnap = BuildStorageStatusLocked();
        }
        PublishStorageStatus(statusSnap);
    }

    private void FlushLocalStore()
    {
        bool shouldWrite;
        lock (_lock) shouldWrite = _hasPendingDiskSave || !_persistence.StoreFileExists;
        if (shouldWrite) TrySaveStoreOutsideLock(out _);
    }

    private bool TrySaveStoreOutsideLock(out string? error)
    {
        lock (_persistGate)
        {
            ImmutableNotesStore snapshot;
            long capturedRev;
            bool recoveryMode;

            lock (_lock)
            {
                if (!_hasPendingDiskSave && _persistedRevision >= _storeRevision && _persistence.StoreFileExists)
                {
                    error = null;
                    return true;
                }
                capturedRev = _storeRevision;
                recoveryMode = _isInRecoveryMode;
                snapshot = _index.CaptureImmutableStore(_store.Version, _store.ActiveNoteId, _store.Notes);
            }

            bool ok = _persistence.TrySaveSnapshot(snapshot, recoveryMode, out error);

            NotesStorageStatus statusSnap;
            lock (_lock)
            {
                if (ok)
                {
                    _persistedRevision = Math.Max(_persistedRevision, capturedRev);
                    if (_storeRevision == capturedRev) _hasPendingDiskSave = false;
                    _lastSaveError = null;
                }
                else
                {
                    _hasPendingDiskSave = true;
                    _lastSaveError = error;
                }
                statusSnap = BuildStorageStatusLocked();
            }

            PublishStorageStatus(statusSnap);
            return ok;
        }
    }

    private void MarkDirtyLocked()
    {
        _storeRevision++;
        _hasPendingDiskSave = true;
    }

    private QuickNoteEntry EnsureActiveNoteLocked()
    {
        if (_index.TryGetActive(_store.ActiveNoteId, out var active)) return active;

        var newest = _index.GetMostRecentActive();
        if (newest is not null)
        {
            _store.ActiveNoteId = newest.Id;
            return newest;
        }

        var fresh = CreateFreshEmptyNote();
        _store.Notes.Insert(0, fresh);
        _store.ActiveNoteId = fresh.Id;
        _index.OnNoteAdded(fresh);
        return fresh;
    }

    private static QuickNoteEntry CreateFreshEmptyNote()
    {
        var now = DateTime.UtcNow;
        return new QuickNoteEntry
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Title = "新建便签",
            Content = string.Empty,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            IsDeleted = false,
            Revision = 1
        };
    }

    private void SetSaveDebounceTimerSafe(int dueMs)
    {
        if (Volatile.Read(ref _disposedFlag) != 0) return;
        try { _saveDebounceTimer.Change(dueMs, Timeout.Infinite); } catch { }
    }

    private NotesStorageStatus BuildStorageStatusLocked() =>
        new(_isInRecoveryMode, _recoveryWarning, _lastSaveError);

    private void PublishStorageStatus(NotesStorageStatus snap)
    {
        _storageStatus = snap;
        DispatchUi(() => StorageStatusChanged?.Invoke(snap));
    }

    private void DispatchActiveAndHistory(QuickNoteEntry active, IReadOnlyList<QuickNoteEntry>? history)
    {
        DispatchUi(() =>
        {
            ActiveNoteChanged?.Invoke(active);
            if (history is not null) HistoryChanged?.Invoke(history);
        });
    }

    internal static string DeriveTitle(string? content) => NotesHistoryIndex.DeriveTitle(content);

    private static void DispatchUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) == 1) return;
        _config.ConfigChanged -= OnConfigChanged;
        _saveDebounceTimer.Dispose();
        _syncDebounceTimer.Dispose();
        try { _disposeCts.Cancel(); } catch { }

        Task[] pending;
        lock (_syncTrackLock) pending = _activeAsyncOps.ToArray();
        if (pending.Length > 0)
        {
            try { Task.WhenAll(pending).Wait(TimeSpan.FromSeconds(5)); } catch { }
        }

        FlushLocalStore();
        _syncGate.Dispose();
        _syncEngine.Dispose();
        _disposeCts.Dispose();
    }
}
