#!/usr/bin/env bash
# install.sh — one-time setup on the Oracle server. Run as root:
#   sudo bash install.sh
# Idempotent: safe to re-run. It does NOT start trading with real keys;
# /etc/stonk/stonk.env is created from the example only if missing, with
# paper + DryRun defaults and empty credentials.
set -euo pipefail
[ "$(id -u)" -eq 0 ] || { echo "run as root (sudo)"; exit 1; }
here="$(cd "$(dirname "$0")/.." && pwd)"

# Runtime deps for the self-contained bundle (docs/release.md): ICU + tzdata.
if ! ldconfig -p | grep -q 'libicu'; then
  apt-get update -qq && apt-get install -y -qq libicu-dev tzdata curl ca-certificates
fi

id stonk >/dev/null 2>&1 || useradd --system --home /opt/stonk --shell /usr/sbin/nologin stonk
install -d -o stonk -g stonk /opt/stonk/releases /var/lib/stonk/feeds/magic-formula
install -d -m 0755 /etc/stonk

install -m 0755 "$here/scripts/stonk-update.sh" /usr/local/bin/stonk-update.sh
install -m 0644 "$here/systemd/stonk.service" /etc/systemd/system/stonk.service
install -m 0644 "$here/systemd/stonk-update.service" /etc/systemd/system/stonk-update.service
install -m 0644 "$here/systemd/stonk-update.timer" /etc/systemd/system/stonk-update.timer

if [ ! -f /etc/stonk/stonk.env ]; then
  install -m 0600 "$here/stonk.env.example" /etc/stonk/stonk.env
  echo "created /etc/stonk/stonk.env (paper + DryRun, empty keys — edit on the server)"
else
  echo "/etc/stonk/stonk.env already exists; left untouched"
fi

systemctl daemon-reload
systemctl enable stonk-update.timer
# First install: fetch the latest release now, even if it is market hours
# (nothing is running yet, so there is nothing to disrupt).
STONK_FORCE=1 /usr/local/bin/stonk-update.sh || true
if [ -L /opt/stonk/current ]; then
  systemctl enable --now stonk.service
  systemctl start stonk-update.timer
  echo "stonk installed: $(readlink /opt/stonk/current)"
  /opt/stonk/current/Stonk.Worker --version || true
else
  systemctl start stonk-update.timer
  echo "no release published yet; the timer will install the first v* release when it appears"
fi
