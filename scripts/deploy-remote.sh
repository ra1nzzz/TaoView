#!/usr/bin/env bash
# TaoView remote publish & deploy script (run from WSL2)
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=scripts/_deploy-common.sh
source "$REPO_DIR/scripts/_deploy-common.sh"

PUBLISH_DIR="$REPO_DIR/publish/TaoView"
SKIP_BUILD=0
START_APP=1
ENABLE_AUTOSTART=0
NATIVE_BUILD=0

for arg in "$@"; do
  case "$arg" in
    --native) NATIVE_BUILD=1 ;;
    --skip-build) SKIP_BUILD=1 ;;
    --no-start) START_APP=0 ;;
    --autostart) ENABLE_AUTOSTART=1 ;;
    -h|--help)
      echo "Usage: $0 [--native] [--skip-build] [--no-start] [--autostart]"
      echo "Configure target via .deploy.env (see scripts/.deploy.env.example) or TAOVIEW_* env vars."
      exit 0
      ;;
    *) echo "Unknown arg: $arg" >&2; exit 2 ;;
  esac
done

taoview_load_env "$REPO_DIR"
taoview_init_tmp
TMP_ZIP="$TMP_DIR/taoview_release.zip"
TMP_PS1="$TMP_DIR/taoview_deploy.ps1"
trap 'rm -rf "$TMP_DIR"' EXIT

if [[ "$NATIVE_BUILD" -eq 1 ]]; then
  PUBLISH_DIR="$REPO_DIR/publish/TaoView-Native-Stage"
  if [[ "$SKIP_BUILD" -eq 0 ]]; then
    echo "[1/4] Building Native C++20 TaoView via MSVC 2022..."
    WIN_SCRIPT="$(wslpath -w "$REPO_DIR/scripts/build-native.ps1")"
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$WIN_SCRIPT"
  fi
  rm -rf "$PUBLISH_DIR"
  mkdir -p "$PUBLISH_DIR"
  cp "$REPO_DIR/publish/TaoView-Native/TaoView.exe" "$PUBLISH_DIR/TaoView.exe"
elif [[ "$SKIP_BUILD" -eq 0 ]]; then
  echo "[1/4] Publishing TaoView (Release, win-x64, framework-dependent) via Windows .NET 8 SDK..."
  WIN_REPO="$(wslpath -w "$REPO_DIR")"
  WIN_PUB="$(wslpath -w "$PUBLISH_DIR")"
  powershell.exe -NoProfile -Command "
    \$ErrorActionPreference = 'Stop'
    \$env:DOTNET_ROOT = \"\$env:USERPROFILE\.dotnet\"
    \$env:PATH = \"\$env:DOTNET_ROOT;\$env:PATH\"
    dotnet publish \"$WIN_REPO\\src\\TaoView\\TaoView.csproj\" -c Release -r win-x64 --no-self-contained -o \"$WIN_PUB\"
  "
fi

if [[ ! -f "$PUBLISH_DIR/TaoView.exe" ]]; then
  echo "ERROR: $PUBLISH_DIR/TaoView.exe not found." >&2
  exit 1
fi

echo "[2/4] Stripping PDB/XML/unused WebView2.WinForms and packing $PUBLISH_DIR -> $TMP_ZIP..."
python3 - "$PUBLISH_DIR" "$TMP_ZIP" << 'PYEOF'
import os, sys, zipfile
src, dst = sys.argv[1], sys.argv[2]
skip_names = {"Microsoft.Web.WebView2.WinForms.dll"}
with zipfile.ZipFile(dst, "w", zipfile.ZIP_DEFLATED) as zf:
    for root, _, files in os.walk(src):
        for fn in files:
            low = fn.lower()
            if low.endswith(".pdb") or low.endswith(".xml") or fn in skip_names:
                continue
            full = os.path.join(root, fn)
            rel = os.path.relpath(full, src)
            zf.write(full, rel)
print(f"Packed {os.path.getsize(dst) / 1024 / 1024:.2f} MB")
PYEOF

echo "[3/4] Uploading release zip and deploy runner to $REMOTE_USER@$REMOTE_HOST:$REMOTE_PORT..."
ssh -n -o BatchMode=yes -o ConnectTimeout=8 -p "$REMOTE_PORT" -i "$TMP_KEY" "$REMOTE_USER@$REMOTE_HOST" \
  "powershell -NoProfile -Command \"New-Item -ItemType Directory -Path '$REMOTE_INSTALL_DIR', '$REMOTE_BACKUP_DIR' -Force | Out-Null\""

scp -o BatchMode=yes -o ConnectTimeout=8 -P "$REMOTE_PORT" -i "$TMP_KEY" \
  "$TMP_ZIP" "$REMOTE_USER@$REMOTE_HOST:$REMOTE_BACKUP_SCP/taoview-release.zip"

cat > "$TMP_PS1" << PSEOF
\$ErrorActionPreference = 'Stop'
\$OutputEncoding = [Console]::OutputEncoding = [System.Text.Encoding]::UTF8

\$installDir = '$REMOTE_INSTALL_DIR'
\$zipPath = '$REMOTE_BACKUP_DIR\\taoview-release.zip'
\$startApp = $START_APP
\$enableAutostart = $ENABLE_AUTOSTART

Write-Output 'Stopping existing TaoView instance cleanly (if running)...'
\$procs = Get-Process -Name 'TaoView' -ErrorAction SilentlyContinue
if (\$procs) {
  foreach (\$p in \$procs) { \$null = \$p.CloseMainWindow() }
  for (\$w = 0; \$w -lt 8; \$w++) {
    if (-not (Get-Process -Name 'TaoView' -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 500
  }
  \$still = Get-Process -Name 'TaoView' -ErrorAction SilentlyContinue
  if (\$still) {
    \$still | Stop-Process -Force -ErrorAction SilentlyContinue
    for (\$w = 0; \$w -lt 12; \$w++) {
      if (-not (Get-Process -Name 'TaoView' -ErrorAction SilentlyContinue)) { break }
      Start-Sleep -Milliseconds 500
    }
  }
  Start-Sleep -Milliseconds 800
}

Write-Output "Validating & staging package before updating \$installDir (preserving portable.flag and data/)..."
New-Item -ItemType Directory -Path \$installDir -Force | Out-Null
\$stageDir = "\$installDir.__stage"
if (Test-Path \$stageDir) { Remove-Item -Recurse -Force \$stageDir -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Path \$stageDir -Force | Out-Null

Add-Type -AssemblyName System.IO.Compression.FileSystem
\$zip = [System.IO.Compression.ZipFile]::OpenRead(\$zipPath)
try {
  if (\$zip.Entries.Count -eq 0) { throw "Uploaded zip is empty: \$zipPath" }
  foreach (\$entry in \$zip.Entries) {
    \$dest = Join-Path \$stageDir \$entry.FullName
    if ([string]::IsNullOrEmpty(\$entry.Name)) {
      New-Item -ItemType Directory -Path \$dest -Force | Out-Null
      continue
    }
    \$parent = Split-Path -Parent \$dest
    if (\$parent) { New-Item -ItemType Directory -Path \$parent -Force | Out-Null }
    [System.IO.Compression.ZipFileExtensions]::ExtractToFile(\$entry, \$dest, \$true)
  }
} catch {
  Remove-Item -Recurse -Force \$stageDir -ErrorAction SilentlyContinue
  throw
} finally {
  \$zip.Dispose()
}

Get-ChildItem -Path \$installDir -Force -ErrorAction SilentlyContinue |
  Where-Object { \$_.Name -notin @('portable.flag', 'data', '__stage') -and \$_.FullName -ne \$stageDir } |
  Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item -Path "\$stageDir\*" -Destination \$installDir -Recurse -Force
Remove-Item -Recurse -Force \$stageDir -ErrorAction SilentlyContinue
Remove-Item \$zipPath -Force -ErrorAction SilentlyContinue

if (\$enableAutostart -eq 1) {
  Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'TaoView' -Value ('"' + \$installDir + '\TaoView.exe"')
  Write-Output 'Configured HKCU Run autostart for TaoView.'
}

if (\$startApp -eq 1) {
  Write-Output 'Launching TaoView.exe in interactive Session 1...'
  \$curUser = whoami
  \$act = New-ScheduledTaskAction -Execute (Join-Path \$installDir 'TaoView.exe') -WorkingDirectory \$installDir
  \$princ = New-ScheduledTaskPrincipal -UserId \$curUser -LogonType Interactive -RunLevel Limited
  \$set = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
  Register-ScheduledTask -TaskName 'TaoViewLaunchOnce' -Action \$act -Principal \$princ -Settings \$set -Force | Out-Null
  Start-ScheduledTask -TaskName 'TaoViewLaunchOnce'
  Start-Sleep -Seconds 3
  Unregister-ScheduledTask -TaskName 'TaoViewLaunchOnce' -Confirm:\$false -ErrorAction SilentlyContinue
}

\$running = Get-Process -Name 'TaoView' -ErrorAction SilentlyContinue
if (\$running) {
  \$running | Select-Object Name, Id, SessionId, @{N='MemMB';E={[math]::Round(\$_.WorkingSet64/1MB,1)}}, Path | Format-Table -AutoSize
} else {
  Write-Output 'TaoView deployed (not currently running).'
}
PSEOF

scp -o BatchMode=yes -o ConnectTimeout=8 -P "$REMOTE_PORT" -i "$TMP_KEY" \
  "$TMP_PS1" "$REMOTE_USER@$REMOTE_HOST:$REMOTE_BACKUP_SCP/_tmp_deploy.ps1"

echo "[4/4] Executing remote deploy on $REMOTE_HOST..."
ssh -n -o BatchMode=yes -o ConnectTimeout=10 -p "$REMOTE_PORT" -i "$TMP_KEY" "$REMOTE_USER@$REMOTE_HOST" \
  "powershell -NoProfile -ExecutionPolicy Bypass -File \"$REMOTE_BACKUP_DIR\\_tmp_deploy.ps1\" && del /f /q \"$REMOTE_BACKUP_DIR\\_tmp_deploy.ps1\""

echo "Done."
