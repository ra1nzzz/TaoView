#!/usr/bin/env bash
# TaoView remote rollback script (run from WSL2)
# Restores native Windows 11 taskbar, desktop icons, and window animations cleanly;
# preserves the backup directory (e.g. pre-install.reg).
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=scripts/_deploy-common.sh
source "$REPO_DIR/scripts/_deploy-common.sh"

PURGE=0
RESTORE_REG=0
for arg in "$@"; do
  case "$arg" in
    --purge) PURGE=1 ;;
    --restore-reg) RESTORE_REG=1 ;;
    -h|--help)
      echo "Usage: $0 [--purge] [--restore-reg]"
      echo "  --purge        Also remove install dir, %LOCALAPPDATA%\\TaoView, and %APPDATA%\\TaoView"
      echo "  --restore-reg  Import pre-install.reg from backup dir and restart explorer.exe"
      echo "Configure target via .deploy.env (see scripts/.deploy.env.example) or TAOVIEW_* env vars."
      exit 0
      ;;
    *) echo "Unknown arg: $arg" >&2; exit 2 ;;
  esac
done

taoview_load_env "$REPO_DIR"
taoview_init_tmp
TMP_PS1="$TMP_DIR/taoview_rb.ps1"
TMP_S1="$TMP_DIR/taoview_rb_s1.ps1"
trap 'rm -rf "$TMP_DIR"' EXIT

cat > "$TMP_S1" << 'S1EOF'
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class TaoRollbackNative {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [StructLayout(LayoutKind.Sequential)]
    public struct ANIMATIONINFO { public uint cbSize; public int iMinAnimate; }
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)]
    public struct APPBARDATA {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref ANIMATIONINFO pvParam, uint fWinIni);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string cls, string txt);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string txt);
    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")]
    public static extern bool EnableWindow(IntPtr h, bool bEnable);
    [DllImport("shell32.dll")]
    public static extern UIntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    public static void RestoreAll(bool restoreAutoHideOff) {
        var anim = new ANIMATIONINFO { cbSize = (uint)Marshal.SizeOf<ANIMATIONINFO>(), iMinAnimate = 1 };
        SystemParametersInfo(0x0049, anim.cbSize, ref anim, 0x03); // SPI_SETANIMATION

        // Explicitly restore primary Shell_TrayWnd and all multi-monitor Shell_SecondaryTrayWnd
        IntPtr tray = FindWindow("Shell_TrayWnd", null);
        if (tray != IntPtr.Zero) {
            EnableWindow(tray, true);
            ShowWindow(tray, 5); // SW_SHOW
            if (restoreAutoHideOff) {
                var abd = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = tray, lParam = IntPtr.Zero };
                SHAppBarMessage(0x0000000A, ref abd); // ABM_SETSTATE -> ABS_MANUAL (0)
            }
        }
        EnumWindows((h, l) => {
            var sb = new StringBuilder(64);
            GetClassName(h, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") {
                EnableWindow(h, true);
                ShowWindow(h, 5);
            }
            return true;
        }, IntPtr.Zero);

        // Restore native desktop icons (Build 26200 Progman -> SHELLDLL_DefView + SysListView32, plus legacy WorkerW fallback)
        IntPtr progman = FindWindow("Progman", "Program Manager");
        IntPtr defView = IntPtr.Zero;
        if (progman != IntPtr.Zero) {
            defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        }
        if (defView == IntPtr.Zero) {
            EnumWindows((h, l) => {
                IntPtr dv = FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (dv != IntPtr.Zero) { defView = dv; return false; }
                return true;
            }, IntPtr.Zero);
        }
        if (defView != IntPtr.Zero) {
            ShowWindow(defView, 5);
            IntPtr lv = FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
            if (lv != IntPtr.Zero) ShowWindow(lv, 5);
        }
    }
}
"@
$restoreAutoHideOff = $true
foreach ($bkPath in @("$env:LOCALAPPDATA\TaoView\backup.json", "$env:APPDATA\TaoView\backup.json")) {
    if (Test-Path $bkPath) {
        try {
            $bk = Get-Content $bkPath -Raw | ConvertFrom-Json
            if ($null -ne $bk.OriginalTaskbarAutoHide -and [bool]$bk.OriginalTaskbarAutoHide) {
                $restoreAutoHideOff = $false
            }
            break
        } catch {}
    }
}
[TaoRollbackNative]::RestoreAll($restoreAutoHideOff)
S1EOF

cat > "$TMP_PS1" << PSEOF
\$OutputEncoding = [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
\$installDir = '$REMOTE_INSTALL_DIR'
\$backupDir = '$REMOTE_BACKUP_DIR'
\$protectProc = '$PROTECT_PROCESS'
\$purge = $PURGE
\$restoreReg = $RESTORE_REG

Write-Output '1. Gracefully stopping TaoView.exe...'
\$procs = Get-Process -Name 'TaoView' -ErrorAction SilentlyContinue
if (\$procs) {
  foreach (\$p in \$procs) { \$null = \$p.CloseMainWindow() }
  Start-Sleep -Seconds 3
  Get-Process -Name 'TaoView' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}

Write-Output '2. Removing TaoView autostart entry...'
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'TaoView' -ErrorAction SilentlyContinue

Write-Output '3. Running Session 1 safety restore (Taskbar, Desktop Icons, Window Animations)...'
\$curUser = whoami
\$s1Script = Join-Path \$backupDir '_tmp_rb_s1.ps1'
\$q = [char]34
\$s1Args = "-NoProfile -ExecutionPolicy Bypass -File \$q\$s1Script\$q"
\$act = New-ScheduledTaskAction -Execute 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' -Argument \$s1Args
\$princ = New-ScheduledTaskPrincipal -UserId \$curUser -LogonType Interactive -RunLevel Limited
\$set = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName 'TaoViewRollbackS1Tmp' -Action \$act -Principal \$princ -Settings \$set -Force | Out-Null
Start-ScheduledTask -TaskName 'TaoViewRollbackS1Tmp'
Start-Sleep -Seconds 2
Unregister-ScheduledTask -TaskName 'TaoViewRollbackS1Tmp' -Confirm:\$false -ErrorAction SilentlyContinue
Remove-Item \$s1Script -Force -ErrorAction SilentlyContinue

if (\$purge -eq 1) {
  Write-Output "4. Purging \$installDir, %LOCALAPPDATA%\TaoView and %APPDATA%\TaoView (keeping \$backupDir)..."
  Remove-Item \$installDir -Recurse -Force -ErrorAction SilentlyContinue
  Remove-Item "\$env:LOCALAPPDATA\\TaoView" -Recurse -Force -ErrorAction SilentlyContinue
  Remove-Item "\$env:APPDATA\\TaoView" -Recurse -Force -ErrorAction SilentlyContinue
}

\$preReg = Join-Path \$backupDir 'pre-install.reg'
if (\$restoreReg -eq 1) {
  if (Test-Path \$preReg) {
    Write-Output "5. Importing \$preReg and restarting explorer.exe..."
    & reg.exe import \$preReg
    Get-Process explorer -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
  } else {
    Write-Output "WARN: \$preReg not found."
  }
}

Write-Output '=== Rollback Verification ==='
Write-Output ('TaoView running: ' + ((Get-Process -Name 'TaoView' -ErrorAction SilentlyContinue | Measure-Object).Count))
if (-not [string]::IsNullOrWhiteSpace(\$protectProc)) {
  \$runProp = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name \$protectProc -ErrorAction SilentlyContinue
  \$runVal = if (\$runProp) { \$runProp.\$protectProc } else { '' }
  Write-Output ("Protected Run (\$protectProc) intact: " + [bool](-not [string]::IsNullOrWhiteSpace(\$runVal)))
}
Write-Output ('Backup preserved: ' + (Test-Path \$preReg))
PSEOF

scp -o BatchMode=yes -o ConnectTimeout=8 -P "$REMOTE_PORT" -i "$TMP_KEY" \
  "$TMP_S1" "$REMOTE_USER@$REMOTE_HOST:$REMOTE_BACKUP_SCP/_tmp_rb_s1.ps1"
scp -o BatchMode=yes -o ConnectTimeout=8 -P "$REMOTE_PORT" -i "$TMP_KEY" \
  "$TMP_PS1" "$REMOTE_USER@$REMOTE_HOST:$REMOTE_BACKUP_SCP/_tmp_rb.ps1"

ssh -n -o BatchMode=yes -o ConnectTimeout=10 -p "$REMOTE_PORT" -i "$TMP_KEY" "$REMOTE_USER@$REMOTE_HOST" \
  "powershell -NoProfile -ExecutionPolicy Bypass -File \"$REMOTE_BACKUP_DIR\\_tmp_rb.ps1\" && del /f /q \"$REMOTE_BACKUP_DIR\\_tmp_rb.ps1\""

echo "Rollback completed."
