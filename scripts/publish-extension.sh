#!/usr/bin/env bash
# Publish an extension archive (icon-pack / native-tool) to public ra1nzzz/TaoView-RC prerelease tag `extensions`
# without affecting /releases/latest (which must always point to the newest TaoView app release).
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RC_REPO="ra1nzzz/TaoView-RC"
EXT_TAG="extensions"
GH_EXE="/mnt/c/Users/HX-YT/.local/bin/gh.exe"

if [[ $# -lt 1 || -z "${1:-}" ]]; then
  echo "Usage: $0 <extension-zip-path>" >&2
  echo "Example: $0 release/extensions/TaoView-Ext-gemini-glass-1.0.0.zip" >&2
  exit 2
fi

ZIP_PATH="$1"
if [[ ! -f "$ZIP_PATH" ]]; then
  ZIP_PATH="$REPO_DIR/$1"
fi
if [[ ! -f "$ZIP_PATH" ]]; then
  echo "ERROR: Extension archive not found: $1" >&2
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

WORK_DIR="$(mktemp -d /tmp/taoview_ext_pub.XXXXXX)"
trap 'rm -rf "$WORK_DIR"' EXIT

ASSET_NAME="$(basename "$ZIP_PATH")"
SHA256="$(sha256sum "$ZIP_PATH" | awk '{print $1}')"
SIZE_BYTES="$(stat -c '%s' "$ZIP_PATH")"

WIN_WORK="$(wslpath -w "$WORK_DIR")"
WIN_ZIP="$(wslpath -w "$ZIP_PATH")"

if ! "$GH_EXE" release view "$EXT_TAG" --repo "$RC_REPO" </dev/null >/dev/null 2>&1; then
  echo "Creating prerelease '$EXT_TAG' on $RC_REPO..."
  NOTES_FILE="$WORK_DIR/EXT_RELEASE_NOTES.md"
  cat > "$NOTES_FILE" << 'EOF'
## TaoView 扩展与图标包分发仓库

本 Release 仅用于按需分发 **TaoView 图标包与原生扩展工具**（`prerelease: true`，不会干扰客户端 `/releases/latest` 自动更新检测）。
- 请在 **TaoView 设置中心 → 扩展与图标包** 中启用或下载，支持复用便签 GitHub 加速通道与 SHA-256 完整性校验。
EOF
  WIN_NOTES="$(wslpath -w "$NOTES_FILE")"
  "$GH_EXE" release create "$EXT_TAG" \
    --repo "$RC_REPO" \
    --target main \
    --prerelease \
    --title "TaoView Extensions & Icon Packs" \
    --notes-file "$WIN_NOTES" </dev/null
fi

# Download existing catalog & checksums if present so other published extensions are preserved
"$GH_EXE" release download "$EXT_TAG" --repo "$RC_REPO" --pattern "extensions-catalog.json" --dir "$WIN_WORK" </dev/null >/dev/null 2>&1 || true
"$GH_EXE" release download "$EXT_TAG" --repo "$RC_REPO" --pattern "SHA256SUMS.txt" --dir "$WIN_WORK" </dev/null >/dev/null 2>&1 || true

CATALOG_PATH="$WORK_DIR/extensions-catalog.json"
SUMS_PATH="$WORK_DIR/SHA256SUMS.txt"

python3 - "$ZIP_PATH" "$ASSET_NAME" "$SIZE_BYTES" "$SHA256" "$CATALOG_PATH" "$SUMS_PATH" << 'PYEOF'
import datetime, json, os, sys, zipfile

zip_path, asset_name, size_bytes, sha256, cat_path, sums_path = sys.argv[1:7]
size_bytes = int(size_bytes)

with zipfile.ZipFile(zip_path, "r") as zf:
    names = {n.replace("\\", "/").lstrip("/"): n for n in zf.namelist()}
    ext_key = next((k for k in names if k.lower() == "extension.json"), None)
    if ext_key is None:
        ext_key = next((k for k in names if k.lower().endswith("/extension.json") and k.count("/") == 1), None)
    if ext_key is None:
        raise SystemExit("ERROR: extension.json missing from zip archive")
    ext_meta = json.loads(zf.read(names[ext_key]).decode("utf-8-sig"))

    prefix = ext_key[:-len("extension.json")]
    icon_count = 0
    if ext_meta.get("kind", "icon-pack") == "icon-pack":
        man_rel = (ext_meta.get("iconPackManifestPath") or "manifest.json").replace("\\", "/").lstrip("/")
        man_key = prefix + man_rel
        if man_key in names:
            man = json.loads(zf.read(names[man_key]).decode("utf-8-sig"))
            icon_count = len(man.get("rules") or [])

catalog = {"schemaVersion": 1, "updatedAtUtc": "", "extensions": []}
if os.path.exists(cat_path):
    try:
        with open(cat_path, "r", encoding="utf-8-sig") as f:
            loaded = json.load(f)
            if isinstance(loaded, dict) and isinstance(loaded.get("extensions"), list):
                catalog = loaded
    except Exception:
        pass

entry = {
    "id": ext_meta["id"],
    "kind": ext_meta.get("kind", "icon-pack"),
    "name": ext_meta.get("name", ext_meta["id"]),
    "version": ext_meta.get("version", "1.0.0"),
    "author": ext_meta.get("author", ""),
    "description": ext_meta.get("description", ""),
    "minAppVersion": ext_meta.get("minAppVersion", "2.4.14"),
    "arch": ext_meta.get("arch", "any"),
    "capabilities": ext_meta.get("capabilities", []),
    "assetName": asset_name,
    "sizeBytes": size_bytes,
    "sha256": sha256.lower(),
    "iconCount": icon_count,
}

existing = [e for e in catalog.get("extensions", []) if str(e.get("id", "")).lower() != str(entry["id"]).lower()]
existing.append(entry)
catalog["schemaVersion"] = 1
catalog["updatedAtUtc"] = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
catalog["extensions"] = sorted(existing, key=lambda x: (x.get("kind", ""), x.get("id", "")))

with open(cat_path, "w", encoding="utf-8") as f:
    json.dump(catalog, f, ensure_ascii=False, indent=2)
    f.write("\n")

sums = {}
if os.path.exists(sums_path):
    with open(sums_path, "r", encoding="utf-8-sig") as f:
        for line in f:
            parts = line.strip().split(None, 1)
            if len(parts) == 2 and len(parts[0]) == 64:
                sums[parts[1].lstrip("*")] = parts[0].lower()
sums[asset_name] = sha256.lower()

with open(sums_path, "w", encoding="utf-8") as f:
    for fname in sorted(sums):
        f.write(f"{sums[fname]}  {fname}\n")
PYEOF

WIN_CAT="$(wslpath -w "$CATALOG_PATH")"
WIN_SUMS="$(wslpath -w "$SUMS_PATH")"

echo "Uploading $ASSET_NAME, extensions-catalog.json, and SHA256SUMS.txt to $RC_REPO ($EXT_TAG)..."
"$GH_EXE" release upload "$EXT_TAG" --repo "$RC_REPO" --clobber "$WIN_ZIP" "$WIN_CAT" "$WIN_SUMS" </dev/null

echo "Verifying live GitHub Releases API..."
curl -fsSL "https://api.github.com/repos/${RC_REPO}/releases/tags/${EXT_TAG}" | python3 -c '
import sys, json
d = json.load(sys.stdin)
print("ext_tag:", d.get("tag_name"), "draft:", d.get("draft"), "prerelease:", d.get("prerelease"))
for a in d.get("assets", []):
    print("ext_asset:", a.get("name"), a.get("size"))
'
curl -fsSL "https://api.github.com/repos/${RC_REPO}/releases/latest" | python3 -c '
import sys, json
d = json.load(sys.stdin)
print("app_latest_tag:", d.get("tag_name"), "draft:", d.get("draft"), "prerelease:", d.get("prerelease"))
'
