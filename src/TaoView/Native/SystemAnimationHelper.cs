using System.Runtime.InteropServices;

namespace TaoView.Native;

/// <summary>
/// Manages SPI_GETANIMATION / SPI_SETANIMATION (ANIMATIONINFO.iMinAnimate) so DWM's default
/// minimize zoom does not double-render over TaoView's Genie animation.
/// Persists original value in backup.json and ALWAYS restores on disable/exit/crash.
/// </summary>
public sealed class SystemAnimationHelper : ISystemAnimationHelper
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref ANIMATIONINFO pvParam, uint fWinIni);

    public bool IsOverridden { get; private set; }

    public void BackupAndDisableMinimizeAnimation(string backupFilePath)
    {
        var backup = BackupStateStore.Load(backupFilePath);
        if (!backup.OriginalMinAnimate.HasValue)
        {
            var current = new ANIMATIONINFO { cbSize = (uint)Marshal.SizeOf<ANIMATIONINFO>() };
            if (SystemParametersInfoW(Win32Constants.SPI_GETANIMATION, current.cbSize, ref current, 0))
            {
                int orig = current.iMinAnimate;
                BackupStateStore.Update(backupFilePath, s => s.OriginalMinAnimate ??= orig);
            }
        }

        var disable = new ANIMATIONINFO
        {
            cbSize = (uint)Marshal.SizeOf<ANIMATIONINFO>(),
            iMinAnimate = 0
        };
        if (SystemParametersInfoW(Win32Constants.SPI_SETANIMATION, disable.cbSize, ref disable, Win32Constants.SPIF_SENDCHANGE))
        {
            IsOverridden = true;
        }
    }

    public void RestoreMinimizeAnimation(string backupFilePath)
    {
        try
        {
            var backup = BackupStateStore.Load(backupFilePath);
            if (backup.OriginalMinAnimate.HasValue)
            {
                var restore = new ANIMATIONINFO
                {
                    cbSize = (uint)Marshal.SizeOf<ANIMATIONINFO>(),
                    iMinAnimate = backup.OriginalMinAnimate.Value
                };
                SystemParametersInfoW(Win32Constants.SPI_SETANIMATION, restore.cbSize, ref restore, Win32Constants.SPIF_SENDCHANGE);
                BackupStateStore.Update(backupFilePath, s => s.OriginalMinAnimate = null);
            }
            else if (IsOverridden)
            {
                var restore = new ANIMATIONINFO
                {
                    cbSize = (uint)Marshal.SizeOf<ANIMATIONINFO>(),
                    iMinAnimate = 1
                };
                SystemParametersInfoW(Win32Constants.SPI_SETANIMATION, restore.cbSize, ref restore, Win32Constants.SPIF_SENDCHANGE);
            }
        }
        catch
        {
            // Best-effort restore
        }
        finally
        {
            IsOverridden = false;
        }
    }
}
