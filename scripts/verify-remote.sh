#!/usr/bin/env bash
# TaoView remote verification script (run from WSL2)
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=scripts/_deploy-common.sh
source "$REPO_DIR/scripts/_deploy-common.sh"

SCREENSHOT_OUT=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --screenshot)
      SCREENSHOT_OUT="${2:?missing output path}"
      shift 2
      ;;
    -h|--help)
      echo "Usage: $0 [--screenshot /path/to/save.png]"
      echo "Configure target via .deploy.env (see scripts/.deploy.env.example) or TAOVIEW_* env vars."
      exit 0
      ;;
    *) echo "Unknown arg: $1" >&2; exit 2 ;;
  esac
done

taoview_load_env "$REPO_DIR"
taoview_init_tmp
TMP_PS1="$TMP_DIR/taoview_verify.ps1"
TMP_S1="$TMP_DIR/taoview_verify_s1.ps1"
trap 'rm -rf "$TMP_DIR"' EXIT

CAPTURE_FLAG=0
[[ -n "$SCREENSHOT_OUT" ]] && CAPTURE_FLAG=1

cat > "$TMP_S1" << 'S1EOF'
param(
    [int]$CaptureScreenshot = 0,
    [string]$BackupDir = "D:\TaoView\Backup"
)
$outTxt = Join-Path $BackupDir "_verify_s1.txt"
$outPng = Join-Path $BackupDir "_verify_screen.png"
Remove-Item $outTxt, $outPng -Force -ErrorAction SilentlyContinue

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class TaoVerifyNative {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
    public static string DumpPidWindows(uint targetPid) {
        var sb = new StringBuilder();
        EnumWindows((h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pid == targetPid) {
                var t = new StringBuilder(256); GetWindowText(h, t, 256);
                var c = new StringBuilder(256); GetClassName(h, c, 256);
                RECT r; GetWindowRect(h, out r);
                sb.AppendLine(string.Format("  HWND=0x{0:X8} vis={1} cls='{2}' title='{3}' rect=({4},{5},{6}x{7})",
                    h.ToInt64(), IsWindowVisible(h), c, t, r.L, r.T, r.R - r.L, r.B - r.T));
            }
            return true;
        }, IntPtr.Zero);
        return sb.ToString();
    }
}
"@
[TaoVerifyNative]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null

$sb = New-Object System.Text.StringBuilder
foreach ($s in [System.Windows.Forms.Screen]::AllScreens) {
    [void]$sb.AppendLine("Screen: $($s.DeviceName) Primary=$($s.Primary) Bounds=$($s.Bounds) WorkingArea=$($s.WorkingArea)")
}
$procs = Get-Process -Name "TaoView" -ErrorAction SilentlyContinue
foreach ($p in $procs) {
    [void]$sb.AppendLine("TaoView Windows (PID $($p.Id)):")
    [void]$sb.AppendLine([TaoVerifyNative]::DumpPidWindows([uint32]$p.Id))
}

if ($CaptureScreenshot -eq 1) {
    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap($bounds.Width, $bounds.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
    $bmp.Save($outPng, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    [void]$sb.AppendLine("ScreenshotSaved: $outPng ($($bounds.Width)x$($bounds.Height))")
}
[System.IO.File]::WriteAllText($outTxt, $sb.ToString(), [System.Text.Encoding]::UTF8)
S1EOF

cat > "$TMP_PS1" << PSEOF
\$OutputEncoding = [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
\$installDir = '$REMOTE_INSTALL_DIR'
\$backupDir = '$REMOTE_BACKUP_DIR'
\$protectProc = '$PROTECT_PROCESS'

Write-Output '=== 1. TaoView Process & Install Check ==='
\$exePath = Join-Path \$installDir 'TaoView.exe'
Write-Output ('TaoView.exe exists: ' + (Test-Path \$exePath))
\$tv = Get-Process -Name 'TaoView' -ErrorAction SilentlyContinue
if (\$tv) {
  \$tv | Select-Object Name, Id, SessionId, @{N='MemMB';E={[math]::Round(\$_.WorkingSet64/1MB,1)}}, @{N='CPU_s';E={[math]::Round(\$_.CPU,2)}}, Path | Format-Table -AutoSize
} else {
  Write-Output 'TaoView process: NOT RUNNING'
}

if (-not [string]::IsNullOrWhiteSpace(\$protectProc)) {
  Write-Output "=== 2. Protected Entry Check (\$protectProc) ==="
  \$runProp = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name \$protectProc -ErrorAction SilentlyContinue
  \$runVal = if (\$runProp) { \$runProp.\$protectProc } else { '' }
  Write-Output ("\$protectProc Run: " + \$runVal)
  \$procCount = (Get-Process -Name \$protectProc -ErrorAction SilentlyContinue | Measure-Object).Count
  Write-Output ("\$protectProc running processes: " + \$procCount)
}

Write-Output '=== 3. Disk Free Space ==='
\$drives = @('C')
\$instDrive = \$installDir.Substring(0, 1).ToUpperInvariant()
if (\$instDrive -ne 'C' -and (Test-Path (\$instDrive + ':\'))) { \$drives += \$instDrive }
Get-PSDrive -Name \$drives | Select-Object Name, @{N='FreeGB';E={[math]::Round(\$_.Free/1GB,2)}} | Format-Table -AutoSize

Write-Output '=== 4. Session 1 Desktop & Window Check ==='
\$curUser = whoami
\$s1Script = Join-Path \$backupDir '_tmp_verify_s1.ps1'
\$s1Out = Join-Path \$backupDir '_verify_s1.txt'
\$q = [char]34
\$s1Args = "-NoProfile -ExecutionPolicy Bypass -File \$q\$s1Script\$q -CaptureScreenshot $CAPTURE_FLAG -BackupDir \$q\$backupDir\$q"
\$act = New-ScheduledTaskAction -Execute 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' -Argument \$s1Args
\$princ = New-ScheduledTaskPrincipal -UserId \$curUser -LogonType Interactive -RunLevel Limited
\$set = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName 'TaoViewVerifyS1Tmp' -Action \$act -Principal \$princ -Settings \$set -Force | Out-Null
Start-ScheduledTask -TaskName 'TaoViewVerifyS1Tmp'
for (\$i = 0; \$i -lt 25; \$i++) {
  if (Test-Path \$s1Out) { break }
  Start-Sleep -Milliseconds 400
}
Unregister-ScheduledTask -TaskName 'TaoViewVerifyS1Tmp' -Confirm:\$false -ErrorAction SilentlyContinue
if (Test-Path \$s1Out) {
  Get-Content \$s1Out -Raw
  Remove-Item \$s1Out -Force -ErrorAction SilentlyContinue
} else {
  Write-Output 'WARN: Session 1 probe output missing'
}
Remove-Item \$s1Script -Force -ErrorAction SilentlyContinue
PSEOF

scp -o BatchMode=yes -o ConnectTimeout=8 -P "$REMOTE_PORT" -i "$TMP_KEY" \
  "$TMP_S1" "$REMOTE_USER@$REMOTE_HOST:$REMOTE_BACKUP_SCP/_tmp_verify_s1.ps1"
scp -o BatchMode=yes -o ConnectTimeout=8 -P "$REMOTE_PORT" -i "$TMP_KEY" \
  "$TMP_PS1" "$REMOTE_USER@$REMOTE_HOST:$REMOTE_BACKUP_SCP/_tmp_verify.ps1"

ssh -n -o BatchMode=yes -o ConnectTimeout=10 -p "$REMOTE_PORT" -i "$TMP_KEY" "$REMOTE_USER@$REMOTE_HOST" \
  "powershell -NoProfile -ExecutionPolicy Bypass -File \"$REMOTE_BACKUP_DIR\\_tmp_verify.ps1\" && del /f /q \"$REMOTE_BACKUP_DIR\\_tmp_verify.ps1\""

if [[ "$CAPTURE_FLAG" -eq 1 ]]; then
  mkdir -p "$(dirname "$SCREENSHOT_OUT")"
  scp -o BatchMode=yes -o ConnectTimeout=8 -P "$REMOTE_PORT" -i "$TMP_KEY" \
    "$REMOTE_USER@$REMOTE_HOST:$REMOTE_BACKUP_SCP/_verify_screen.png" "$SCREENSHOT_OUT"
  ssh -n -o BatchMode=yes -o ConnectTimeout=8 -p "$REMOTE_PORT" -i "$TMP_KEY" "$REMOTE_USER@$REMOTE_HOST" \
    "del /f /q \"$REMOTE_BACKUP_DIR\\_verify_screen.png\""
  echo "Saved Session 1 screenshot to: $SCREENSHOT_OUT"
fi
