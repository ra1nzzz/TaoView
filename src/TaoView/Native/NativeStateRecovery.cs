namespace TaoView.Native;

/// <summary>
/// Standalone, dependency-free OS state recovery helper that restores taskbar, desktop icons,
/// and minimize animation strictly from persisted backup.json — safe to call even if service
/// construction failed before TaoViewServices was assigned.
/// </summary>
public static class NativeStateRecovery
{
    public static bool RestoreFromBackupSafe(string backupFilePath)
    {
        if (string.IsNullOrWhiteSpace(backupFilePath)) return true;

        bool allOk = true;
        try
        {
            var state = BackupStateStore.Load(backupFilePath);
            if (state.OriginalTaskbarAutoHide.HasValue)
            {
                allOk &= new TaskbarHelper().TryRestoreOriginalState(backupFilePath);
            }
            if (state.OriginalDesktopIconsVisible.HasValue)
            {
                allOk &= new DesktopIconsToggle().TryRestoreOriginalState(backupFilePath);
            }
            if (state.OriginalMinAnimate.HasValue)
            {
                allOk &= new SystemAnimationHelper().TryRestoreMinimizeAnimation(backupFilePath);
            }
        }
        catch
        {
            allOk = false;
        }
        return allOk;
    }
}
