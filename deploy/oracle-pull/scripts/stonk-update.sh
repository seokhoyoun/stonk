#!/usr/bin/env bash
# stonk-update.sh — pull-based deploy for the stonk worker.
#
# GitHub Actions only publishes a Release (see docs/release.md in the repo).
# This script runs on the server (systemd timer, every 10 minutes), checks
# the latest release, and swaps it in when it is newer. No inbound port, no
# SSH key in GitHub, no server address needed by Actions.
#
# Safety rules:
#   - Never swap during Korean market hours (Mon-Fri 08:50-15:40 KST,
#     a buffer around the 09:00-15:30 session). The timer retries later.
#     Override once with STONK_FORCE=1 (first install / emergencies).
#   - Verify the bundle's .sha256 before touching anything.
#   - Extract into a fresh version folder; never unpack over the running one.
#   - Check `./Stonk.Worker --version` matches the release before swapping.
#   - After swapping + restarting, if the service is not active, roll the
#     `current` symlink back to the previous version and restart it.
#   - Keep the newest 3 version folders (never delete current/previous).
#
# Layout (docs/release.md):
#   /opt/stonk/releases/v1.2.3/   extracted bundle, one folder per version
#   /opt/stonk/current -> releases/v1.2.3
#   /etc/stonk/stonk.env          secrets + server settings (mode 600)
#
# Test hooks (not used in production): STONK_ROOT, STONK_API_URL,
# STONK_DOWNLOAD_BASE, STONK_SKIP_SYSTEMCTL=1, STONK_NOW_KST="YYYY-MM-DD HH:MM".
set -euo pipefail

REPO="${STONK_REPO:-seokhoyoun/stonk}"
ROOT="${STONK_ROOT:-/opt/stonk}"
RELEASES_DIR="$ROOT/releases"
CURRENT_LINK="$ROOT/current"
API_URL="${STONK_API_URL:-https://api.github.com/repos/$REPO/releases/latest}"
DOWNLOAD_BASE="${STONK_DOWNLOAD_BASE:-https://github.com/$REPO/releases/download}"
KEEP="${STONK_KEEP_RELEASES:-3}"
SERVICE="${STONK_SERVICE:-stonk.service}"

log() { printf '[stonk-update] %s\n' "$*"; }

# --- single instance ---------------------------------------------------------
mkdir -p "$RELEASES_DIR"
exec 9>"$ROOT/.update.lock"
if ! flock -n 9; then
  log "another update is already running; skipping"
  exit 0
fi

# --- market-hours guard ------------------------------------------------------
now_kst() {
  if [ -n "${STONK_NOW_KST:-}" ]; then printf '%s' "$STONK_NOW_KST";
  else TZ=Asia/Seoul date '+%Y-%m-%d %H:%M'; fi
}
in_market_hours() {
  local stamp dow hm
  stamp="$(now_kst)"
  dow="$(TZ=Asia/Seoul date -d "$stamp" '+%u')"   # 1=Mon .. 7=Sun
  hm="$(TZ=Asia/Seoul date -d "$stamp" '+%H%M')"
  [ "$dow" -le 5 ] && [ "$hm" -ge 0850 ] && [ "$hm" -le 1540 ]
}

# --- latest release tag ------------------------------------------------------
# The repo is public, so no token is needed on the server. If it ever goes
# private, set STONK_GITHUB_TOKEN in /etc/stonk/stonk-update.env.
auth_args=()
[ -n "${STONK_GITHUB_TOKEN:-}" ] && auth_args=(-H "Authorization: Bearer $STONK_GITHUB_TOKEN")

latest_json="$(curl -fsSL --retry 3 --max-time 30 \
  -H 'Accept: application/vnd.github+json' "${auth_args[@]}" "$API_URL")" || {
  log "could not reach GitHub releases API; will retry on next timer tick"
  exit 0
}
tag="$(printf '%s' "$latest_json" | sed -n 's/.*"tag_name"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' | head -n1)"
if [ -z "$tag" ]; then
  log "no release found yet (tag a v* release on main first); nothing to do"
  exit 0
fi
case "$tag" in
  v[0-9]*.[0-9]*.[0-9]*) ;;
  *) log "unexpected tag '$tag'; refusing"; exit 1 ;;
esac
version="${tag#v}"

current_tag=""
if [ -f "$CURRENT_LINK/BUILD_INFO" ]; then
  current_tag="$(sed -n 's/^tag=//p' "$CURRENT_LINK/BUILD_INFO" | head -n1)"
fi
if [ "$tag" = "$current_tag" ]; then
  log "already on $tag; nothing to do"
  exit 0
fi
log "new release $tag (current: ${current_tag:-none})"

if [ "${STONK_FORCE:-0}" != "1" ] && in_market_hours; then
  log "market hours (KST $(now_kst)); deferring swap until after close"
  exit 0
fi

# --- download + verify -------------------------------------------------------
case "$(uname -m)" in
  x86_64) rid="linux-x64" ;;
  aarch64) rid="linux-arm64" ;;
  *) log "unsupported architecture $(uname -m)"; exit 1 ;;
esac
name="stonk-worker-${tag}-${rid}"
tmp="$(mktemp -d "$ROOT/.download.XXXXXX")"
trap 'rm -rf "$tmp"' EXIT

curl -fsSL --retry 3 --max-time 300 "${auth_args[@]}" \
  -o "$tmp/$name.tar.gz" "$DOWNLOAD_BASE/$tag/$name.tar.gz"
curl -fsSL --retry 3 --max-time 60 "${auth_args[@]}" \
  -o "$tmp/$name.tar.gz.sha256" "$DOWNLOAD_BASE/$tag/$name.tar.gz.sha256"
(cd "$tmp" && sha256sum --check "$name.tar.gz.sha256" >/dev/null) || {
  log "checksum mismatch for $name.tar.gz; refusing to install"
  exit 1
}
log "checksum verified for $name.tar.gz"

# --- extract into a fresh version folder ------------------------------------
dest="$RELEASES_DIR/$tag"
if [ ! -x "$dest/Stonk.Worker" ]; then
  stage="$tmp/stage"
  mkdir -p "$stage"
  tar -xzf "$tmp/$name.tar.gz" -C "$stage"
  [ -x "$stage/$name/Stonk.Worker" ] || { log "bundle layout unexpected"; exit 1; }
  rm -rf "$dest.tmp"
  mv "$stage/$name" "$dest.tmp"
  chmod 0755 "$dest.tmp/Stonk.Worker"
  rm -rf "$dest"
  mv "$dest.tmp" "$dest"
fi

# The binary must report the version we think we downloaded.
reported="$("$dest/Stonk.Worker" --version)"
case "$reported" in
  "$version"+*) ;;
  *) log "--version reported '$reported', expected '$version+<commit>'; refusing"; exit 1 ;;
esac
log "binary reports $reported"

# --- swap + restart, roll back on failure ------------------------------------
previous=""
[ -L "$CURRENT_LINK" ] && previous="$(readlink "$CURRENT_LINK")"

swap_to() { ln -sfn "$1" "$CURRENT_LINK.tmp" && mv -Tf "$CURRENT_LINK.tmp" "$CURRENT_LINK"; }
restart_service() {
  [ "${STONK_SKIP_SYSTEMCTL:-0}" = "1" ] && return 0
  systemctl restart "$SERVICE"
}
service_active() {
  [ "${STONK_SKIP_SYSTEMCTL:-0}" = "1" ] && return 0
  systemctl is-active --quiet "$SERVICE"
}

swap_to "releases/$tag"
if ! restart_service || { [ "${STONK_SKIP_SYSTEMCTL:-0}" = "1" ] || sleep 5; ! service_active; }; then
  log "service did not come up on $tag; rolling back"
  if [ -n "$previous" ]; then
    swap_to "$previous"
    restart_service || true
    log "rolled back to $previous"
  else
    rm -f "$CURRENT_LINK"
    log "no previous version to roll back to"
  fi
  exit 1
fi
log "now running $tag"

# --- prune old versions (keep newest $KEEP, never current/previous) ----------
count=0
for dir in $(ls -1dt "$RELEASES_DIR"/v* 2>/dev/null); do
  count=$((count + 1))
  base="$(basename "$dir")"
  if [ "$count" -gt "$KEEP" ] && [ "releases/$base" != "releases/$tag" ] \
     && [ "releases/$base" != "$previous" ]; then
    rm -rf "$dir"
    log "pruned old release $base"
  fi
done
