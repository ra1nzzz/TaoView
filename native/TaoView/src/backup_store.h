#pragma once

namespace tao {

struct BackupState {
    bool hasOriginalTaskbarAutoHide = false;
    bool originalTaskbarAutoHide = false;
    bool hasOriginalDesktopIconsVisible = false;
    bool originalDesktopIconsVisible = true;
};

// Persists and restores OS state flags (backup.json) cleanly matching v2.4.2 BackupStateStore.
bool LoadBackupState(const wchar_t* backupPath, BackupState* out) noexcept;
bool SaveBackupState(const wchar_t* backupPath, const BackupState& state) noexcept;

} // namespace tao
