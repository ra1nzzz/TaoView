#!/usr/bin/env bash
# Build native C++20 TaoView Windows x64 NSIS setup installer (run from WSL2)
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DEFAULT_VERSION="$(tr -d '\r\n ' < "$REPO_DIR/native/TaoView/VERSION" 2>/dev/null || echo "3.1.0")"
APP_VERSION="${1:-$DEFAULT_VERSION}"
APP_VERSION="${APP_VERSION//$'\r'/}"
APP_NUM_VERSION="$(echo "$APP_VERSION" | sed -E 's/^([0-9]+\.[0-9]+\.[0-9]+).*$/\1.0/')"
NATIVE_OUT="$REPO_DIR/publish/TaoView-Native"
PKG_DIR="$REPO_DIR/publish/TaoView-Native-Package"
RELEASE_DIR="$REPO_DIR/release"
OUT_FILE="$RELEASE_DIR/TaoView-Setup-${APP_VERSION}-win-x64.exe"
ICON_FILE="$REPO_DIR/src/TaoView/Assets/branding/taoview.ico"
NSI_FILE="$REPO_DIR/installer/TaoView.nsi"

if ! command -v makensis >/dev/null 2>&1; then
  echo "ERROR: makensis (NSIS) not found in WSL2." >&2
  exit 1
fi

echo "[1/3] Building & testing Native C++20 TaoView v${APP_VERSION} via MSVC 2022..."
WIN_SCRIPT="$(wslpath -w "$REPO_DIR/scripts/build-native.ps1")"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$WIN_SCRIPT" -Version "$APP_VERSION"

if [[ ! -f "$NATIVE_OUT/TaoView.exe" ]]; then
  echo "ERROR: $NATIVE_OUT/TaoView.exe missing after build." >&2
  exit 1
fi

echo "[2/3] Staging single-binary package & compiling NSIS installer -> $OUT_FILE..."
rm -rf "$PKG_DIR"
mkdir -p "$PKG_DIR" "$RELEASE_DIR"
cp "$NATIVE_OUT/TaoView.exe" "$PKG_DIR/TaoView.exe"
printf "F:TaoView.exe\n" > "$PKG_DIR/install-manifest.txt"

makensis -V2 \
  -DAPP_VERSION="$APP_VERSION" \
  -DAPP_NUM_VERSION="$APP_NUM_VERSION" \
  -DPUBLISH_DIR="$PKG_DIR" \
  -DICON_FILE="$ICON_FILE" \
  -DOUT_FILE="$OUT_FILE" \
  "$NSI_FILE"

echo "[3/3] Native installer ready:"
ls -lh "$NATIVE_OUT/TaoView.exe" "$OUT_FILE"
sha256sum "$NATIVE_OUT/TaoView.exe" "$OUT_FILE"
