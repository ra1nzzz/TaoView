#!/usr/bin/env bash
# Build native C++20 TaoView Windows x64 NSIS setup installer (run from WSL2)
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
APP_VERSION="${1:-3.2.0}"
APP_VERSION="${APP_VERSION//$'\r'/}"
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

echo "[1/3] Building & testing Native C++20 TaoView via MSVC 2022..."
WIN_SCRIPT="$(wslpath -w "$REPO_DIR/scripts/build-native.ps1")"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$WIN_SCRIPT"

if [[ ! -f "$NATIVE_OUT/TaoView.exe" ]]; then
  echo "ERROR: $NATIVE_OUT/TaoView.exe missing after build." >&2
  exit 1
fi

echo "[2/3] Staging single-binary package & compiling NSIS installer -> $OUT_FILE..."
rm -rf "$PKG_DIR"
mkdir -p "$PKG_DIR" "$RELEASE_DIR"
cp "$NATIVE_OUT/TaoView.exe" "$PKG_DIR/TaoView.exe"

makensis -V2 \
  -DAPP_VERSION="$APP_VERSION" \
  -DPUBLISH_DIR="$PKG_DIR" \
  -DICON_FILE="$ICON_FILE" \
  -DOUT_FILE="$OUT_FILE" \
  "$NSI_FILE"

echo "[3/4] Verifying embedded PE icon resources (RT_GROUP_ICON & RT_ICON) in TaoView.exe and installer..."
python3 - "$NATIVE_OUT/TaoView.exe" "$OUT_FILE" <<'PYEOF'
import struct, sys

def verify_pe_icon(path):
    with open(path, "rb") as f:
        data = f.read()
    if data[:2] != b"MZ":
        raise RuntimeError(f"{path}: missing MZ header")
    pe_off = struct.unpack_from("<I", data, 0x3C)[0]
    if data[pe_off:pe_off+4] != b"PE\0\0":
        raise RuntimeError(f"{path}: missing PE signature")
    num_sec = struct.unpack_from("<H", data, pe_off + 6)[0]
    opt_sz = struct.unpack_from("<H", data, pe_off + 20)[0]
    magic = struct.unpack_from("<H", data, pe_off + 24)[0]
    dd_off = pe_off + 24 + (112 if magic == 0x20B else 96)
    rsrc_rva, rsrc_sz = struct.unpack_from("<II", data, dd_off + 16)
    if rsrc_rva == 0 or rsrc_sz == 0:
        raise RuntimeError(f"{path}: missing resource directory")
    sec_off = pe_off + 24 + opt_sz
    rsrc_raw = None
    for i in range(num_sec):
        s = sec_off + i * 40
        vsz, vrva, rsz, rptr = struct.unpack_from("<IIII", data, s + 8)
        if vrva <= rsrc_rva < vrva + max(vsz, rsz):
            rsrc_raw = rptr + (rsrc_rva - vrva)
            break
    if rsrc_raw is None:
        raise RuntimeError(f"{path}: .rsrc section not found")
    named, id_cnt = struct.unpack_from("<HH", data, rsrc_raw + 12)
    types = set()
    ent_off = rsrc_raw + 16
    for i in range(named + id_cnt):
        name_or_id, _ = struct.unpack_from("<II", data, ent_off + i * 8)
        if not (name_or_id & 0x80000000):
            types.add(name_or_id)
    if 3 not in types or 14 not in types:
        raise RuntimeError(f"{path}: missing RT_ICON(3)/RT_GROUP_ICON(14), found types={sorted(types)}")
    print(f"[ICON-OK] {path} embeds RT_ICON(3) & RT_GROUP_ICON(14)")

for p in sys.argv[1:]:
    verify_pe_icon(p)
PYEOF

echo "[4/4] Native installer ready:"
ls -lh "$NATIVE_OUT/TaoView.exe" "$OUT_FILE"
sha256sum "$NATIVE_OUT/TaoView.exe" "$OUT_FILE"
