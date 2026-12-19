#!/usr/bin/env bash
# Install the Stonk worker and its updater on a Linux server with systemd.
#
#   sudo deploy/linux/install.sh [--no-fetch]
#
# Creates the stonk account and folders, installs stonk-update and the systemd
# units, puts an empty /etc/stonk/stonk.env (0600) in place if there is none,
# and downloads the latest release (unless --no-fetch). It enables and starts
# nothing: fill in /etc/stonk/stonk.env, then start the worker and the timer
# by hand (see docs/server-setup.md).
#
# It also installs the price-data upload (stonk-data-sync, docs/data-sync.md):
# the stonk-sync account, /etc/stonk-sync/sync.env and the unit and timer. The
# timer stays off until sync.env names a remote and the rclone login exists;
# only then does this script enable it.
#
# The same account fetches the recipe the research machine publishes
# (stonk-recipe-fetch, docs/recipes.md) into /var/lib/stonk/recipes, a folder it
# owns and the worker can only read. Its timer goes on under the same condition.
#
# It also installs the fetch of the list of missing minute bars
# (stonk-bar-request-fetch, docs/bar-request-format.md) into
# /var/lib/stonk/bar-requests, the same way. This script never turns its timer
# on: a person does, once (systemctl enable --now stonk-bar-request-fetch.timer).
#
# And the status publisher for the dashboard (stonk-status-publish,
# docs/dashboard.md): the stonk-status account, /etc/stonk-status/status.env (the
# GitHub token for the status repository, nowhere else) and its unit and timer.
# Its timer stays off until status.env names the repository and a token.
#
# And the magic-formula screen (stonk-magic-formula, docs/magic-formula.md): the
# stonk-screener account, which writes the feed the worker reads through the
# stonk-feed group, and its unit and timer. This script never turns that timer
# on: a person does, once (systemctl enable --now stonk-magic-formula.timer).
# Its reports are uploaded by stonk-magic-formula-upload (the stonk-sync
# account and rclone login), whose timer goes on with stonk-data-sync's.
#
# Running it again is safe: it never overwrites /etc/stonk/stonk.env,
# /etc/stonk-sync/sync.env, /etc/stonk-status/status.env or
# /etc/stonk-updater/updater.conf, and it does not touch installed releases.
set -euo pipefail

fetch=true
case "${1:-}" in
  "") ;;
  --no-fetch) fetch=false ;;
  *)
    echo "usage: $0 [--no-fetch]" >&2
    exit 2
    ;;
esac

src="$(cd "$(dirname "$0")" && pwd)"

if [ "$(id -u)" != 0 ]; then
  echo "error: run as root (sudo $0)" >&2
  exit 1
fi
if [ ! -d /run/systemd/system ]; then
  echo "error: systemd is not running on this machine" >&2
  exit 1
fi

missing=()
for tool in curl tar gzip sha256sum python3 flock systemctl systemd-run journalctl timeout useradd groupadd getent install; do
  command -v "$tool" >/dev/null 2>&1 || missing+=("$tool")
done
if [ "${#missing[@]}" -gt 0 ]; then
  echo "error: missing tools: ${missing[*]} (see docs/server-setup.md for the packages)" >&2
  exit 1
fi
if [ ! -e /usr/share/zoneinfo/Asia/Seoul ]; then
  echo "error: timezone data is missing (install tzdata)" >&2
  exit 1
fi

case "$(uname -m)" in
  x86_64 | amd64 | aarch64 | arm64) ;;
  *)
    echo "error: unsupported architecture $(uname -m)" >&2
    exit 1
    ;;
esac

nologin="$(command -v nologin || echo /usr/sbin/nologin)"
if ! id stonk >/dev/null 2>&1; then
  useradd --system --user-group --no-create-home --home-dir /nonexistent --shell "$nologin" stonk
  echo "created user stonk"
fi

# The price-data upload runs as its own account. It reads the worker's outbox
# through the stonk group (given only to its unit, SupplementaryGroups=stonk).
if ! id stonk-sync >/dev/null 2>&1; then
  useradd --system --user-group --no-create-home --home-dir /nonexistent --shell "$nologin" stonk-sync
  echo "created user stonk-sync (uploads the price archives, docs/data-sync.md)"
fi

# The status publisher runs as its own account too. It reads the worker's status
# folder through the stonk group (given only to its unit), and holds the token
# for the status repository, which the worker never sees.
if ! id stonk-status >/dev/null 2>&1; then
  useradd --system --user-group --no-create-home --home-dir /nonexistent --shell "$nologin" stonk-status
  echo "created user stonk-status (publishes the encrypted status file, docs/dashboard.md)"
fi

if ! getent group stonk-feed >/dev/null 2>&1; then
  groupadd --system stonk-feed
  echo "created group stonk-feed (writes the magic-formula feed)"
fi

# The magic-formula screen runs as its own account. It writes the feed through
# the stonk-feed group (given only to its unit, SupplementaryGroups=stonk-feed)
# and never sees the worker's settings. It needs no secret.
if ! id stonk-screener >/dev/null 2>&1; then
  useradd --system --user-group --no-create-home --home-dir /nonexistent --shell "$nologin" stonk-screener
  echo "created user stonk-screener (collects, ranks and publishes the magic-formula feed, docs/magic-formula.md)"
fi

install -d -m 0755 -o root -g root /opt/stonk /opt/stonk/releases
# Magic-formula feed: the worker only reads it; stonk-magic-formula writes it.
#   /var/lib/stonk/feeds/magic-formula  root:stonk-feed 2775
# - Members of stonk-feed (the screener's unit, not the worker) can write;
#   setgid keeps new files in that group.
# - The worker (stonk, not in stonk-feed) reads through the "other" bits. The
#   feed is not secret, and the worker cannot change its own input. Its unit
#   also mounts everything read-only (ProtectSystem=strict).
install -d -m 0755 -o root -g root /var/lib/stonk /var/lib/stonk/feeds
install -d -m 2775 -o root -g stonk-feed /var/lib/stonk/feeds/magic-formula
# Recipes: stonk-recipe-fetch (as stonk-sync) writes them; the worker (stonk,
# through the "other" bits) only reads them. Its unit also mounts everything
# read-only (ProtectSystem=strict), and a recipe is applied only while DryRun is on.
install -d -m 0755 -o stonk-sync -g stonk-sync /var/lib/stonk/recipes
# Lists of missing minute bars: stonk-bar-request-fetch (as stonk-sync) writes
# them; the worker (stonk) can only read them, and does not yet.
install -d -m 0755 -o stonk-sync -g stonk-sync /var/lib/stonk/bar-requests
# Price adjustment factor table: stonk-adjustments-fetch (as stonk-sync) writes
# it; the worker (stonk) can only read it (docs/price-adjustment-format.md).
install -d -m 0755 -o stonk-sync -g stonk-sync /var/lib/stonk/adjustments
# Upload receipts: stonk-data-sync (as stonk-sync) writes which archives it has
# checked on the remote; the worker (stonk, through the "other" bits) only reads
# them, and frees a recorded day from this server only once its archive is listed
# (docs/data-sync.md). The upload unit still cannot read the worker's other files.
install -d -m 0755 -o stonk-sync -g stonk-sync /var/lib/stonk/sync-receipts
install -d -m 0700 -o root -g root /var/lib/stonk-updater
install -d -m 0755 -o root -g root /etc/stonk-sync
# rclone's config (the Google login) and its token refreshes: stonk-sync only.
install -d -m 0700 -o stonk-sync -g stonk-sync /var/lib/stonk-sync
install -d -m 0700 -o root -g root /etc/stonk
install -d -m 0755 -o root -g root /etc/stonk-status
install -d -m 0755 -o root -g root /etc/stonk-updater

if [ ! -e /etc/stonk/stonk.env ]; then
  install -m 0600 -o root -g root "$src/stonk.env.template" /etc/stonk/stonk.env
  echo "created /etc/stonk/stonk.env (empty; fill in the keys by hand)"
else
  echo "kept existing /etc/stonk/stonk.env"
fi
if [ ! -e /etc/stonk-updater/updater.conf ]; then
  install -m 0644 -o root -g root "$src/updater.conf" /etc/stonk-updater/updater.conf
  echo "created /etc/stonk-updater/updater.conf"
else
  echo "kept existing /etc/stonk-updater/updater.conf"
fi

if [ ! -e /etc/stonk-sync/sync.env ]; then
  install -m 0600 -o root -g root "$src/sync.env.template" /etc/stonk-sync/sync.env
  echo "created /etc/stonk-sync/sync.env (no remote yet: nothing is uploaded)"
else
  echo "kept existing /etc/stonk-sync/sync.env"
fi

if [ ! -e /etc/stonk-status/status.env ]; then
  install -m 0600 -o root -g root "$src/status.env.template" /etc/stonk-status/status.env
  echo "created /etc/stonk-status/status.env (no repository or token yet: nothing is published)"
else
  echo "kept existing /etc/stonk-status/status.env"
fi

install -m 0755 -o root -g root "$src/stonk-update" /usr/local/bin/stonk-update
install -m 0755 -o root -g root "$src/stonk-data-sync" /usr/local/bin/stonk-data-sync
install -m 0755 -o root -g root "$src/stonk-recipe-fetch" /usr/local/bin/stonk-recipe-fetch
install -m 0755 -o root -g root "$src/stonk-bar-request-fetch" /usr/local/bin/stonk-bar-request-fetch
install -m 0755 -o root -g root "$src/stonk-adjustments-fetch" /usr/local/bin/stonk-adjustments-fetch
install -m 0755 -o root -g root "$src/stonk-status-publish" /usr/local/bin/stonk-status-publish
install -m 0755 -o root -g root "$src/stonk-magic-formula-upload" /usr/local/bin/stonk-magic-formula-upload
for unit in stonk-worker.service stonk-update.service stonk-update.timer stonk-data-sync.service stonk-data-sync.timer \
  stonk-recipe-fetch.service stonk-recipe-fetch.timer stonk-bar-request-fetch.service stonk-bar-request-fetch.timer \
  stonk-adjustments-fetch.service stonk-adjustments-fetch.timer \
  stonk-status-publish.service stonk-status-publish.timer \
  stonk-magic-formula.service stonk-magic-formula.timer stonk-magic-formula-upload.service stonk-magic-formula-upload.timer; do
  install -m 0644 -o root -g root "$src/$unit" "/etc/systemd/system/$unit"
done
systemctl daemon-reload
echo "installed /usr/local/bin/stonk-update, /usr/local/bin/stonk-data-sync, /usr/local/bin/stonk-recipe-fetch, /usr/local/bin/stonk-bar-request-fetch, /usr/local/bin/stonk-adjustments-fetch, /usr/local/bin/stonk-status-publish, /usr/local/bin/stonk-magic-formula-upload and the systemd units"

# The upload timer goes on only once a person has configured it; it never
# touches the worker either way.
# The same holds for the recipe fetch: it only ever replaces the recipe file with
# one the worker's own check accepts, and never touches the worker.
# The magic-formula report upload uses the same login; with no reports yet it
# only says so.
if grep -Eq '^STONK_SYNC_REMOTE=[A-Za-z0-9_]' /etc/stonk-sync/sync.env && [ -s /var/lib/stonk-sync/rclone.conf ]; then
  systemctl enable --now stonk-data-sync.timer stonk-recipe-fetch.timer stonk-magic-formula-upload.timer
  echo "enabled stonk-data-sync.timer, stonk-recipe-fetch.timer and stonk-magic-formula-upload.timer (sync.env names a remote and the rclone login exists)"
else
  echo "stonk-data-sync.timer, stonk-recipe-fetch.timer and stonk-magic-formula-upload.timer left off (no remote in /etc/stonk-sync/sync.env or no rclone login yet; docs/data-sync.md)"
fi

# The fetch of the list of missing minute bars is turned on only by a person
# (docs/bar-request-format.md); a re-install leaves it as it was.
if [ "$(systemctl is-enabled stonk-bar-request-fetch.timer 2>/dev/null || true)" = enabled ]; then
  echo "stonk-bar-request-fetch.timer is on (left as it was)"
else
  echo "stonk-bar-request-fetch.timer left off (turn it on by hand: docs/bar-request-format.md)"
fi

# The fetch of the price adjustment factor table is turned on only by a person
# (docs/price-adjustment-format.md); a re-install leaves it as it was.
if [ "$(systemctl is-enabled stonk-adjustments-fetch.timer 2>/dev/null || true)" = enabled ]; then
  echo "stonk-adjustments-fetch.timer is on (left as it was)"
else
  echo "stonk-adjustments-fetch.timer left off (turn it on by hand: docs/price-adjustment-format.md)"
fi

# The magic-formula screen replaces the feed the worker trades from, so it is
# only ever turned on by a person (docs/magic-formula.md).
if [ "$(systemctl is-enabled stonk-magic-formula.timer 2>/dev/null || true)" = enabled ]; then
  echo "stonk-magic-formula.timer is on (left as it was)"
else
  echo "stonk-magic-formula.timer left off (turn it on by hand: docs/magic-formula.md)"
fi

# The status publisher goes on only once status.env names the repository and a
# token. It never touches the worker either way.
if grep -Eq '^STONK_STATUS_REPO=[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+' /etc/stonk-status/status.env \
  && grep -Eq '^STONK_STATUS_TOKEN=[A-Za-z0-9_]' /etc/stonk-status/status.env; then
  systemctl enable --now stonk-status-publish.timer
  echo "enabled stonk-status-publish.timer (status.env names the status repository and a token)"
else
  echo "stonk-status-publish.timer left off (no repository or token in /etc/stonk-status/status.env yet; docs/dashboard.md)"
fi

if [ "$fetch" = true ]; then
  /usr/local/bin/stonk-update check
fi

cat <<'EOF'

Next steps (by hand):
  1. sudoedit /etc/stonk/stonk.env           # fill in the Toss keys (docs/server-setup.md)
  2. systemctl enable --now stonk-worker      # start the worker
  3. journalctl -u stonk-worker -n 50         # check Version, Mode and DryRun
  4. systemctl enable --now stonk-update.timer   # turn on automatic updates
  5. optional, price data to the research machine: docs/data-sync.md
  6. optional, recipes from the research machine (DryRun only): docs/recipes.md
  7. optional, the status dashboard (encrypted, on GitHub Pages): docs/dashboard.md
  8. optional, the magic-formula feed made on this server: docs/magic-formula.md
  9. optional, lists of missing minute bars from the research machine: docs/bar-request-format.md
  10. optional, price adjustment factor table from the research machine: docs/price-adjustment-format.md

If the worker was already running (this was a re-install): unit changes only
take effect when it restarts.
  systemctl restart stonk-worker             # outside market hours if you can
EOF
