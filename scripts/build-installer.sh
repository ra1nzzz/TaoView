#!/usr/bin/env bash
# Build self-contained Windows x64 NSIS setup installer for TaoView (run from WSL2)
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DEFAULT_VERSION="$(grep -oE '<Version>[^<]+</Version>' "$REPO_DIR/src/TaoView/TaoView.csproj" | head -n1 | sed -E 's/<[^>]+>//g' || echo '2.6.1')"
APP_VERSION="${1:-${DEFAULT_VERSION:-2.6.1}}"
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

echo "[1.6/3] Generating install-manifest.txt for safe uninstallation..."
python3 - "$PUBLISH_DIR" << 'PYEOF'
import os, sys

pub_dir = sys.argv[1]
manifest_path = os.path.join(pub_dir, "install-manifest.txt")
files = []
dirs = []
for root, dirnames, filenames in os.walk(pub_dir):
    rel_root = os.path.relpath(root, pub_dir)
    if rel_root == ".":
        rel_root = ""
    for fn in sorted(filenames):
        if fn.lower() in ("install-manifest.txt", "uninstall.exe", "portable.flag"):
            continue
        rel = os.path.join(rel_root, fn) if rel_root else fn
        win_rel = rel.replace("/", "\\")
        if win_rel.lower().startswith("data\\"):
            continue
        files.append("F:" + win_rel)
    for dn in sorted(dirnames):
        rel = os.path.join(rel_root, dn) if rel_root else dn
        win_rel = rel.replace("/", "\\")
        if win_rel.lower() == "data" or win_rel.lower().startswith("data\\"):
            continue
        dirs.append((win_rel.count("\\"), "D:" + win_rel))

dirs.sort(key=lambda item: (-item[0], item[1]))
with open(manifest_path, "w", encoding="utf-8", newline="\n") as f:
    for line in files:
        f.write(line + "\n")
    for _, dline in dirs:
        f.write(dline + "\n")
PYEOF

if [[ ! -f "$ICON_FILE" ]]; then
  echo "ERROR: Installer icon file not found: $ICON_FILE" >&2
  exit 1
fi

APP_NUM_VERSION="$(echo "$APP_VERSION" | sed -E 's/^([0-9]+\.[0-9]+\.[0-9]+).*$/\1.0/')"

echo "[2/3] Compiling NSIS setup installer -> $OUT_FILE..."
makensis -V2 \
  -DAPP_VERSION="$APP_VERSION" \
  -DAPP_NUM_VERSION="$APP_NUM_VERSION" \
  -DPUBLISH_DIR="$PUBLISH_DIR" \
  -DICON_FILE="$ICON_FILE" \
  -DOUT_FILE="$OUT_FILE" \
  "$NSI_FILE"

echo "[2.5/3] Verifying PE RT_GROUP_ICON & RT_VERSION resources in $OUT_FILE..."
python3 - "$OUT_FILE" << 'PYEOF'
import struct, sys

path = sys.argv[1]
data = open(path, 'rb').read()
pe_off = struct.unpack_from('<I', data, 0x3C)[0]
num_sec = struct.unpack_from('<H', data, pe_off + 6)[0]
opt_sz = struct.unpack_from('<H', data, pe_off + 20)[0]
magic = struct.unpack_from('<H', data, pe_off + 24)[0]
rsrc_dd_off = pe_off + 24 + (128 if magic == 0x20B else 112)
rsrc_rva, rsrc_sz = struct.unpack_from('<II', data, rsrc_dd_off)
sec_off = pe_off + 24 + opt_sz
rsrc_raw = None
for i in range(num_sec):
    vsz, vrva, rsz, rraw = struct.unpack_from('<IIII', data, sec_off + i * 40 + 8)
    if vrva <= rsrc_rva < vrva + max(vsz, rsz):
        rsrc_raw = rraw + (rsrc_rva - vrva)
        break
assert rsrc_raw is not None and rsrc_sz > 0, f"Missing .rsrc section in {path}"

def read_dir(off):
    n_named, n_id = struct.unpack_from('<HH', data, off + 12)
    return [struct.unpack_from('<II', data, off + 16 + i * 8) for i in range(n_named + n_id)]

root_entries = dict(read_dir(rsrc_raw))
assert 14 in root_entries, f"Missing RT_GROUP_ICON in {path}: {list(root_entries)}"
assert 16 in root_entries, f"Missing RT_VERSION in {path}: {list(root_entries)}"

group_count = 0
for _, noff in read_dir(rsrc_raw + (root_entries[14] & 0x7FFFFFFF)):
    for _, loff in read_dir(rsrc_raw + (noff & 0x7FFFFFFF)):
        drva, _ = struct.unpack_from('<II', data, rsrc_raw + loff)
        draw = rsrc_raw + (drva - rsrc_rva)
        _, _, cnt = struct.unpack_from('<HHH', data, draw)
        group_count = max(group_count, cnt)
assert group_count >= 5, f"Expected >=5 icon frames in {path}, got {group_count}"
print(f"Verified PE resources: RT_GROUP_ICON ({group_count} frames) + RT_VERSION present")
PYEOF

echo "[3/3] Installer ready:"
ls -lh "$OUT_FILE"
sha256sum "$OUT_FILE"
