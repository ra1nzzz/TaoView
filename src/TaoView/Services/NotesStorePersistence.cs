using System.IO;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

internal sealed class LocalNotesStore
{
    public int Version { get; set; } = 1;
    public string ActiveNoteId { get; set; } = string.Empty;
    public List<QuickNoteEntry> Notes { get; set; } = new();
}

/// <summary>
/// Handles local notes persistence, direct UTF-8 atomic writes, backup rotation,
/// corruption archiving, recovery drafts, and legacy quick-notes.txt migration.
/// </summary>
internal sealed class NotesStorePersistence
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonWriterOptions Utf8WriterOptions = new()
    {
        Indented = true
    };

    private readonly string _dataDirectory;
    private readonly string _notesStorePath;
    private readonly string _notesBackupPath;
    private readonly string _notesRecoveryDraftPath;

    public string StorePath => _notesStorePath;
    public string BackupPath => _notesBackupPath;
    public string RecoveryDraftPath => _notesRecoveryDraftPath;

    public NotesStorePersistence(string dataDirectory)
    {
        _dataDirectory = dataDirectory;
        _notesStorePath = Path.Combine(dataDirectory, "notes.json");
        _notesBackupPath = Path.Combine(dataDirectory, "notes.json.bak");
        _notesRecoveryDraftPath = Path.Combine(dataDirectory, "notes.recovery-draft.json");
    }

    public bool StoreFileExists => File.Exists(_notesStorePath);
    public bool BackupFileExists => File.Exists(_notesBackupPath);

    public LocalNotesStore LoadOrMigrateStore(
        Func<string> loadLegacyQuickNotes,
        out bool isInRecoveryMode,
        out string? recoveryWarning)
    {
        isInRecoveryMode = false;
        recoveryWarning = null;

        if (File.Exists(_notesStorePath))
        {
            try
            {
                using var fs = new FileStream(_notesStorePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var loaded = JsonSerializer.Deserialize<LocalNotesStore>(fs, JsonOptions);
                if (loaded is not null)
                {
                    loaded.Notes ??= new List<QuickNoteEntry>();
                    NormalizeStoreNotes(loaded);
                    EnsureStoreHasActiveNote(loaded);
                    return loaded;
                }
                recoveryWarning = "便签主文件反序列化为空，已保留原文件并进入恢复模式。";
            }
            catch (Exception ex)
            {
                recoveryWarning = $"读取便签主文件失败（{ex.Message}），已保留原文件并进入恢复模式。";
            }

            isInRecoveryMode = true;
            if (TryLoadFallbackStore(_notesRecoveryDraftPath, out var draftStore))
                return draftStore;
            if (TryLoadFallbackStore(_notesBackupPath, out var bakStore))
                return bakStore;

            var fallback = new LocalNotesStore();
            EnsureStoreHasActiveNote(fallback);
            return fallback;
        }

        // Lossless migration only when notes.json does not exist yet
        var store = new LocalNotesStore();
        string legacyText = loadLegacyQuickNotes();
        var now = DateTime.UtcNow;
        var initial = new QuickNoteEntry
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Title = NotesHistoryIndex.DeriveTitle(legacyText),
            Content = legacyText,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            IsDeleted = false,
            Revision = 1
        };
        store.Notes.Add(initial);
        store.ActiveNoteId = initial.Id;
        TryWriteLocalStore(_notesStorePath, store, out _);
        return store;
    }

    public bool TryLoadBackupStore(out LocalNotesStore store)
        => TryLoadFallbackStore(_notesBackupPath, out store);

    public bool TrySaveSnapshot(ImmutableNotesStore snapshot, bool isInRecoveryMode, out string? error)
    {
        if (isInRecoveryMode)
        {
            return TryWriteImmutableStore(_notesRecoveryDraftPath, snapshot, out error);
        }

        TryUpdateBackupFile();
        return TryWriteImmutableStore(_notesStorePath, snapshot, out error);
    }

    public bool TryWritePrimaryStoreRaw(LocalNotesStore store, out string? error)
        => TryWriteLocalStore(_notesStorePath, store, out error);

    public bool TryWritePrimaryStoreRaw(ImmutableNotesStore snapshot, out string? error)
        => TryWriteImmutableStore(_notesStorePath, snapshot, out error);

    public void ArchiveCorruptStoreFile()
    {
        if (!File.Exists(_notesStorePath)) return;
        string dir = Path.GetDirectoryName(_notesStorePath) ?? _dataDirectory;
        string archive = Path.Combine(dir, $"notes.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}.json");
        try { File.Copy(_notesStorePath, archive, overwrite: true); } catch { }
    }

    public void DeleteRecoveryDraftSafe() => TryDeleteFileSafe(_notesRecoveryDraftPath);

    public static void NormalizeStoreNotes(LocalNotesStore store)
    {
        var notes = store.Notes;
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (n.Revision <= 0) n.Revision = 1;
            if (n.CurrentVersionNumber <= 0) n.CurrentVersionNumber = 1;
        }
    }

    public static void EnsureStoreHasActiveNote(LocalNotesStore store)
    {
        var notes = store.Notes;
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (!n.IsDeleted && n.Id.Equals(store.ActiveNoteId, StringComparison.OrdinalIgnoreCase))
                return;
        }

        QuickNoteEntry? newest = null;
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (n.IsDeleted) continue;
            if (newest is null || n.UpdatedAtUtc > newest.UpdatedAtUtc)
                newest = n;
        }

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
            UpdatedAtUtc = now,
            Revision = 1
        };
        store.Notes.Insert(0, fresh);
        store.ActiveNoteId = fresh.Id;
    }

    private void TryUpdateBackupFile()
    {
        try
        {
            if (File.Exists(_notesStorePath) && new FileInfo(_notesStorePath).Length > 0)
            {
                string bakTmp = _notesBackupPath + ".tmp";
                File.Copy(_notesStorePath, bakTmp, overwrite: true);
                File.Move(bakTmp, _notesBackupPath, overwrite: true);
            }
        }
        catch { }
    }

    private static bool TryLoadFallbackStore(string path, out LocalNotesStore store)
    {
        store = new LocalNotesStore();
        if (!File.Exists(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var loaded = JsonSerializer.Deserialize<LocalNotesStore>(fs, JsonOptions);
            if (loaded is null) return false;
            loaded.Notes ??= new List<QuickNoteEntry>();
            NormalizeStoreNotes(loaded);
            EnsureStoreHasActiveNote(loaded);
            store = loaded;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryWriteLocalStore(string targetPath, LocalNotesStore store, out string? error)
    {
        error = null;
        string tmp = targetPath + ".tmp";
        try
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 16384))
            {
                JsonSerializer.Serialize(fs, store, JsonOptions);
            }
            File.Move(tmp, targetPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            TryDeleteFileSafe(tmp);
            error = ex.Message;
            return false;
        }
    }

    private static bool TryWriteImmutableStore(string targetPath, ImmutableNotesStore snapshot, out string? error)
    {
        error = null;
        string tmp = targetPath + ".tmp";
        try
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 32768))
            using (var writer = new Utf8JsonWriter(fs, Utf8WriterOptions))
            {
                WriteImmutableStoreJson(writer, snapshot);
            }
            File.Move(tmp, targetPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            TryDeleteFileSafe(tmp);
            error = ex.Message;
            return false;
        }
    }

    private static void WriteImmutableStoreJson(Utf8JsonWriter writer, ImmutableNotesStore snapshot)
    {
        writer.WriteStartObject();
        writer.WriteNumber("Version", snapshot.Version);
        writer.WriteString("ActiveNoteId", snapshot.ActiveNoteId);
        writer.WriteStartArray("Notes");

        var notes = snapshot.Notes;
        for (int i = 0; i < notes.Length; i++)
        {
            var n = notes[i];
            writer.WriteStartObject();
            writer.WriteString("Id", n.Id);
            writer.WriteString("Title", n.Title);
            writer.WriteString("Content", n.Content);
            writer.WriteString("CreatedAtUtc", n.CreatedAtUtc);
            writer.WriteString("UpdatedAtUtc", n.UpdatedAtUtc);
            writer.WriteBoolean("IsDeleted", n.IsDeleted);
            if (n.RemoteSha is null)
                writer.WriteNull("RemoteSha");
            else
                writer.WriteString("RemoteSha", n.RemoteSha);
            writer.WriteNumber("CurrentVersionNumber", n.CurrentVersionNumber);
            writer.WriteNumber("Revision", n.Revision);

            writer.WriteStartArray("Versions");
            var versions = n.Versions;
            for (int v = 0; v < versions.Length; v++)
            {
                var ver = versions[v];
                writer.WriteStartObject();
                writer.WriteString("VersionId", ver.VersionId);
                writer.WriteNumber("VersionNumber", ver.VersionNumber);
                writer.WriteString("Title", ver.Title);
                writer.WriteString("Content", ver.Content);
                writer.WriteString("CreatedAtUtc", ver.CreatedAtUtc);
                writer.WriteString("Source", ver.Source);
                writer.WriteString("Summary", ver.Summary);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    public static void EnsureBaselineSnapshot(QuickNoteEntry note, DateTime nowUtc, string baselineLabel)
    {
        QuickNoteVersion? latest = null;
        int maxVer = 0;
        var versions = note.Versions;
        for (int i = 0; i < versions.Count; i++)
        {
            var v = versions[i];
            if (v.VersionNumber > maxVer) maxVer = v.VersionNumber;
            if (latest is null || v.VersionNumber > latest.VersionNumber) latest = v;
        }

        if (latest is not null && string.Equals(latest.Content, note.Content ?? string.Empty, StringComparison.Ordinal))
            return;

        int baseVer = versions.Count == 0
            ? Math.Max(1, note.CurrentVersionNumber)
            : Math.Max(note.CurrentVersionNumber, maxVer) + 1;

        note.CurrentVersionNumber = baseVer;
        versions.Add(new QuickNoteVersion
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

    public static int GetMaxVersionNumber(List<QuickNoteVersion> versions)
    {
        int max = 0;
        for (int i = 0; i < versions.Count; i++)
        {
            if (versions[i].VersionNumber > max) max = versions[i].VersionNumber;
        }
        return max;
    }

    public static void TrimVersions(QuickNoteEntry note, int maxVersionsPerNote)
    {
        if (note.Versions.Count <= maxVersionsPerNote) return;
        note.Versions.Sort(static (a, b) => a.VersionNumber.CompareTo(b.VersionNumber));
        note.Versions.RemoveRange(0, note.Versions.Count - maxVersionsPerNote);
    }

    public static QuickNoteVersion? FindVersionById(QuickNoteEntry note, string versionId)
    {
        if (note.Versions is null) return null;
        for (int i = 0; i < note.Versions.Count; i++)
        {
            if (note.Versions[i].VersionId.Equals(versionId, StringComparison.OrdinalIgnoreCase))
                return note.Versions[i];
        }
        return null;
    }

    private static void TryDeleteFileSafe(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
