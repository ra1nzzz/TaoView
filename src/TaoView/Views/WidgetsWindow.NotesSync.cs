using System.Windows;
using TaoView.Models;

namespace TaoView.Views;

public partial class WidgetsWindow
{
    private const string DesktopNotesEditorId = "desktop-widget";
    private string _desktopActiveNoteId = string.Empty;
    private long _desktopActiveNoteRevision = 1;

    private void SubscribeNotesSyncEvents()
    {
        _services.Notes.NoteContentChanged += OnNotesContentChangedFromService;
        _services.Notes.StorageStatusChanged += OnNotesStorageStatusChanged;
    }

    private void UnsubscribeNotesSyncEvents()
    {
        _services.Notes.NoteContentChanged -= OnNotesContentChangedFromService;
        _services.Notes.StorageStatusChanged -= OnNotesStorageStatusChanged;
    }

    private void TrackDesktopActiveNote(QuickNoteEntry entry)
    {
        _desktopActiveNoteId = entry.Id;
        _desktopActiveNoteRevision = entry.Revision > 0 ? entry.Revision : 1;
    }

    private bool SaveDesktopNoteCore(bool flushImmediately, bool showCheckIcon)
    {
        if (string.IsNullOrWhiteSpace(_desktopActiveNoteId))
        {
            var cur = _services.Notes.GetActiveNote();
            TrackDesktopActiveNote(cur);
        }

        var res = _services.Notes.SaveNoteContent(
            _desktopActiveNoteId,
            _pendingNotesContent,
            _desktopActiveNoteRevision,
            DesktopNotesEditorId,
            flushImmediately);

        if (res.Outcome == NoteSaveOutcome.StorageError)
        {
            _hasUnsavedNoteEdits = true;
            UpdateNotesStorageBadge(_services.Notes.StorageStatus);
            return false;
        }

        if (res.Outcome == NoteSaveOutcome.ConflictCreatedCopy && res.Note is not null)
        {
            _hasUnsavedNoteEdits = false;
            ApplyActiveNoteToUi(res.Note, focusEditor: false);
            if (_notesSyncBadgeText != null)
            {
                _notesSyncBadgeText.Text = "已保留冲突副本";
                _notesSyncBadgeText.Foreground = WarnAmber;
                _notesSyncBadgeText.ToolTip = "检测到另一编辑窗口已更新此便签，你的编辑已另存为冲突副本。";
            }
            return true;
        }

        _hasUnsavedNoteEdits = false;
        if (res.Note is not null)
        {
            TrackDesktopActiveNote(res.Note);
        }

        if (showCheckIcon && _notesSaveIcon != null)
        {
            _notesSaveIcon.IconName = "Check";
            _notesSaveIcon.Foreground = AccentBlue;
            if (_notesIconResetTimer == null)
            {
                _notesIconResetTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
                _notesIconResetTimer.Tick += (_, _) =>
                {
                    _notesIconResetTimer.Stop();
                    if (_notesSaveIcon != null)
                    {
                        _notesSaveIcon.IconName = "PenLine";
                        _notesSaveIcon.Foreground = SecondaryText;
                    }
                };
            }
            _notesIconResetTimer.Stop();
            _notesIconResetTimer.Start();
        }
        return true;
    }

    private void OnNotesContentChangedFromService(NoteContentChangedEventArgs args) => Dispatcher.BeginInvoke(() =>
    {
        if (string.Equals(args.SourceEditorId, DesktopNotesEditorId, StringComparison.Ordinal))
            return;

        if (!string.Equals(args.Note.Id, _desktopActiveNoteId, StringComparison.OrdinalIgnoreCase))
            return;

        if (_hasUnsavedNoteEdits)
        {
            // Keep base revision so subsequent save creates a conflict copy rather than silently overwriting.
            return;
        }

        ApplyActiveNoteToUi(args.Note, focusEditor: false);
    });

    private void OnNotesStorageStatusChanged(NotesStorageStatus status) => Dispatcher.BeginInvoke(() =>
    {
        UpdateNotesStorageBadge(status);
    });

    private void UpdateNotesStorageBadge(NotesStorageStatus status)
    {
        if (_notesSyncBadgeText == null) return;
        if (!string.IsNullOrEmpty(status.LastSaveError))
        {
            _notesSyncBadgeText.Text = "保存失败";
            _notesSyncBadgeText.Foreground = WarnAmber;
            _notesSyncBadgeText.ToolTip = status.LastSaveError;
            return;
        }
        if (status.IsInRecoveryMode)
        {
            _notesSyncBadgeText.Text = "恢复模式";
            _notesSyncBadgeText.Foreground = WarnAmber;
            _notesSyncBadgeText.ToolTip = status.RecoveryWarning;
            return;
        }
        UpdateNotesSyncBadge(_services.Notes.SyncState);
    }
}
