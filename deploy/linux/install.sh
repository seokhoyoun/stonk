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
# Running it again is safe: it never overwrites /etc/stonk/stonk.env or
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
for tool in curl tar gzip sha256sum python3 flock systemctl systemd-run journalctl timeout useradd install; do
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

install -d -m 0755 -o root -g root /opt/stonk /opt/stonk/releases
install -d -m 0700 -o root -g root /var/lib/stonk-updater
install -d -m 0700 -o root -g root /etc/stonk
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

install -m 0755 -o root -g root "$src/stonk-update" /usr/local/bin/stonk-update
for unit in stonk-worker.service stonk-update.service stonk-update.timer; do
  install -m 0644 -o root -g root "$src/$unit" "/etc/systemd/system/$unit"
done
systemctl daemon-reload
echo "installed /usr/local/bin/stonk-update and the systemd units (nothing enabled or started)"

if [ "$fetch" = true ]; then
  /usr/local/bin/stonk-update check
fi

cat <<'EOF'

Next steps (by hand):
  1. sudoedit /etc/stonk/stonk.env           # fill in the KIS keys and account
  2. systemctl enable --now stonk-worker      # start the worker
  3. journalctl -u stonk-worker -n 50         # check Version, Mode and DryRun
  4. systemctl enable --now stonk-update.timer   # turn on automatic updates
EOF
