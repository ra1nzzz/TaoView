#!/usr/bin/env bash
# Publish a built TaoView-Setup-<version>-win-x64.exe + SHA256SUMS.txt to public ra1nzzz/TaoView-RC Releases.
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RC_REPO="ra1nzzz/TaoView-RC"
GH_EXE="/mnt/c/Users/HX-YT/.local/bin/gh.exe"

if [[ $# -lt 1 || -z "${1:-}" ]]; then
  echo "Usage: $0 <version> [notes-file]" >&2
  echo "Example: $0 2.4.13" >&2
  exit 2
fi

VER="${1#v}"
VER="${VER#V}"
NOTES_FILE="${2:-}"
TAG="v${VER}"
ASSET_NAME="TaoView-Setup-${VER}-win-x64.exe"
EXE_PATH="$REPO_DIR/release/$ASSET_NAME"

if [[ ! -f "$EXE_PATH" ]]; then
  echo "ERROR: Installer not found: $EXE_PATH" >&2
  echo "Run: bash scripts/build-installer.sh \"$VER\" </dev/null" >&2
  exit 1
fi

if [[ ! -x "$GH_EXE" ]]; then
  if command -v gh >/dev/null 2>&1; then
    GH_EXE="$(command -v gh)"
  else
    echo "ERROR: gh CLI not found at $GH_EXE or PATH" >&2
    exit 1
  fi
fi

WORK_DIR="$(mktemp -d /tmp/taoview_rc_pub.XXXXXX)"
trap 'rm -rf "$WORK_DIR"' EXIT

SHA256="$(sha256sum "$EXE_PATH" | awk '{print $1}')"
SUMS_PATH="$WORK_DIR/SHA256SUMS.txt"
printf "%s  %s\n" "$SHA256" "$ASSET_NAME" > "$SUMS_PATH"

DEFAULT_NOTES="$WORK_DIR/RELEASE_NOTES.md"
if [[ -n "$NOTES_FILE" && -f "$NOTES_FILE" ]]; then
  cp "$NOTES_FILE" "$DEFAULT_NOTES"
else
  cat > "$DEFAULT_NOTES" << EOF
## TaoView ${TAG}

### 安装与自动更新
- 下载下方 \`${ASSET_NAME}\`（自包含 Windows 11 x64 安装包）运行即可安装或覆盖升级。
- 已安装用户可在 **设置中心 → 运行状态与关于 → 软件更新 → 检查更新** 一键自动校验升级。
- 文件校验（SHA-256）：\`${SHA256}\`
EOF
fi

WIN_EXE="$(wslpath -w "$EXE_PATH")"
WIN_SUMS="$(wslpath -w "$SUMS_PATH")"
WIN_NOTES="$(wslpath -w "$DEFAULT_NOTES")"

if "$GH_EXE" release view "$TAG" --repo "$RC_REPO" </dev/null >/dev/null 2>&1; then
  echo "Release $TAG already exists on $RC_REPO; uploading/clobbering assets..."
  "$GH_EXE" release upload "$TAG" --repo "$RC_REPO" --clobber "$WIN_EXE" "$WIN_SUMS" </dev/null
else
  echo "Creating public Release $TAG on $RC_REPO..."
  "$GH_EXE" release create "$TAG" \
    --repo "$RC_REPO" \
    --target main \
    --title "TaoView ${TAG}" \
    --notes-file "$WIN_NOTES" \
    "$WIN_EXE" \
    "$WIN_SUMS" </dev/null
fi

echo "Verifying live GitHub Releases API..."
curl -fsSL "https://api.github.com/repos/${RC_REPO}/releases/latest" | python3 -c '
import sys, json
d = json.load(sys.stdin)
print("latest_tag:", d.get("tag_name"), "draft:", d.get("draft"), "prerelease:", d.get("prerelease"))
for a in d.get("assets", []):
    print("asset:", a.get("name"), a.get("size"))
'
