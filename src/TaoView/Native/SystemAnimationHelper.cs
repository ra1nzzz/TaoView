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

    internal Func<int, bool> SetMinAnimateFunc { get; set; } = DefaultSetMinAnimate;

    public bool IsOverridden { get; private set; }

    private static bool DefaultSetMinAnimate(int value)
    {
        var info = new ANIMATIONINFO
        {
            cbSize = (uint)Marshal.SizeOf<ANIMATIONINFO>(),
            iMinAnimate = value
        };
        return SystemParametersInfoW(Win32Constants.SPI_SETANIMATION, info.cbSize, ref info, Win32Constants.SPIF_SENDCHANGE);
    }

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
        TryRestoreMinimizeAnimation(backupFilePath);
    }

    internal bool TryRestoreMinimizeAnimation(string backupFilePath)
    {
        try
        {
            var backup = BackupStateStore.Load(backupFilePath);
            if (backup.OriginalMinAnimate.HasValue)
            {
                if (!SetMinAnimateFunc(backup.OriginalMinAnimate.Value))
                {
                    return false;
                }
                BackupStateStore.Update(backupFilePath, s => s.OriginalMinAnimate = null);
                IsOverridden = false;
                return true;
            }
            else if (IsOverridden)
            {
                if (!SetMinAnimateFunc(1))
                {
                    return false;
                }
                IsOverridden = false;
                return true;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
