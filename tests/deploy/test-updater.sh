#!/usr/bin/env bash
# Tests for deploy/linux/stonk-update, run on a Linux CI runner.
#
# The updater runs for real against:
#   - a local fake release server (fake_release_server.py on 127.0.0.1),
#   - fake systemctl/journalctl (tests/deploy/fakes) that "start" a fake
#     worker script and record its output as the journal,
#   - a temporary root folder instead of /opt/stonk and /var/lib/stonk-updater,
#   - a fixed clock (STONK_NOW) and a server timezone that is not Korea.
# Nothing here contacts GitHub or KIS, and no real worker is started.
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "$HERE/../.." && pwd)"
UPDATER="$REPO_ROOT/deploy/linux/stonk-update"
FAKES="$HERE/fakes"
RID=linux-x64

WORK="$(mktemp -d)"
SERVER_PID=""
HOLDER_PID=""
cleanup() {
  if [ -n "$HOLDER_PID" ]; then kill "$HOLDER_PID" 2>/dev/null || true; fi
  if [ -n "$SERVER_PID" ]; then kill "$SERVER_PID" 2>/dev/null || true; fi
  rm -rf "$WORK"
}
trap cleanup EXIT

# Only these tools are on the updater's PATH, so a hidden dependency (or the
# runner's real gh/systemctl) cannot make a test pass by accident.
TOOLS="$WORK/tools"
mkdir -p "$TOOLS"
for t in bash env curl tar gzip sha256sum python3 flock timeout date readlink awk sed head cut \
  mkdir rm mv ln chmod cat id uname sleep basename rmdir touch grep; do
  ln -s "$(command -v "$t")" "$TOOLS/$t"
done
# The fake gh lives in its own folder so most tests run without any gh.
GH_DIR="$HERE/fake-gh"

SRV="$WORK/server"
mkdir -p "$SRV"
python3 "$HERE/fake_release_server.py" "$SRV" "$WORK/port" &
SERVER_PID=$!
for _ in $(seq 1 100); do
  [ -s "$WORK/port" ] && break
  sleep 0.1
done
PORT="$(cat "$WORK/port")"

# Korean times used by the tests (2026-12-16 is a Wednesday).
WED_1000="$(TZ=UTC date -d 'TZ="Asia/Seoul" 2026-12-16 10:00' +%s)"
WED_1600="$(TZ=UTC date -d 'TZ="Asia/Seoul" 2026-12-16 16:00' +%s)"
WED_0829="$(TZ=UTC date -d 'TZ="Asia/Seoul" 2026-12-16 08:29' +%s)"
WED_0830="$(TZ=UTC date -d 'TZ="Asia/Seoul" 2026-12-16 08:30' +%s)"
WED_1539="$(TZ=UTC date -d 'TZ="Asia/Seoul" 2026-12-16 15:39' +%s)"
WED_1540="$(TZ=UTC date -d 'TZ="Asia/Seoul" 2026-12-16 15:40' +%s)"
SAT_1000="$(TZ=UTC date -d 'TZ="Asia/Seoul" 2026-12-19 10:00' +%s)"
WED_0000="$(TZ=UTC date -d 'TZ="Asia/Seoul" 2026-12-16 00:00' +%s)"
WED_2359="$(TZ=UTC date -d 'TZ="Asia/Seoul" 2026-12-16 23:59' +%s)"
# Every test sets the clock with STONK_NOW; none depends on when it runs.
ALL_TIMES=("$WED_0000" "$WED_0829" "$WED_0830" "$WED_1000" "$WED_1539" "$WED_1540" "$WED_1600" "$WED_2359" "$SAT_1000")
# The optional blackout window, switched on explicitly (the default is off).
KRX_BLACKOUT=("STONK_BLACKOUT_DAYS=1,2,3,4,5" "STONK_BLACKOUT_START=08:30" "STONK_BLACKOUT_END=15:40")

PASSED=0
FAILED=0
CURRENT_TEST=""
ROOT=""
STATE=""
SYSD=""
NOW="$WED_1600"
EXTRA_ENV=()
UPDATER_PATH=""

# ---------------------------------------------------------------- fixtures

reset_env() {
  rm -rf "$WORK/case"
  mkdir -p "$WORK/case/root" "$WORK/case/state" "$WORK/case/systemd" "$WORK/case/build"
  rm -rf "$SRV/api" "$SRV/assets" "$SRV/requests.log"
  mkdir -p "$SRV/api" "$SRV/assets"
  ROOT="$WORK/case/root"
  STATE="$WORK/case/state"
  SYSD="$WORK/case/systemd"
  # The "server configuration" the fake worker reads (stands in for stonk.env).
  printf 'MODE=PAPER (VTS)\nDRY=True\n' > "$SYSD/server-env"
  NOW="$WED_1600"
  EXTRA_ENV=()
  UPDATER_PATH="$FAKES:$TOOLS"
}

commit_for() { printf '%s' "$1" | sha1sum | cut -c1-40; }

# make_release <tag> [variant]
#   variants: ok, crash, live, nodry, livenodry, forcedry, extra, traversal,
#   badsum, wrongversion
make_release() {
  local tag="$1" variant="${2:-ok}" name dir commit version
  name="stonk-worker-$tag-$RID"
  dir="$WORK/case/build/$tag/$name"
  rm -rf "$WORK/case/build/$tag"
  mkdir -p "$dir" "$SRV/assets/$tag"
  commit="$(commit_for "$tag")"
  version="${tag#v}"
  local printed="$version+$commit" exit_code=0 mode_override="" dry_override=""
  case "$variant" in
    crash) exit_code=1 ;;
    live) mode_override="LIVE" ;;
    nodry) dry_override="False" ;;
    livenodry)
      mode_override="LIVE"
      dry_override="False"
      ;;
    forcedry) dry_override="True" ;;
    wrongversion) printed="9.9.9+$commit" ;;
    other) printed="$version+$commit" ;; # same version, different bytes (see below)
  esac
  cat > "$dir/Stonk.Worker" <<EOF
#!/usr/bin/env bash
# Fake worker: prints what the real worker's console logger would print.
# Every --version run leaves a trace, so tests can prove when it did not run.
if [ "\${1:-}" = "--version" ]; then echo "$tag" >> "$SYSD/version-runs"; echo "$printed"; exit 0; fi
MODE="PAPER (VTS)"; DRY=True
if [ -f "\${FAKE_SYSTEMD_DIR:-/nonexistent}/server-env" ]; then
  MODE="\$(sed -n 's/^MODE=//p' "\$FAKE_SYSTEMD_DIR/server-env")"
  DRY="\$(sed -n 's/^DRY=//p' "\$FAKE_SYSTEMD_DIR/server-env")"
fi
${mode_override:+MODE="$mode_override"}
${dry_override:+DRY="$dry_override"}
echo "info: Microsoft.Hosting.Lifetime[0]"
echo "      Application started. Press Ctrl+C to shut down."
echo "info: Stonk.Worker.Services.TradingHostedService[0]"
echo "      Stonk TradingHostedService started. Version=$version, Commit=$commit, Mode=\$MODE, DryRun=\$DRY, TradingEnabled=True, Strategy=NoOp, MalphiteFeedEnabled=True, ActiveWatchSymbols=[005930], MarketHours=09:00-15:30 (NewEntryCutoff=15:10)"
exit $exit_code
EOF
  chmod 0755 "$dir/Stonk.Worker"
  echo '{"Kis":{"IsPaper":true,"DryRun":true}}' > "$dir/appsettings.json"
  printf 'version=%s\ntag=%s\ncommit=%s\nrid=%s\n' "$version" "$tag" "$commit" "$RID" > "$dir/BUILD_INFO"
  if [ "$variant" = other ]; then
    echo "# rebuilt" >> "$dir/Stonk.Worker"
  fi
  if [ "$variant" = extra ]; then
    echo '{}' > "$dir/appsettings.Local.json"
  fi
  local archive="$SRV/assets/$tag/$name.tar.gz"
  if [ "$variant" = traversal ]; then
    python3 - "$archive" "$dir" "$name" <<'PY'
import io, sys, tarfile
archive, src, name = sys.argv[1:4]
with tarfile.open(archive, "w:gz") as t:
    for f in ("BUILD_INFO", "Stonk.Worker", "appsettings.json"):
        t.add(f"{src}/{f}", arcname=f"{name}/{f}")
    data = b"owned"
    info = tarfile.TarInfo(f"{name}/../../evil")
    info.size = len(data)
    t.addfile(info, io.BytesIO(data))
PY
  else
    tar -czf "$archive" -C "$WORK/case/build/$tag" "$name"
  fi
  (cd "$SRV/assets/$tag" && sha256sum "$name.tar.gz" > "$name.tar.gz.sha256")
  if [ "$variant" = badsum ]; then
    printf '%064d  %s\n' 0 "$name.tar.gz" > "$SRV/assets/$tag/$name.tar.gz.sha256"
  fi
}

# publish <tag> [variant] [prerelease true|false]: makes the release and
# lists it in the fake API. Full releases also become "latest".
publish() {
  local tag="$1" variant="${2:-ok}" pre="${3:-false}"
  make_release "$tag" "$variant"
  python3 - "$SRV/api" "$tag" "$pre" <<'PY'
import json, os, sys
api, tag, pre = sys.argv[1], sys.argv[2], sys.argv[3] == "true"
path = os.path.join(api, "releases.json")
items = json.load(open(path)) if os.path.exists(path) else []
items = [r for r in items if r["tag_name"] != tag]
items.insert(0, {"tag_name": tag, "prerelease": pre, "draft": False})
json.dump(items, open(path, "w"))
if not pre:
    json.dump({"tag_name": tag, "prerelease": False, "draft": False}, open(os.path.join(api, "latest.json"), "w"))
PY
}

# set_latest <tag>: make the API's "latest" point at an older release
# (what GitHub does when a lower version is published later).
set_latest() {
  printf '{"tag_name": "%s", "prerelease": false, "draft": false}' "$1" > "$SRV/api/latest.json"
}

fake_systemctl() {
  env FAKE_SYSTEMD_DIR="$SYSD" FAKE_STONK_ROOT="$ROOT" "$FAKES/systemctl" "$@" > /dev/null || true
}

# Runs the updater; sets OUT and RC.
run_updater() {
  set +e
  OUT="$(env -i PATH="$UPDATER_PATH" HOME="$WORK/home" TZ=America/New_York LANG=C.UTF-8 \
    FAKE_SYSTEMD_DIR="$SYSD" FAKE_STONK_ROOT="$ROOT" \
    STONK_UPDATER_CONF=/nonexistent \
    STONK_ROOT="$ROOT" STONK_STATE_DIR="$STATE" \
    STONK_API_URL="http://127.0.0.1:$PORT/api" STONK_DOWNLOAD_URL="http://127.0.0.1:$PORT/dl" \
    STONK_ALLOWED_PROTOCOLS=http STONK_RID="$RID" STONK_NOW="$NOW" \
    STONK_HEALTH_TIMEOUT=3 STONK_HEALTH_SETTLE=0 STONK_POLL_INTERVAL=0.1 \
    STONK_ATTESTATION=off \
    "${EXTRA_ENV[@]+"${EXTRA_ENV[@]}"}" \
    bash "$UPDATER" "$@" 2>&1)"
  RC=$?
  set -e
  printf '%s\n' "$OUT" | sed 's/^/      | /'
}

# Installed and running v1.0.0 (PAPER, DryRun=True) as the starting point.
install_running() {
  publish "${1:-v1.0.0}"
  run_updater check
  fake_systemctl start stonk-worker.service
}

# -------------------------------------------------------------- assertions

check() {
  local desc="$1"
  shift
  if "$@"; then
    return 0
  fi
  echo "    FAIL: $desc"
  CASE_OK=false
}
link_is() { [ "$(readlink "$ROOT/current")" = "releases/$1" ]; }
no_link() { [ ! -e "$ROOT/current" ] && [ ! -L "$ROOT/current" ]; }
out_has() { grep -qF -- "$1" <<< "$OUT"; }
out_lacks() { ! grep -qF -- "$1" <<< "$OUT"; }
ne() { [ "$1" != "$2" ]; }
run_calls_lack_user() { ! grep -qE -- '(^| )-p User=|--uid|--property=User=' "$SYSD/run-calls"; }
rc_is() { [ "$RC" = "$1" ]; }
running_version() { grep -q "Version=$1," "$SYSD/journal-$(cat "$SYSD/invocation")"; }
service_active() { [ "$(cat "$SYSD/state" 2>/dev/null)" = active ]; }
restarts() {
  if [ -f "$SYSD/calls" ]; then grep -c '^restart' "$SYSD/calls" || true; else echo 0; fi
}
dir_exists() { [ -d "$ROOT/releases/$1" ]; }
dir_missing() { [ ! -e "$ROOT/releases/$1" ]; }
marked_bad() { [ -f "$STATE/bad/$1" ]; }
not_marked_bad() { [ ! -e "$STATE/bad/$1" ]; }
downloads_of() {
  if [ -f "$SRV/requests.log" ]; then grep -c "/$1/stonk-worker-$1-$RID.tar.gz\$" "$SRV/requests.log" || true; else echo 0; fi
}
eq() { [ "$1" = "$2" ]; }

run_case() {
  CURRENT_TEST="$1"
  echo "--- $CURRENT_TEST"
  CASE_OK=true
  reset_env
  "$2"
  if [ "$CASE_OK" = true ]; then
    PASSED=$((PASSED + 1))
    echo "    ok"
  else
    FAILED=$((FAILED + 1))
    FAILED_NAMES+=("$CURRENT_TEST")
  fi
}
FAILED_NAMES=()

# ------------------------------------------------------------------- cases

t_first_install_does_not_start() {
  publish v1.0.0
  run_updater check
  check "exit 0" rc_is 0
  check "result=installed" out_has "result=installed installed=v1.0.0"
  check "current -> v1.0.0" link_is v1.0.0
  check "service not started" eq "$(restarts)" 0
  check "service not active" eq "$(cat "$SYSD/state" 2>/dev/null || echo none)" none
}

t_no_release_yet() {
  run_updater check
  check "exit 0" rc_is 0
  check "noop no release" out_has "result=noop installed=none reason=\"no release is available\""
  check "nothing installed" no_link
}

t_no_new_version() {
  install_running v1.0.0
  run_updater check
  check "exit 0" rc_is 0
  check "noop already latest" out_has "result=noop installed=v1.0.0 reason=\"already on the latest release\""
  check "no restart" eq "$(restarts)" 0
}

t_normal_update() {
  install_running v1.0.0
  publish v1.1.0
  run_updater check
  check "exit 0" rc_is 0
  check "result=switched" out_has "result=switched installed=v1.1.0 previous=v1.0.0"
  check "current -> v1.1.0" link_is v1.1.0
  check "service active" service_active
  check "running v1.1.0" running_version 1.1.0
  check "one restart" eq "$(restarts)" 1
  check "previous recorded" eq "$(cat "$STATE/previous")" v1.0.0
  run_updater status
  check "status shows installed" out_has "installed:      v1.1.0"
  check "status shows mode" out_has "Mode=PAPER (VTS) DryRun=True"
}

t_checksum_mismatch() {
  install_running v1.0.0
  publish v1.1.0 badsum
  run_updater check
  check "exit 1" rc_is 1
  check "refused checksum" out_has "result=refused installed=v1.0.0 latest=v1.1.0 reason=\"checksum mismatch"
  check "still v1.0.0" link_is v1.0.0
  check "not unpacked" dir_missing v1.1.0
  check "no restart" eq "$(restarts)" 0
}

t_unexpected_file_in_bundle() {
  install_running v1.0.0
  publish v1.1.0 extra
  run_updater check
  check "exit 1" rc_is 1
  check "refused layout" out_has "reason=\"bundle layout rejected: unexpected entry: 'stonk-worker-v1.1.0-linux-x64/appsettings.Local.json'"
  check "still v1.0.0" link_is v1.0.0
  check "not unpacked" dir_missing v1.1.0
}

t_path_traversal_in_bundle() {
  install_running v1.0.0
  publish v1.1.0 traversal
  run_updater check
  check "exit 1" rc_is 1
  check "refused layout" out_has "bundle layout rejected: unexpected entry"
  check "nothing written outside" eq "$(find "$WORK" -name evil | wc -l)" 0
  check "still v1.0.0" link_is v1.0.0
}

t_wrong_version_output() {
  install_running v1.0.0
  publish v1.1.0 wrongversion
  run_updater check
  check "exit 1" rc_is 1
  check "refused version" out_has "reason=\"Stonk.Worker --version did not print the expected '1.1.0+"
  check "binary output not logged" out_lacks "9.9.9"
  check "still v1.0.0" link_is v1.0.0
  check "not kept" dir_missing v1.1.0
  check "not retried" marked_bad v1.1.0
  run_updater check
  check "second run does not download again" out_has "v1.1.0 was rolled back before"
}

t_never_downgrade() {
  install_running v1.0.0
  publish v1.2.0
  run_updater check
  check "on v1.2.0" link_is v1.2.0
  publish v1.1.5
  set_latest v1.1.5
  run_updater check
  check "exit 0" rc_is 0
  check "noop lower" out_has "result=noop installed=v1.2.0 latest=v1.1.5 reason=\"latest release is lower than the installed one; never downgrading\""
  check "still v1.2.0" link_is v1.2.0
}

t_prerelease_ignored_by_default() {
  install_running v1.0.0
  publish v1.1.0-rc.1 ok true
  run_updater check
  check "noop" out_has "result=noop installed=v1.0.0 reason=\"already on the latest release\""
  check "still v1.0.0" link_is v1.0.0
  check "rc not downloaded" eq "$(downloads_of v1.1.0-rc.1)" 0
  EXTRA_ENV=(STONK_ALLOW_PRERELEASE=true)
  run_updater check
  check "switched to rc when allowed" out_has "result=switched installed=v1.1.0-rc.1"
}

t_default_switches_at_any_time() {
  # No blackout settings at all: every new release is switched in at once,
  # whatever the (fake) time of day or day of the week.
  install_running v1.0.0
  local t minor=0
  for t in "${ALL_TIMES[@]}"; do
    minor=$((minor + 1))
    publish "v1.$minor.0"
    NOW="$t"
    run_updater check
    check "switched at $(TZ=Asia/Seoul date -d "@$t" '+%a %H:%M')" out_has "result=switched installed=v1.$minor.0"
    check "--version ran in the sandbox at $(TZ=Asia/Seoul date -d "@$t" '+%a %H:%M')" eq "$(version_runs "v1.$minor.0")" 1
  done
  check "current -> last" link_is "v1.$minor.0"
  NOW="$WED_1000"
  run_updater status
  check "status says no blackout" out_has "blackout:       none, switching at any time"
}

t_blackout_off_when_empty_or_missing() {
  # In the config file an empty STONK_BLACKOUT_DAYS and a missing line both
  # mean "no blackout", even with start and end times given.
  install_running v1.0.0
  NOW="$WED_1000"
  publish v1.1.0
  printf 'STONK_BLACKOUT_DAYS=\nSTONK_BLACKOUT_START=08:30\nSTONK_BLACKOUT_END=15:40\n' > "$WORK/case/updater.conf"
  run_updater_with_conf check
  check "empty days: switched during market hours" out_has "result=switched installed=v1.1.0"
  publish v1.2.0
  printf 'STONK_BLACKOUT_START=08:30\nSTONK_BLACKOUT_END=15:40\n' > "$WORK/case/updater.conf"
  run_updater_with_conf check
  check "missing days: switched during market hours" out_has "result=switched installed=v1.2.0"
  publish v1.3.0
  printf 'STONK_BLACKOUT_DAYS=1,2,3,4,5\n' > "$WORK/case/updater.conf"
  run_updater_with_conf check
  check "days set in the file: blackout with the default times" out_has "result=staged installed=v1.2.0 staged=v1.3.0"
  # Start equal to end is an empty window (also how older versions of this
  # script can be told not to block).
  printf 'STONK_BLACKOUT_DAYS=1,2,3,4,5\nSTONK_BLACKOUT_START=00:00\nSTONK_BLACKOUT_END=00:00\n' > "$WORK/case/updater.conf"
  run_updater_with_conf check
  check "start == end: no blackout" out_has "result=switched installed=v1.3.0"
}

t_blackout_follows_the_fake_clock() {
  # With the window on, the outcome depends only on STONK_NOW.
  EXTRA_ENV=("${KRX_BLACKOUT[@]}")
  install_running v1.0.0
  publish v1.1.0
  local t want hm
  for t in "${ALL_TIMES[@]}"; do
    hm="$(TZ=Asia/Seoul date -d "@$t" '+%a %H:%M')"
    case "$hm" in
      "Wed 08:30" | "Wed 10:00" | "Wed 15:39") want="result=staged installed=v1.0.0 staged=v1.1.0" ;;
      *) continue ;;
    esac
    NOW="$t"
    run_updater check
    check "blocked at $hm" out_has "$want"
    check "--version not run at $hm" eq "$(version_runs v1.1.0)" 0
  done
  check "still v1.0.0" link_is v1.0.0
  local minor=1
  for t in "${ALL_TIMES[@]}"; do
    hm="$(TZ=Asia/Seoul date -d "@$t" '+%a %H:%M')"
    case "$hm" in "Wed 08:30" | "Wed 10:00" | "Wed 15:39") continue ;; esac
    NOW="$t"
    run_updater check
    check "switched at $hm" out_has "result=switched installed=v1.$minor.0"
    minor=$((minor + 1))
    publish "v1.$minor.0"
  done
}

t_blackout_stage_then_switch() {
  EXTRA_ENV=("${KRX_BLACKOUT[@]}")
  install_running v1.0.0
  publish v1.1.0
  NOW="$WED_1000"
  run_updater check
  check "exit 0" rc_is 0
  check "staged in the blackout window" out_has "result=staged installed=v1.0.0 staged=v1.1.0 sha256="
  check "staged in the blackout window (reason)" out_has "reason=\"blackout window (Wed 2026-12-16 10:00 KST; days 1,2,3,4,5, 08:30-15:40 Asia/Seoul); will switch after 15:40\""
  check "still v1.0.0" link_is v1.0.0
  check "downloaded and unpacked" dir_exists v1.1.0
  check "no restart" eq "$(restarts)" 0
  run_updater status
  check "status shows staged" out_has "staged:         v1.1.0 sha256="
  check "status shows the window" out_has "blackout:       days 1,2,3,4,5, 08:30-15:40 Asia/Seoul; now inside, switching is blocked"
  NOW="$WED_1600"
  run_updater check
  check "switched after hours" out_has "result=switched installed=v1.1.0"
  check "current -> v1.1.0" link_is v1.1.0
  check "downloaded only once" eq "$(downloads_of v1.1.0)" 1
}

t_blackout_boundaries() {
  EXTRA_ENV=("${KRX_BLACKOUT[@]}")
  install_running v1.0.0
  publish v1.1.0
  for t in "$WED_0830" "$WED_1539"; do
    NOW="$t"
    run_updater check
    check "blocked at $(TZ=Asia/Seoul date -d "@$t" +%H:%M)" out_has "result=staged"
  done
  NOW="$WED_0829"
  run_updater check
  check "08:29 is outside the window" out_has "result=switched installed=v1.1.0"
  publish v1.2.0
  NOW="$WED_1540"
  run_updater check
  check "15:40 is outside the window" out_has "result=switched installed=v1.2.0"
  publish v1.3.0
  NOW="$SAT_1000"
  run_updater check
  check "Saturday 10:00 is outside the window" out_has "result=switched installed=v1.3.0"
}

t_force_inside_blackout() {
  EXTRA_ENV=("${KRX_BLACKOUT[@]}")
  install_running v1.0.0
  publish v1.1.0
  NOW="$WED_1000"
  run_updater check --force
  check "short flag rejected" out_has "result=error"
  check "still v1.0.0" link_is v1.0.0
  run_updater check --i-accept-replacing-during-market-hours
  check "forced switch" out_has "result=switched installed=v1.1.0"
}

t_crash_rolls_back_and_is_not_retried() {
  install_running v1.0.0
  publish v1.1.0 crash
  run_updater check
  check "exit 1" rc_is 1
  check "rolled back" out_has "result=rolled-back installed=v1.0.0 failed=v1.1.0 reason=\"service failed after restart\""
  check "current -> v1.0.0" link_is v1.0.0
  check "service active" service_active
  check "running v1.0.0" running_version 1.0.0
  check "v1.1.0 marked bad" marked_bad v1.1.0
  check "start limit cleared before the rollback restart" grep -q '^reset-failed stonk-worker.service' "$SYSD/calls"
  run_updater check
  check "not retried" out_has "result=noop installed=v1.0.0 latest=v1.1.0 reason=\"v1.1.0 was rolled back before"
  check "no more restarts" eq "$(restarts)" 2
  publish v1.1.1
  run_updater check
  check "a newer fix still installs" out_has "result=switched installed=v1.1.1 previous=v1.0.0"
}

# A release whose worker reports another mode (a broker change: the start log
# goes from "PAPER (VTS)" to "LIVE"). With DryRun=True before and after no
# orders are sent on either side, so the switch is accepted and kept.
t_mode_change_with_dryrun_on_is_accepted() {
  install_running v1.0.0
  publish v1.1.0 live
  run_updater check
  check "exit 0" rc_is 0
  check "result=switched" out_has "result=switched installed=v1.1.0 previous=v1.0.0 reason=\"service restarted and reports v1.1.0, Mode=LIVE DryRun=True (mode changed from PAPER (VTS); accepted because DryRun=True before and after)\""
  check "current -> v1.1.0" link_is v1.1.0
  check "running v1.1.0" running_version 1.1.0
  check "exactly one restart (no rollback)" eq "$(restarts)" 1
  check "not marked bad" not_marked_bad v1.1.0
  run_updater status
  check "status shows the new mode" out_has "Mode=LIVE DryRun=True"
  # The next release in the new mode is an ordinary update.
  publish v1.2.0 live
  run_updater check
  check "next update in the new mode" out_has "result=switched installed=v1.2.0 previous=v1.1.0 reason=\"service restarted and reports v1.2.0, Mode=LIVE DryRun=True\""
}

# The same mode change while orders are on (DryRun=False on both sides) is
# not accepted: the new version is rolled back and not retried.
t_mode_change_with_dryrun_off_rolls_back() {
  printf 'MODE=PAPER (VTS)\nDRY=False\n' > "$SYSD/server-env"
  install_running v1.0.0
  publish v1.1.0 live
  run_updater check
  check "exit 1" rc_is 1
  check "rolled back on mode" out_has "result=rolled-back installed=v1.0.0 failed=v1.1.0 reason=\"service reports Mode=LIVE DryRun=False, expected Mode=PAPER (VTS) DryRun=False (a mode change is only accepted while DryRun=True before and after)\""
  check "current -> v1.0.0" link_is v1.0.0
  check "running v1.0.0 again" running_version 1.0.0
  check "marked bad" marked_bad v1.1.0
  run_updater check
  check "not retried" out_has "result=noop installed=v1.0.0 latest=v1.1.0 reason=\"v1.1.0 was rolled back before"
}

# A release that changes the mode and turns orders on at once.
t_mode_and_dryrun_change_rolls_back() {
  install_running v1.0.0
  publish v1.1.0 livenodry
  run_updater check
  check "exit 1" rc_is 1
  check "rolled back on DryRun" out_has "result=rolled-back installed=v1.0.0 failed=v1.1.0 reason=\"service reports Mode=LIVE DryRun=False, expected Mode=PAPER (VTS) DryRun=True\""
  check "current -> v1.0.0" link_is v1.0.0
  check "marked bad" marked_bad v1.1.0
}

# DryRun must stay what it was in the other direction too: a release cannot
# turn orders off by itself either (it would hide what the server is set to).
t_dryrun_turned_on_by_release_rolls_back() {
  printf 'MODE=LIVE\nDRY=False\n' > "$SYSD/server-env"
  install_running v1.0.0
  publish v1.1.0 forcedry
  run_updater check
  check "exit 1" rc_is 1
  check "rolled back on DryRun" out_has "result=rolled-back installed=v1.0.0 failed=v1.1.0 reason=\"service reports Mode=LIVE DryRun=True, expected Mode=LIVE DryRun=False\""
  check "current -> v1.0.0" link_is v1.0.0
}

# With orders on and the mode unchanged an update is still an ordinary update.
t_same_mode_with_dryrun_off_is_accepted() {
  printf 'MODE=LIVE\nDRY=False\n' > "$SYSD/server-env"
  install_running v1.0.0
  publish v1.1.0
  run_updater check
  check "switched" out_has "result=switched installed=v1.1.0 previous=v1.0.0 reason=\"service restarted and reports v1.1.0, Mode=LIVE DryRun=False\""
}

# Rolling back by hand across a mode change follows the same rule.
t_manual_rollback_across_mode_change() {
  install_running v1.0.0
  publish v1.1.0 live
  run_updater check
  check "switched to the new mode" out_has "result=switched installed=v1.1.0"
  run_updater rollback
  check "exit 0" rc_is 0
  check "rolled back by hand" out_has "result=rolled-back installed=v1.0.0 failed=v1.1.0 reason=\"rolled back by hand\""
  check "current -> v1.0.0" link_is v1.0.0
  check "running v1.0.0" running_version 1.0.0
}

t_dryrun_change_rolls_back() {
  install_running v1.0.0
  publish v1.1.0 nodry
  run_updater check
  check "rolled back on DryRun" out_has "result=rolled-back installed=v1.0.0 failed=v1.1.0 reason=\"service reports Mode=PAPER (VTS) DryRun=False"
  check "current -> v1.0.0" link_is v1.0.0
}

t_failed_rollback_pauses() {
  install_running v1.0.0
  # The old version now fails too (e.g. a broken server): rollback cannot
  # be confirmed, so updates pause and wait for a person.
  publish v1.1.0 crash
  sed -i 's/^exit 0$/exit 1/' "$ROOT/releases/v1.0.0/Stonk.Worker"
  run_updater check
  check "exit 1" rc_is 1
  check "error with pause" out_has "rollback check also failed: service failed after restart; updates paused"
  check "current -> v1.0.0" link_is v1.0.0
  check "paused" test -f "$STATE/paused"
  publish v1.2.0
  run_updater check
  check "paused run does nothing" out_has "result=noop reason=\"updates are paused"
}

t_pause_and_resume() {
  install_running v1.0.0
  publish v1.1.0
  run_updater pause investigating
  run_updater check
  check "noop paused" out_has "result=noop reason=\"updates are paused: investigating\""
  check "still v1.0.0" link_is v1.0.0
  check "nothing downloaded" eq "$(downloads_of v1.1.0)" 0
  run_updater resume
  run_updater check
  check "switched after resume" out_has "result=switched installed=v1.1.0"
}

t_concurrent_runs() {
  install_running v1.0.0
  publish v1.1.0
  mkdir -p "$STATE"
  # One process holds the lock (no child that would keep it after kill).
  (
    exec 8> "$STATE/lock"
    flock 8
    exec sleep 30
  ) &
  HOLDER_PID=$!
  sleep 0.5
  run_updater check
  check "exit 0" rc_is 0
  check "second run skips" out_has "result=noop reason=\"another stonk-update run is in progress\""
  check "still v1.0.0" link_is v1.0.0
  kill "$HOLDER_PID" 2>/dev/null || true
  wait "$HOLDER_PID" 2>/dev/null || true
  HOLDER_PID=""
  run_updater check
  check "runs after the lock is free" out_has "result=switched installed=v1.1.0"
}

t_cleanup_keeps_current_and_previous() {
  EXTRA_ENV=(STONK_KEEP_RELEASES=1)
  install_running v1.0.0
  for v in v1.1.0 v1.2.0 v1.3.0; do
    publish "$v"
    run_updater check
  done
  check "current -> v1.3.0" link_is v1.3.0
  check "current kept" dir_exists v1.3.0
  check "previous kept" dir_exists v1.2.0
  check "older removed" dir_missing v1.1.0
  check "oldest removed" dir_missing v1.0.0
  EXTRA_ENV=(STONK_KEEP_RELEASES=3)
  publish v1.4.0
  run_updater check
  check "keep 3: v1.4.0" dir_exists v1.4.0
  check "keep 3: v1.3.0" dir_exists v1.3.0
  check "keep 3: v1.2.0" dir_exists v1.2.0
  # After a rollback the bad version is the "newer" one and the previous
  # is gone; the running version must still never be removed.
  publish v1.5.0 crash
  run_updater check
  check "rolled back" out_has "result=rolled-back installed=v1.4.0"
  check "running kept after rollback" dir_exists v1.4.0
  run_updater status
  check "status names the rolled-back version" out_has "rolled back:    v1.5.0"
  publish v1.6.0
  run_updater check
  check "switched to v1.6.0" link_is v1.6.0
  check "rolled-back folder removed" dir_missing v1.5.0
  check "previous kept" dir_exists v1.4.0
  check "one older kept (keep 3)" dir_exists v1.3.0
  check "oldest removed (keep 3)" dir_missing v1.2.0
}

t_manual_rollback() {
  install_running v1.0.0
  publish v1.1.0
  run_updater check
  run_updater rollback
  check "exit 0" rc_is 0
  check "rolled back by hand" out_has "result=rolled-back installed=v1.0.0 failed=v1.1.0 reason=\"rolled back by hand\""
  check "current -> v1.0.0" link_is v1.0.0
  check "running v1.0.0" running_version 1.0.0
  check "v1.1.0 not retried" marked_bad v1.1.0
  run_updater rollback
  check "no second rollback" out_has "no previous version to roll back to"
  run_updater forget-bad v1.1.0
  run_updater check
  check "retried after forget-bad" out_has "result=switched installed=v1.1.0"
}

t_service_not_running_switches_link_only() {
  install_running v1.0.0
  fake_systemctl stop stonk-worker.service
  publish v1.1.0
  run_updater check
  check "link only" out_has "result=switched installed=v1.1.0 previous=v1.0.0 reason=\"service is not running (inactive); switched the link only and did not start it\""
  check "current -> v1.1.0" link_is v1.1.0
  check "not started" eq "$(restarts)" 0
}

t_approval_always() {
  EXTRA_ENV=(STONK_APPROVAL=always)
  install_running v1.0.0
  publish v1.1.0
  run_updater check
  check "waits for approval" out_has "reason=\"waiting for approval (STONK_APPROVAL=always); compare sha256 with SHA256SUMS of the GitHub release, then run 'stonk-update approve v1.1.0'\""
  check "still v1.0.0" link_is v1.0.0
  run_updater approve v1.1.0
  run_updater check
  check "switched after approval" out_has "result=switched installed=v1.1.0"
}

# STONK_APPROVAL=live: "live" means orders are on. A worker that reports
# DryRun=True is switched without approval, whatever its mode.
t_approval_live_switches_while_dryrun_is_on() {
  EXTRA_ENV=(STONK_APPROVAL=live)
  install_running v1.0.0
  publish v1.1.0
  run_updater check
  check "PAPER with DryRun=True switches without approval" out_has "result=switched installed=v1.1.0"
  printf 'MODE=LIVE\nDRY=True\n' > "$SYSD/server-env"
  fake_systemctl restart stonk-worker.service
  publish v1.2.0
  run_updater check
  check "LIVE with DryRun=True switches without approval" out_has "result=switched installed=v1.2.0 previous=v1.1.0 reason=\"service restarted and reports v1.2.0, Mode=LIVE DryRun=True\""
  check "the new binaries ran only for their --version check" eq "$(version_runs v1.2.0)" 1
}

# With orders on (DryRun=False) approval is needed, in either mode, and the
# new binary is not run before it.
t_approval_live_waits_while_orders_are_on() {
  EXTRA_ENV=(STONK_APPROVAL=live)
  local mode
  for mode in "LIVE" "PAPER (VTS)"; do
    reset_env
    EXTRA_ENV=(STONK_APPROVAL=live)
    printf 'MODE=%s\nDRY=False\n' "$mode" > "$SYSD/server-env"
    install_running v1.0.0
    publish v1.1.0
    run_updater check
    check "$mode with DryRun=False waits for approval" out_has "result=staged installed=v1.0.0 staged=v1.1.0 sha256="
    check "$mode with DryRun=False waits for approval (reason)" out_has "waiting for approval (STONK_APPROVAL=live)"
    check "$mode: still v1.0.0" link_is v1.0.0
    check "$mode: new binary never ran before approval" eq "$(version_runs v1.1.0)" 0
    run_updater approve v1.1.0
    run_updater check
    check "$mode: switched after approval, orders still on" out_has "reason=\"service restarted and reports v1.1.0, Mode=$mode DryRun=False\""
  done
}

# When the running worker's start log cannot be read, "live" does not guess:
# it waits for approval.
t_approval_live_waits_when_the_start_log_cannot_be_read() {
  EXTRA_ENV=(STONK_APPROVAL=live)
  install_running v1.0.0
  rm -f "$SYSD/journal-$(cat "$SYSD/invocation")"
  publish v1.1.0
  run_updater check
  check "waits for approval" out_has "result=staged installed=v1.0.0 staged=v1.1.0 sha256="
  check "waits for approval (reason)" out_has "waiting for approval (STONK_APPROVAL=live)"
  check "still v1.0.0" link_is v1.0.0
  check "new binary never ran" eq "$(version_runs v1.1.0)" 0
}

# A DryRun value that is not exactly "True" is not taken as "no orders".
t_approval_live_waits_on_an_unexpected_dryrun_value() {
  EXTRA_ENV=(STONK_APPROVAL=live)
  printf 'MODE=LIVE\nDRY=true\n' > "$SYSD/server-env"
  install_running v1.0.0
  publish v1.1.0
  run_updater check
  check "waits for approval" out_has "waiting for approval (STONK_APPROVAL=live)"
  check "still v1.0.0" link_is v1.0.0
}

t_attestation_required() {
  install_running v1.0.0
  publish v1.1.0
  EXTRA_ENV=(STONK_ATTESTATION=required)
  run_updater check
  check "refused without gh" out_has "reason=\"STONK_ATTESTATION=required but gh is not installed\""
  check "still v1.0.0" link_is v1.0.0
  UPDATER_PATH="$FAKES:$GH_DIR:$TOOLS"
  EXTRA_ENV=(STONK_ATTESTATION=required FAKE_GH_ATTESTATION=fail)
  run_updater check
  check "refused when verify fails" out_has "reason=\"gh attestation verify failed\""
  EXTRA_ENV=(STONK_ATTESTATION=required)
  run_updater check
  check "verified" out_has "provenance attestation verified for stonk-worker-v1.1.0-linux-x64.tar.gz"
  check "switched" out_has "result=switched installed=v1.1.0"
  check "gh called with repo" grep -q -- "--repo seokhoyoun/stonk" "$SYSD/gh-calls"
}

t_bad_config_refuses() {
  EXTRA_ENV=(STONK_BLACKOUT_START=8:30)
  run_updater check
  check "exit 1" rc_is 1
  check "invalid time rejected" out_has "STONK_BLACKOUT_START must be HH:MM"
}

# Like run_updater, but reads $WORK/case/updater.conf instead of no file.
run_updater_with_conf() {
  set +e
  OUT="$(env -i PATH="$UPDATER_PATH" HOME="$WORK/home" TZ=America/New_York LANG=C.UTF-8 \
    FAKE_SYSTEMD_DIR="$SYSD" FAKE_STONK_ROOT="$ROOT" \
    STONK_UPDATER_CONF="$WORK/case/updater.conf" \
    STONK_ROOT="$ROOT" STONK_STATE_DIR="$STATE" \
    STONK_API_URL="http://127.0.0.1:$PORT/api" STONK_DOWNLOAD_URL="http://127.0.0.1:$PORT/dl" \
    STONK_ALLOWED_PROTOCOLS=http STONK_RID="$RID" STONK_NOW="$NOW" \
    STONK_HEALTH_TIMEOUT=3 STONK_HEALTH_SETTLE=0 STONK_POLL_INTERVAL=0.1 \
    STONK_ATTESTATION=off \
    bash "$UPDATER" "$@" 2>&1)"
  RC=$?
  set -e
  printf '%s\n' "$OUT" | sed 's/^/      | /'
}

t_config_file() {
  install_running v1.0.0
  publish v1.1.0
  printf '# comment\nSTONK_APPROVAL=always\n' > "$WORK/case/updater.conf"
  set +e
  OUT="$(env -i PATH="$UPDATER_PATH" HOME="$WORK/home" FAKE_SYSTEMD_DIR="$SYSD" FAKE_STONK_ROOT="$ROOT" \
    STONK_UPDATER_CONF="$WORK/case/updater.conf" STONK_ROOT="$ROOT" STONK_STATE_DIR="$STATE" \
    STONK_API_URL="http://127.0.0.1:$PORT/api" STONK_DOWNLOAD_URL="http://127.0.0.1:$PORT/dl" \
    STONK_ALLOWED_PROTOCOLS=http STONK_RID="$RID" STONK_NOW="$NOW" STONK_ATTESTATION=off \
    bash "$UPDATER" check 2>&1)"
  RC=$?
  set -e
  printf '%s\n' "$OUT" | sed 's/^/      | /'
  check "setting read from the file" out_has "waiting for approval (STONK_APPROVAL=always)"
  check "still v1.0.0" link_is v1.0.0
}

t_https_only_by_default() {
  # Without the test override, plain http URLs are refused by curl.
  set +e
  OUT="$(env -i PATH="$UPDATER_PATH" HOME="$WORK/home" FAKE_SYSTEMD_DIR="$SYSD" FAKE_STONK_ROOT="$ROOT" \
    STONK_UPDATER_CONF=/nonexistent STONK_ROOT="$ROOT" STONK_STATE_DIR="$STATE" \
    STONK_API_URL="http://127.0.0.1:$PORT/api" STONK_RID="$RID" STONK_ATTESTATION=off \
    bash "$UPDATER" check 2>&1)"
  RC=$?
  set -e
  printf '%s\n' "$OUT" | sed 's/^/      | /'
  check "exit 1" rc_is 1
  check "could not read" out_has "result=error installed=none reason=\"could not read the latest release from GitHub\""
}

version_runs() {
  if [ -f "$SYSD/version-runs" ]; then grep -cx "$1" "$SYSD/version-runs" || true; else echo 0; fi
}

t_no_execution_before_approval_or_inside_blackout() {
  EXTRA_ENV=(STONK_APPROVAL=always "${KRX_BLACKOUT[@]}")
  install_running v1.0.0
  publish v1.1.0
  run_updater check
  check "waits for approval" out_has "result=staged installed=v1.0.0 staged=v1.1.0 sha256="
  check "new binary never ran before approval" eq "$(version_runs v1.1.0)" 0
  run_updater check
  check "still not run on the next check" eq "$(version_runs v1.1.0)" 0
  run_updater approve v1.1.0
  NOW="$WED_1000"
  run_updater check
  check "staged in the blackout window" out_has "result=staged installed=v1.0.0 staged=v1.1.0 sha256="
  check "new binary never ran inside the blackout window" eq "$(version_runs v1.1.0)" 0
  NOW="$WED_1600"
  run_updater check
  check "switched after hours" out_has "result=switched installed=v1.1.0"
  check "ran exactly once, right before the switch" eq "$(version_runs v1.1.0)" 1
}

t_no_execution_before_approval_without_blackout() {
  # Default (no blackout) at 10:00 on a weekday: approval still comes first,
  # and the --version check then runs once, in the sandbox, not as the worker.
  EXTRA_ENV=(STONK_APPROVAL=always)
  NOW="$WED_1000"
  install_running v1.0.0
  publish v1.1.0
  run_updater check
  check "waits for approval" out_has "result=staged installed=v1.0.0 staged=v1.1.0 sha256="
  run_updater check
  check "new binary never ran before approval" eq "$(version_runs v1.1.0)" 0
  run_updater approve v1.1.0
  run_updater check
  check "switched during market hours after approval" out_has "result=switched installed=v1.1.0"
  check "ran exactly once, right before the switch" eq "$(version_runs v1.1.0)" 1
  check "--version ran through systemd-run" grep -q -- "-- $ROOT/releases/v1.1.0/Stonk.Worker --version" "$SYSD/run-calls"
  check "sandbox has no network" grep -q -- "-p PrivateNetwork=yes" "$SYSD/run-calls"
  check "sandbox uses a dynamic user" grep -q -- "-p DynamicUser=yes" "$SYSD/run-calls"
  check "not run as the worker account" run_calls_lack_user
}

t_version_check_runs_in_sandbox() {
  install_running v1.0.0
  publish v1.1.0
  run_updater check
  check "switched" out_has "result=switched installed=v1.1.0"
  check "--version ran through systemd-run" grep -q -- "-- $ROOT/releases/v1.1.0/Stonk.Worker --version" "$SYSD/run-calls"
  local p
  for p in DynamicUser=yes PrivateNetwork=yes ProtectProc=invisible ProcSubset=pid NoNewPrivileges=yes RestrictAddressFamilies=AF_UNIX "CapabilityBoundingSet= "; do
    check "sandbox has $p" grep -q -- "-p $p" "$SYSD/run-calls"
  done
  check "not run as the worker account" run_calls_lack_user
}

t_approval_bound_to_sha256() {
  EXTRA_ENV=(STONK_APPROVAL=always)
  install_running v1.0.0
  publish v1.1.0
  run_updater check
  local sha
  sha="$(cut -d' ' -f1 "$SRV/assets/v1.1.0/stonk-worker-v1.1.0-$RID.tar.gz.sha256")"
  check "wait shows the staged sha256" out_has "staged=v1.1.0 sha256=$sha"
  run_updater approve v1.1.0 0000000000000000000000000000000000000000000000000000000000000000
  check "wrong sha256 is not accepted" out_has "staged v1.1.0 has sha256=$sha, not 0000"
  run_updater approve v1.2.0
  check "cannot approve what is not staged" out_has "v1.2.0 is not staged"
  run_updater approve v1.1.0 "$sha"
  check "approve shows sha256" out_has "result=approved tag=v1.1.0 sha256=$sha"
  run_updater status
  check "status shows sha256 and approval" out_has "staged:         v1.1.0 sha256=$sha (approved)"
  # The release assets are replaced under the same tag and the staged copy is
  # gone, so the bundle is downloaded again: the old approval must not apply.
  rm -rf "$ROOT/releases/v1.1.0"
  publish v1.1.0 other
  local sha2
  sha2="$(cut -d' ' -f1 "$SRV/assets/v1.1.0/stonk-worker-v1.1.0-$RID.tar.gz.sha256")"
  check "the new bundle differs" ne "$sha" "$sha2"
  run_updater check
  check "approval for the old bytes does not apply" out_has "result=staged installed=v1.0.0 staged=v1.1.0 sha256=$sha2 reason=\"waiting for approval"
  check "still v1.0.0" link_is v1.0.0
  run_updater approve v1.1.0
  run_updater check
  check "switched after approving the new bytes" out_has "result=switched installed=v1.1.0"
}

for t in $(declare -F | awk '{ print $3 }' | grep '^t_'); do
  run_case "$t" "$t"
done

echo
echo "passed: $PASSED, failed: $FAILED"
if [ "$FAILED" -gt 0 ]; then
  printf '  failed: %s\n' "${FAILED_NAMES[@]}"
  exit 1
fi
