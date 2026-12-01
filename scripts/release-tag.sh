#!/usr/bin/env bash
# Bump TaoView version, run Release build + MagicCoreSelfTest gate, commit and create annotated vX.Y.Z tag.
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CSPROJ="$REPO_DIR/src/TaoView/TaoView.csproj"

PUSH_FLAG=0
SKIP_TESTS=0
RAW_VERSION=""

for arg in "$@"; do
  case "$arg" in
    --push) PUSH_FLAG=1 ;;
    --skip-tests) SKIP_TESTS=1 ;;
    -h|--help)
      echo "Usage: $0 <version> [--push] [--skip-tests]"
      echo "Example: $0 2.3.1 --push"
      exit 0
      ;;
    -*)
      echo "Unknown option: $arg" >&2
      exit 2
      ;;
    *)
      if [[ -z "$RAW_VERSION" ]]; then
        RAW_VERSION="$arg"
      else
        echo "Unexpected argument: $arg" >&2
        exit 2
      fi
      ;;
  esac
done

if [[ -z "$RAW_VERSION" ]]; then
  echo "Usage: $0 <version> [--push] [--skip-tests]" >&2
  exit 2
fi

VERSION="${RAW_VERSION#v}"
VERSION="${VERSION#V}"
if [[ ! "$VERSION" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)([-.][0-9A-Za-z.]+)?$ ]]; then
  echo "ERROR: Invalid semantic version '$RAW_VERSION'. Expected X.Y.Z or vX.Y.Z" >&2
  exit 2
fi

ASM_VER="${BASH_REMATCH[1]}.${BASH_REMATCH[2]}.${BASH_REMATCH[3]}.0"
TAG_NAME="v${VERSION}"

cd "$REPO_DIR"

if ! git diff --quiet || ! git diff --cached --quiet; then
  echo "ERROR: Working tree has uncommitted changes. Commit or stash them before tagging a release." >&2
  exit 1
fi

if git rev-parse -q --verify "refs/tags/${TAG_NAME}" >/dev/null; then
  echo "ERROR: Tag '${TAG_NAME}' already exists locally." >&2
  exit 1
fi

if git ls-remote --exit-code --tags origin "refs/tags/${TAG_NAME}" >/dev/null 2>&1; then
  echo "ERROR: Tag '${TAG_NAME}' already exists on origin." >&2
  exit 1
fi

echo "[1/4] Updating TaoView.csproj to Version=${VERSION} (Assembly/File=${ASM_VER})..."
python3 - "$CSPROJ" "$VERSION" "$ASM_VER" << 'PYEOF'
import re, sys
path, ver, asm = sys.argv[1], sys.argv[2], sys.argv[3]
with open(path, "r", encoding="utf-8") as f:
    text = f.read()
text, n1 = re.subn(r"<Version>[^<]+</Version>", f"<Version>{ver}</Version>", text, count=1)
text, n2 = re.subn(r"<AssemblyVersion>[^<]+</AssemblyVersion>", f"<AssemblyVersion>{asm}</AssemblyVersion>", text, count=1)
text, n3 = re.subn(r"<FileVersion>[^<]+</FileVersion>", f"<FileVersion>{asm}</FileVersion>", text, count=1)
assert n1 == 1 and n2 == 1 and n3 == 1, "Expected Version/AssemblyVersion/FileVersion tags in TaoView.csproj"
with open(path, "w", encoding="utf-8") as f:
    f.write(text)
PYEOF

if [[ "$SKIP_TESTS" -eq 0 ]]; then
  echo "[2/4] Running Release build & MagicCoreSelfTest gate..."
  WIN_REPO="$(wslpath -w "$REPO_DIR")"
  powershell.exe -NoProfile -Command "
    \$ErrorActionPreference = 'Stop'
    \$env:DOTNET_ROOT = \"\$env:USERPROFILE\.dotnet\"
    \$env:PATH = \"\$env:DOTNET_ROOT;\$env:PATH\"
    dotnet build \"$WIN_REPO\\TaoView.sln\" -c Release
    dotnet run --project \"$WIN_REPO\\tests\\MagicCoreSelfTest\\MagicCoreSelfTest.csproj\" -c Release --no-build
  "
else
  echo "[2/4] Skipping tests (--skip-tests)."
fi

echo "[3/4] Committing version bump & creating annotated tag ${TAG_NAME}..."
if ! git diff --quiet -- "$CSPROJ"; then
  git add "$CSPROJ"
  git commit -m "release: ${TAG_NAME}"
fi
git tag -a "$TAG_NAME" -m "TaoView ${TAG_NAME}"

if [[ "$PUSH_FLAG" -eq 1 ]]; then
  echo "[4/4] Pushing commit and tag ${TAG_NAME} to origin..."
  git push origin HEAD --follow-tags
  echo "Done. GitHub Actions release workflow triggered for ${TAG_NAME}."
else
  echo "[4/4] Created local tag ${TAG_NAME}. Push to trigger GitHub Release:"
  echo "  git push origin HEAD --follow-tags"
fi
