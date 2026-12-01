#!/usr/bin/env bash
# Build self-contained Windows x64 NSIS setup installer for TaoView (run from WSL2)
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
APP_VERSION="${1:-2.3.0}"
PUBLISH_DIR="$REPO_DIR/publish/TaoView-SelfContained"
RELEASE_DIR="$REPO_DIR/release"
OUT_FILE="$RELEASE_DIR/TaoView-Setup-${APP_VERSION}-win-x64.exe"
ICON_FILE="$REPO_DIR/src/TaoView/Assets/branding/taoview.ico"
NSI_FILE="$REPO_DIR/installer/TaoView.nsi"

if ! command -v makensis >/dev/null 2>&1; then
  echo "ERROR: makensis (NSIS) not found in WSL2. Install via: sudo apt-get install -y nsis" >&2
  exit 1
fi

echo "[1/3] Publishing TaoView (Release, win-x64, self-contained) via Windows .NET 8 SDK..."
rm -rf "$PUBLISH_DIR"
mkdir -p "$PUBLISH_DIR" "$RELEASE_DIR"

WIN_REPO="$(wslpath -w "$REPO_DIR")"
WIN_PUB="$(wslpath -w "$PUBLISH_DIR")"

powershell.exe -NoProfile -Command "
  \$ErrorActionPreference = 'Stop'
  \$env:DOTNET_ROOT = \"\$env:USERPROFILE\.dotnet\"
  \$env:PATH = \"\$env:DOTNET_ROOT;\$env:PATH\"
  dotnet publish \"$WIN_REPO\\src\\TaoView\\TaoView.csproj\" -c Release -r win-x64 --self-contained true -p:SelfContained=true -o \"$WIN_PUB\"
"

if [[ ! -f "$PUBLISH_DIR/TaoView.exe" ]]; then
  echo "ERROR: $PUBLISH_DIR/TaoView.exe not found after publish." >&2
  exit 1
fi

echo "[1.5/3] Stripping debug symbols, XML docs & unused WinForms WebView2 wrapper..."
find "$PUBLISH_DIR" -maxdepth 3 \( -name "*.pdb" -o -name "*.xml" -o -name "Microsoft.Web.WebView2.WinForms.dll" \) -delete

echo "[2/3] Compiling NSIS setup installer -> $OUT_FILE..."
makensis -V2 \
  -DAPP_VERSION="$APP_VERSION" \
  -DPUBLISH_DIR="$PUBLISH_DIR" \
  -DICON_FILE="$ICON_FILE" \
  -DOUT_FILE="$OUT_FILE" \
  "$NSI_FILE"

echo "[3/3] Installer ready:"
ls -lh "$OUT_FILE"
sha256sum "$OUT_FILE"
