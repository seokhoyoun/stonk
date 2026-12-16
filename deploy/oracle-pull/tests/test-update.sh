#!/usr/bin/env bash
# Local test for stonk-update.sh with a fake release bundle. No network,
# no systemctl. Run: bash tests/test-update.sh
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
case "$(uname -m)" in x86_64) rid=linux-x64 ;; aarch64) rid=linux-arm64 ;; *) echo skip; exit 0 ;; esac

make_release() { # $1=tag
  local tag="$1" name="stonk-worker-$1-$rid"
  mkdir -p "$work/dl/$tag" "$work/bundle/$name"
  cat > "$work/bundle/$name/Stonk.Worker" <<EOF
#!/bin/sh
[ "\$1" = "--version" ] && echo "${tag#v}+deadbeefcafe"
EOF
  chmod +x "$work/bundle/$name/Stonk.Worker"
  printf '{"Kis":{"IsPaper":true,"DryRun":true}}\n' > "$work/bundle/$name/appsettings.json"
  printf 'version=%s\ntag=%s\ncommit=deadbeefcafe\nrid=%s\n' "${tag#v}" "$tag" "$rid" > "$work/bundle/$name/BUILD_INFO"
  tar -czf "$work/dl/$tag/$name.tar.gz" -C "$work/bundle" "$name"
  (cd "$work/dl/$tag" && sha256sum "$name.tar.gz" > "$name.tar.gz.sha256")
  printf '{"tag_name":"%s"}\n' "$tag" > "$work/latest.json"
  rm -rf "$work/bundle"
}

run_update() { # extra env via environment
  STONK_ROOT="$work/root" STONK_SKIP_SYSTEMCTL=1 \
  STONK_API_URL="file://$work/latest.json" \
  STONK_DOWNLOAD_BASE="file://$work/dl" \
  bash "$here/scripts/stonk-update.sh"
}

# 1. First install outside market hours (Wed 20:00 KST).
make_release v0.1.0
STONK_NOW_KST="2026-12-16 20:00" run_update
[ "$(readlink "$work/root/current")" = "releases/v0.1.0" ] || { echo "FAIL first install"; exit 1; }
echo "ok 1 first install"

# 2. Same version again: no-op.
out="$(STONK_NOW_KST="2026-12-16 20:10" run_update)"
case "$out" in *"already on v0.1.0"*) echo "ok 2 no-op" ;; *) echo "FAIL no-op: $out"; exit 1 ;; esac

# 3. Newer release during market hours (Thu 10:00 KST): deferred.
make_release v0.2.0
out="$(STONK_NOW_KST="2026-12-17 10:00" run_update)"
[ "$(readlink "$work/root/current")" = "releases/v0.1.0" ] || { echo "FAIL market defer"; exit 1; }
case "$out" in *deferring*) echo "ok 3 market-hours defer" ;; *) echo "FAIL defer msg: $out"; exit 1 ;; esac

# 4. Same release after close: swaps.
STONK_NOW_KST="2026-12-17 16:00" run_update
[ "$(readlink "$work/root/current")" = "releases/v0.2.0" ] || { echo "FAIL after-close swap"; exit 1; }
echo "ok 4 after-close swap"

# 5. Corrupt bundle: checksum refusal, current untouched.
make_release v0.3.0
printf 'tampered' >> "$work/dl/v0.3.0/stonk-worker-v0.3.0-$rid.tar.gz"
if STONK_NOW_KST="2026-12-17 20:00" run_update 2>/dev/null; then echo "FAIL checksum"; exit 1; fi
[ "$(readlink "$work/root/current")" = "releases/v0.2.0" ] || { echo "FAIL checksum untouched"; exit 1; }
echo "ok 5 checksum refusal"

echo "all tests passed"
