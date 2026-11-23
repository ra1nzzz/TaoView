#!/usr/bin/env bash
# Shared environment loader and private temp-dir helper for TaoView remote ops scripts (WSL2).
# Reads optional untracked .deploy.env at repo root; explicit environment
# variables always take precedence.

taoview_load_env() {
  local repo_dir="${1:?missing repo_dir}"
  local env_file="$repo_dir/.deploy.env"
  if [[ -f "$env_file" ]]; then
    local line key val
    while IFS= read -r line || [[ -n "$line" ]]; do
      line="${line%$'\r'}"
      [[ -z "$line" || "$line" =~ ^[[:space:]]*# ]] && continue
      if [[ "$line" =~ ^[[:space:]]*([A-Z0-9_]+)=(.*)$ ]]; then
        key="${BASH_REMATCH[1]}"
        val="${BASH_REMATCH[2]}"
        if [[ "$val" =~ ^\"(.*)\"$ ]]; then
          val="${BASH_REMATCH[1]}"
        elif [[ "$val" =~ ^\'(.*)\'$ ]]; then
          val="${BASH_REMATCH[1]}"
        fi
        if [[ -z "${!key+x}" ]]; then
          printf -v "$key" '%s' "$val"
        fi
      fi
    done < "$env_file"
  fi

  : "${TAOVIEW_HOST:?Set TAOVIEW_HOST or copy scripts/.deploy.env.example to .deploy.env}"
  : "${TAOVIEW_USER:?Set TAOVIEW_USER or copy scripts/.deploy.env.example to .deploy.env}"

  REMOTE_HOST="$TAOVIEW_HOST"
  REMOTE_USER="$TAOVIEW_USER"
  REMOTE_PORT="${TAOVIEW_PORT:-22}"
  SSH_KEY_SRC="${TAOVIEW_SSH_KEY:-$HOME/.ssh/id_ed25519}"
  REMOTE_INSTALL_DIR="${TAOVIEW_INSTALL_DIR:-D:\\Programs\\TaoView}"
  REMOTE_BACKUP_DIR="${TAOVIEW_BACKUP_DIR:-D:\\TaoView\\Backup}"
  REMOTE_BACKUP_SCP="${REMOTE_BACKUP_DIR//\\//}"
  PROTECT_PROCESS="${TAOVIEW_PROTECT_PROCESS:-}"

  if [[ ! -f "$SSH_KEY_SRC" ]]; then
    echo "ERROR: SSH private key not found: $SSH_KEY_SRC (set TAOVIEW_SSH_KEY or update .deploy.env)" >&2
    exit 1
  fi
}

# Create a 0700 private working directory and copy the SSH key with 0600 permissions (no TOCTOU window).
taoview_init_tmp() {
  TMP_DIR="$(umask 077 && mktemp -d /tmp/taoview_ops.XXXXXX)"
  TMP_KEY="$TMP_DIR/id_ssh"
  (umask 077 && cp "$SSH_KEY_SRC" "$TMP_KEY")
  chmod 600 "$TMP_KEY"
}
