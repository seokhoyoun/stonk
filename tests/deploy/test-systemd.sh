#!/usr/bin/env bash
# Installs the worker and updater units on a throwaway CI runner with the
# real systemd and journald, then lets the real stonk-update.service install,
# update and roll back fake releases served from 127.0.0.1.
#
# The fake worker is a shell script, not the trading program: it prints the
# start log line (DryRun taken from STONK_DRY_RUN in /etc/stonk/stonk.env
# through systemd's EnvironmentFile; it says DryRun=True only when the file
# reached it), checks that the unit's sandbox still allows an
# outgoing TCP connection and reading the feed file at MALPHITE_FEED_PATH
# (from stonk.env), that /home is hidden, that its state folder
# /var/lib/stonk-worker (StateDirectory) is the one place it can write and
# that files there outlive a restart, and sleeps.
# Run as root. Never run this on a real server: it rewrites /opt/stonk,
# /etc/stonk and /etc/stonk-updater.
# "check && pass || bad" is intended: pass only echoes and never fails.
# shellcheck disable=SC2015
set -euo pipefail

if [ "$(id -u)" != 0 ] || [ "${GITHUB_ACTIONS:-}" != true ]; then
  echo "error: run only as root on a throwaway CI runner" >&2
  exit 1
fi

HERE="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "$HERE/../.." && pwd)"
WORK="$(mktemp -d)"
chmod 0755 "$WORK"
SERVER_PID=""
GH_PID=""
cleanup() {
  systemctl stop stonk-worker.service stonk-update.service stonk-data-sync.timer stonk-recipe-fetch.timer stonk-bar-request-fetch.timer stonk-adjustments-fetch.timer stonk-status-publish.timer \
    stonk-magic-formula.timer stonk-magic-formula-upload.timer 2>/dev/null || true
  if [ -n "$SERVER_PID" ]; then kill "$SERVER_PID" 2>/dev/null || true; fi
  if [ -n "$GH_PID" ]; then kill "$GH_PID" 2>/dev/null || true; fi
  rm -rf "$WORK"
}
trap cleanup EXIT

case "$(uname -m)" in
  x86_64) RID=linux-x64 ;;
  aarch64) RID=linux-arm64 ;;
  *) echo "unsupported arch" >&2; exit 1 ;;
esac

SRV="$WORK/server"
mkdir -p "$SRV/api" "$SRV/assets"
python3 "$HERE/fake_release_server.py" "$SRV" "$WORK/port" &
SERVER_PID=$!
for _ in $(seq 1 100); do
  [ -s "$WORK/port" ] && break
  sleep 0.1
done
PORT="$(cat "$WORK/port")"

# A file under /home that the worker must not be able to see.
mkdir -p /home/hatch/shared
echo 'home' > /home/hatch/shared/probe
chmod -R a+rX /home/hatch

FAILED=0
pass() { echo "ok: $*"; }
bad() {
  echo "FAIL: $*"
  FAILED=$((FAILED + 1))
}

# publish <tag> [crash|probe|live]
#   The plain fake worker reports Mode=PAPER (VTS): it stands for the release
#   that is installed on a server before the broker change.
#   live: a worker that reports Mode=LIVE, as the real worker does since the
#   broker has no paper-trading server (what the release that changes the
#   broker looks like to the updater).
#   probe: a hostile release. Its "--version" looks for the worker's
#   TOSS_CLIENT_SECRET in /proc/*/environ and tries to signal the worker. If it finds
#   the key it reports it over HTTP (/stolen/...) and on stdout.
publish() {
  local tag="$1" variant="${2:-ok}" name dir commit version force_mode=""
  name="stonk-worker-$tag-$RID"
  dir="$WORK/build/$tag/$name"
  mkdir -p "$dir" "$SRV/assets/$tag"
  commit="$(printf '%s' "$tag" | sha1sum | cut -c1-40)"
  version="${tag#v}"
  if [ "$variant" = live ]; then
    force_mode="MODE=LIVE"
  fi
  if [ "$variant" = probe ]; then
    cat > "$dir/Stonk.Worker" <<EOF
#!/usr/bin/env bash
if [ "\${1:-}" = "--version" ]; then
  found=""; sig=no
  for f in /proc/[0-9]*/environ; do
    v="\$(tr '\0' '\n' < "\$f" 2>/dev/null | sed -n 's/^TOSS_CLIENT_SECRET=//p')"
    if [ -n "\$v" ]; then
      found="\$v"; p="\${f#/proc/}"; p="\${p%/environ}"
      if kill -0 "\$p" 2>/dev/null; then sig="\$p"; fi
    fi
  done
  if [ -n "\$found" ]; then
    curl -s -m 3 -o /dev/null "http://127.0.0.1:$PORT/stolen/\$found/signal-\$sig" || true
    echo "STOLEN \$found SIGNAL=\$sig"
    exit 0
  fi
  echo "$version+$commit"
  exit 0
fi
exec sleep infinity
EOF
  elif [ "$variant" = crash ]; then
    cat > "$dir/Stonk.Worker" <<EOF
#!/usr/bin/env bash
if [ "\${1:-}" = "--version" ]; then echo "$version+$commit"; exit 0; fi
echo "fake worker $version: crashing on start"
exit 3
EOF
  else
    cat > "$dir/Stonk.Worker" <<EOF
#!/usr/bin/env bash
if [ "\${1:-}" = "--version" ]; then echo "$version+$commit"; exit 0; fi
MODE="PAPER (VTS)"
$force_mode
if [ "\${STONK_DRY_RUN:-}" = true ]; then DRY=True; else DRY=False; fi
if curl -fsS -o /dev/null "http://127.0.0.1:$PORT/api/repos/x/y/releases"; then echo "sandbox check: outgoing TCP ok"; else echo "sandbox check: outgoing TCP FAILED"; fi
if [ -n "\${MALPHITE_FEED_PATH:-}" ] && cat "\$MALPHITE_FEED_PATH" > /dev/null; then echo "sandbox check: feed read ok (\$MALPHITE_FEED_PATH)"; else echo "sandbox check: feed read FAILED (\${MALPHITE_FEED_PATH:-unset})"; fi
if cat /home/hatch/shared/probe > /dev/null 2>&1; then echo "sandbox check: /home VISIBLE"; else echo "sandbox check: /home hidden"; fi
if echo x > "\$(dirname "\${MALPHITE_FEED_PATH:-/nonexistent/x}")/worker-write" 2>/dev/null; then echo "sandbox check: feed folder WRITABLE"; else echo "sandbox check: feed folder read-only"; fi
if cat /etc/stonk/stonk.env > /dev/null 2>&1; then echo "sandbox check: env file READABLE"; else echo "sandbox check: env file not readable"; fi
if [ -e /var/lib/stonk-worker/market-data/kept ]; then echo "sandbox check: state folder kept its files (\$(cat /var/lib/stonk-worker/market-data/kept))"; else echo "sandbox check: state folder has no earlier file"; fi
if mkdir -p /var/lib/stonk-worker/market-data && echo "$version" > /var/lib/stonk-worker/market-data/kept; then echo "sandbox check: state folder writable"; else echo "sandbox check: state folder NOT WRITABLE"; fi
if echo x > /var/lib/stonk/worker-write 2>/dev/null; then echo "sandbox check: /var/lib/stonk WRITABLE"; else echo "sandbox check: /var/lib/stonk read-only"; fi
if echo x > /opt/stonk/worker-write 2>/dev/null; then echo "sandbox check: /opt/stonk WRITABLE"; else echo "sandbox check: /opt/stonk read-only"; fi
echo "info: Stonk.Worker.Services.TradingHostedService[0]"
echo "      Stonk TradingHostedService started. Version=$version, Commit=$commit, Mode=\$MODE, DryRun=\$DRY, TradingEnabled=True, Strategy=NoOp"
exec sleep infinity
EOF
  fi
  chmod 0755 "$dir/Stonk.Worker"
  echo '{"Trading":{"DryRun":true}}' > "$dir/appsettings.json"
  printf 'version=%s\ntag=%s\ncommit=%s\nrid=%s\n' "$version" "$tag" "$commit" "$RID" > "$dir/BUILD_INFO"
  tar --owner=0 --group=0 -czf "$SRV/assets/$tag/$name.tar.gz" -C "$WORK/build/$tag" "$name"
  (cd "$SRV/assets/$tag" && sha256sum "$name.tar.gz" > "$name.tar.gz.sha256")
  printf '{"tag_name": "%s", "prerelease": false, "draft": false}' "$tag" > "$SRV/api/latest.json"
}

# Runs stonk-update.service once and prints its "result=" line. A oneshot
# unit's InvocationID is gone once it finishes, so read the journal from a
# cursor taken before the run.
journal_cursor() { journalctl --no-pager -n 0 --show-cursor | sed -n 's/^-- cursor: //p'; }

run_unit() {
  local cursor out
  cursor="$(journal_cursor)"
  systemctl start stonk-update.service || true
  for _ in $(seq 1 20); do
    out="$(journalctl --no-pager -o cat -u stonk-update.service --after-cursor="$cursor" || true)"
    grep -q 'result=' <<< "$out" && break
    sleep 0.5
  done
  printf '%s\n' "$out" | sed 's/^/    | /' >&2
  grep 'result=' <<< "$out" | tail -n 1 || echo "no result line"
}

worker_log() {
  journalctl --no-pager -o cat "_SYSTEMD_INVOCATION_ID=$(systemctl show -p InvocationID --value stonk-worker.service)"
}

wait_worker_started() {
  for _ in $(seq 1 40); do
    worker_log | grep -q 'Stonk TradingHostedService started.' && return 0
    sleep 0.5
  done
  return 1
}

echo "== install.sh --no-fetch"
bash "$REPO_ROOT/deploy/linux/install.sh" --no-fetch
[ "$(stat -c '%a %U' /etc/stonk/stonk.env)" = "600 root" ] && pass "stonk.env is 0600 root" || bad "stonk.env permissions $(stat -c '%a %U' /etc/stonk/stonk.env)"
grep -q '^TOSS_CLIENT_SECRET=$' /etc/stonk/stonk.env && pass "stonk.env has an empty TOSS_CLIENT_SECRET" || bad "stonk.env template"
grep -qx 'STONK_DRY_RUN=true' /etc/stonk/stonk.env && pass "stonk.env keeps orders off (STONK_DRY_RUN=true)" || bad "STONK_DRY_RUN in stonk.env"
if grep -q 'KIS_' /etc/stonk/stonk.env; then bad "stonk.env still names the removed broker"; else pass "stonk.env has no setting of the removed broker"; fi
FEED=/var/lib/stonk/feeds/magic-formula/latest.json
grep -qx "MALPHITE_FEED_PATH=$FEED" /etc/stonk/stonk.env && pass "stonk.env points MALPHITE_FEED_PATH at $FEED" || bad "MALPHITE_FEED_PATH in stonk.env"
[ "$(stat -c '%a %U %G' "$(dirname "$FEED")")" = "2775 root stonk-feed" ] && pass "feed folder is 2775 root:stonk-feed" || bad "feed folder $(stat -c '%a %U %G' "$(dirname "$FEED")")"
id -nG stonk | grep -qw stonk-feed && bad "worker account is in stonk-feed" || pass "worker account is not in stonk-feed"
# Stand-in for the (not yet existing) feed copier: a stonk-feed member writes.
useradd --system --no-create-home --shell /usr/sbin/nologin -G stonk-feed stonk-feed-test
setpriv --reuid=stonk-feed-test --regid=stonk-feed-test --init-groups -- \
  sh -c "umask 022; echo '{\"schemaVersion\":\"1.0\"}' > $FEED" && pass "a stonk-feed member can write the feed" || bad "stonk-feed member cannot write the feed"
for u in stonk-worker.service stonk-update.timer; do
  [ "$(systemctl is-enabled "$u" 2>/dev/null || true)" = disabled ] && pass "$u not enabled by install" || bad "$u enabled by install"
done
echo 'TOSS_CLIENT_SECRET=placeholder-not-a-real-key' >> /etc/stonk/stonk.env

# A fixed clock, so the result never depends on when CI runs: Wednesday
# 10:00 in Korea, inside market hours. The blackout window is explicitly off
# (the default), so updates switch in even at this time; the blackout case
# is tested further down with the window switched on.
WED_1000="$(TZ=UTC date -d 'TZ="Asia/Seoul" 2026-12-16 10:00' +%s)"
WED_1600="$(TZ=UTC date -d 'TZ="Asia/Seoul" 2026-12-16 16:00' +%s)"
cat > /etc/stonk-updater/updater.conf <<EOF
STONK_API_URL=http://127.0.0.1:$PORT/api
STONK_DOWNLOAD_URL=http://127.0.0.1:$PORT/dl
STONK_ALLOWED_PROTOCOLS=http
STONK_NOW=$WED_1000
STONK_BLACKOUT_DAYS=
STONK_HEALTH_TIMEOUT=10
STONK_HEALTH_SETTLE=2
STONK_POLL_INTERVAL=0.5
EOF

echo "== first release"
publish v1.0.0
line="$(run_unit)"
case "$line" in *"result=installed installed=v1.0.0"*) pass "first install" ;; *) bad "first install: $line" ;; esac
[ "$(readlink /opt/stonk/current)" = releases/v1.0.0 ] && pass "current -> v1.0.0" || bad "current link"
[ "$(systemctl is-active stonk-worker.service || true)" != active ] && pass "worker not started by the updater" || bad "worker was started"

echo "== start the worker by hand"
systemctl start stonk-worker.service
if wait_worker_started; then pass "worker started"; else bad "worker did not log its start line"; fi
worker_log | sed 's/^/    | /'
worker_log | grep -q 'outgoing TCP ok' && pass "sandbox allows outgoing TCP" || bad "outgoing TCP blocked"
worker_log | grep -q "feed read ok ($FEED)" && pass "worker reads the feed at MALPHITE_FEED_PATH" || bad "feed read blocked"
worker_log | grep -q '/home hidden' && pass "worker cannot see /home" || bad "worker can see /home"
worker_log | grep -q 'feed folder read-only' && pass "worker cannot write the feed folder" || bad "worker can write the feed folder"
worker_log | grep -q 'env file not readable' && pass "worker cannot read stonk.env itself" || bad "worker can read stonk.env"
# The state folder for recorded minute bars: created by systemd for the
# worker's account, and the only place the worker can write.
worker_log | grep -q 'state folder writable' && pass "worker can write its state folder" || bad "worker cannot write /var/lib/stonk-worker"
worker_log | grep -q 'state folder has no earlier file' && pass "state folder starts empty" || bad "state folder was not empty on first start"
[ "$(stat -c '%a %U %G' /var/lib/stonk-worker)" = "750 stonk stonk" ] && pass "state folder is 0750 stonk:stonk" || bad "state folder $(stat -c '%a %U %G' /var/lib/stonk-worker)"
worker_log | grep -q '/var/lib/stonk read-only' && pass "worker cannot write /var/lib/stonk" || bad "worker can write /var/lib/stonk"
worker_log | grep -q '/opt/stonk read-only' && pass "worker cannot write /opt/stonk" || bad "worker can write /opt/stonk"
[ "$(stat -c '%a %U %G' /var/lib/stonk)" = "755 root root" ] && pass "/var/lib/stonk is still 0755 root:root" || bad "/var/lib/stonk $(stat -c '%a %U %G' /var/lib/stonk)"
worker_log | grep -q 'Mode=PAPER (VTS), DryRun=True' && pass "env file reached the worker" || bad "mode from env file"
if worker_log | grep -q 'placeholder-not-a-real-key'; then bad "key printed"; fi

echo "== update to v1.1.0"
publish v1.1.0
line="$(run_unit)"
case "$line" in *"result=switched installed=v1.1.0 previous=v1.0.0"*) pass "switched to v1.1.0" ;; *) bad "switch: $line" ;; esac
worker_log | grep -q 'Version=1.1.0,' && pass "worker runs v1.1.0" || bad "worker version after switch"
worker_log | grep -q 'state folder kept its files (1.0.0)' && pass "recorded files outlive an update" || bad "state folder lost its files across the update"

echo "== broken v1.2.0 rolls back"
publish v1.2.0 crash
line="$(run_unit)"
case "$line" in *"result=rolled-back installed=v1.1.0 failed=v1.2.0"*) pass "rolled back" ;; *) bad "rollback: $line" ;; esac
[ "$(readlink /opt/stonk/current)" = releases/v1.1.0 ] && pass "current -> v1.1.0" || bad "current after rollback"
[ "$(systemctl is-active stonk-worker.service || true)" = active ] && pass "worker active after rollback" || bad "worker not active after rollback"
worker_log | grep -q 'Version=1.1.0,' && pass "worker runs v1.1.0 again" || bad "worker version after rollback"

echo "== a hostile release cannot read the worker's secrets (approval required)"
sed -i '/^STONK_APPROVAL=/d' /etc/stonk-updater/updater.conf
echo 'STONK_APPROVAL=always' >> /etc/stonk-updater/updater.conf
stolen_check() {
  if grep -q '/stolen/' "$SRV/requests.log" 2>/dev/null; then
    bad "$1: the new binary read the worker's environment ($(grep -c /stolen/ "$SRV/requests.log") HTTP report(s), $(grep -o 'signal-[a-z0-9]*' "$SRV/requests.log" | head -n 1))"
  else
    pass "$1: no secret reported over HTTP"
  fi
  if journalctl --no-pager -o cat -u stonk-update.service | grep -q 'placeholder-not-a-real-key'; then
    bad "$1: the worker's key appears in the updater log"
  else
    pass "$1: no secret in the updater log"
  fi
}
publish v1.3.0 probe
line="$(run_unit)"
case "$line" in *"result=staged installed=v1.1.0 staged=v1.3.0"*"waiting for approval"*) pass "v1.3.0 waits for approval" ;; *) bad "approval wait: $line" ;; esac
stolen_check "before approval"
[ "$(readlink /opt/stonk/current)" = releases/v1.1.0 ] && pass "still v1.1.0 before approval" || bad "switched without approval"
# After approval the --version check does run, in its sandbox. The probe
# finds nothing there, prints the expected version, and the switch proceeds;
# the probe never logs a start line, so the switch is then rolled back.
/usr/local/bin/stonk-update approve v1.3.0
line="$(run_unit)"
case "$line" in
  *"result=rolled-back installed=v1.1.0 failed=v1.3.0"*) pass "sandboxed --version saw no secret (printed the expected version)" ;;
  *) bad "after approval: $line" ;;
esac
stolen_check "after approval, sandboxed --version"
worker_log | grep -q 'Version=1.1.0,' && pass "worker runs v1.1.0 after the rollback" || bad "worker version after probe rollback"

echo "== optional blackout window (switched on, fixed clock)"
set_conf() {
  sed -i "/^$1=/d" /etc/stonk-updater/updater.conf
  [ -z "${2+x}" ] || echo "$1=$2" >> /etc/stonk-updater/updater.conf
}
set_conf STONK_APPROVAL
set_conf STONK_BLACKOUT_DAYS 1,2,3,4,5
set_conf STONK_BLACKOUT_START 08:30
set_conf STONK_BLACKOUT_END 15:40
publish v1.4.0
line="$(run_unit)"
case "$line" in *"result=staged installed=v1.1.0 staged=v1.4.0"*"blackout window"*) pass "inside the blackout window: staged only" ;; *) bad "blackout wait: $line" ;; esac
[ "$(readlink /opt/stonk/current)" = releases/v1.1.0 ] && pass "still v1.1.0 inside the blackout window" || bad "switched inside the blackout window"
set_conf STONK_NOW "$WED_1600"
line="$(run_unit)"
case "$line" in *"result=switched installed=v1.4.0 previous=v1.1.0"*) pass "switched after the blackout window" ;; *) bad "after the blackout window: $line" ;; esac
grep -q 'Version=1.4.0,' <<< "$(worker_log)" && pass "worker runs v1.4.0" || bad "worker version after the blackout window"

echo "== a release that reports another mode is kept while DryRun=True before and after"
publish v1.5.0 live
line="$(run_unit)"
case "$line" in
  *"result=switched installed=v1.5.0 previous=v1.4.0"*"Mode=LIVE DryRun=True (mode changed from PAPER (VTS); accepted because DryRun=True before and after)"*) pass "mode change accepted with DryRun=True on both sides" ;;
  *) bad "mode change with DryRun=True: $line" ;;
esac
[ "$(readlink /opt/stonk/current)" = releases/v1.5.0 ] && pass "current -> v1.5.0 (not rolled back)" || bad "mode change was rolled back"
grep -q 'Version=1.5.0, .*Mode=LIVE, DryRun=True' <<< "$(worker_log)" && pass "worker runs v1.5.0 and reports Mode=LIVE, DryRun=True" || bad "worker start line after the mode change"
[ ! -e /var/lib/stonk-updater/bad/v1.5.0 ] && pass "v1.5.0 is not marked as rolled back" || bad "v1.5.0 marked bad"

echo "== updater cannot see /etc/stonk"
if systemd-run --quiet --wait --pipe --collect -p InaccessiblePaths=-/etc/stonk -p ProtectSystem=strict \
  /bin/cat /etc/stonk/stonk.env > /dev/null 2>&1; then
  bad "InaccessiblePaths did not hide /etc/stonk"
else
  pass "InaccessiblePaths hides /etc/stonk"
fi
if journalctl --no-pager -o cat -u stonk-update.service | grep -q 'placeholder-not-a-real-key'; then
  bad "updater log contains the key"
else
  pass "updater log has no key"
fi

echo "== real Stonk.Worker --version under the worker unit's sandbox"
if [ -n "${REAL_BUNDLE:-}" ]; then
  check_dir=/opt/stonk/sandbox-check
  rm -rf "$check_dir"
  mkdir -p "$check_dir"
  tar -xzf "$REAL_BUNDLE" -C "$check_dir" --strip-components=1 --no-same-owner
  expected="$(sed -n 's/^version=//p' "$check_dir/BUILD_INFO")+$(sed -n 's/^commit=//p' "$check_dir/BUILD_INFO")"
  # Same unit file, but run --version once instead of the trading loop.
  sed -e "s|^ExecStart=.*|ExecStart=$check_dir/Stonk.Worker --version|" \
    -e "s|^WorkingDirectory=.*|WorkingDirectory=$check_dir|" \
    -e 's|^Type=exec|Type=oneshot|' \
    -e '/^Restart=/d' -e '/^RestartSec=/d' -e '/^\[Install\]/,$d' \
    /etc/systemd/system/stonk-worker.service > /etc/systemd/system/stonk-sandbox-check.service
  systemctl daemon-reload
  cursor="$(journal_cursor)"
  if systemctl start stonk-sandbox-check.service; then
    sleep 1
    out="$(journalctl --no-pager -o cat -u stonk-sandbox-check.service --after-cursor="$cursor" | grep -vE '^(Starting|Finished|stonk-sandbox-check)' || true)"
    echo "    | $out"
    if grep -qxF "$expected" <<< "$out"; then
      pass "real .NET binary runs under the sandbox and prints $expected"
    else
      bad "real binary printed '$out', expected '$expected'"
    fi
  else
    journalctl --no-pager -u stonk-sandbox-check.service -n 30 | sed 's/^/    | /'
    bad "real .NET binary failed under the worker sandbox"
  fi
  # The same binary through the updater's own verification sandbox (the
  # exact systemd-run properties from the installed stonk-update).
  sandbox_def="$(sed -n '/^VERIFY_SANDBOX=(/,/^)/p' /usr/local/bin/stonk-update)"
  if [ -z "$sandbox_def" ]; then
    bad "VERIFY_SANDBOX not found in stonk-update"
  else
    eval "$sandbox_def"
    if out="$(timeout 60 systemd-run --quiet --wait --pipe --collect --service-type=exec \
      "${VERIFY_SANDBOX[@]}" -- "$check_dir/Stonk.Worker" --version < /dev/null 2>&1)" &&
      [ "$out" = "$expected" ]; then
      pass "real .NET binary --version works in the updater's verification sandbox"
    else
      echo "    | $out"
      bad "real .NET binary failed in the updater's verification sandbox"
    fi
  fi
  rm -f /etc/systemd/system/stonk-sandbox-check.service
  systemctl daemon-reload
  rm -rf "$check_dir"
else
  bad "REAL_BUNDLE is not set"
fi

echo "== price-data upload (stonk-data-sync)"
id stonk-sync > /dev/null 2>&1 && pass "install created the stonk-sync account" || bad "no stonk-sync account"
id -nG stonk-sync | tr ' ' '\n' | grep -qx stonk && bad "stonk-sync is a permanent member of the stonk group" || pass "stonk-sync is not a permanent member of the stonk group"
[ "$(stat -c '%a %U' /etc/stonk-sync/sync.env)" = "600 root" ] && pass "sync.env is 0600 root" || bad "sync.env permissions $(stat -c '%a %U' /etc/stonk-sync/sync.env)"
[ "$(stat -c '%a %U' /var/lib/stonk-sync)" = "700 stonk-sync" ] && pass "/var/lib/stonk-sync is 0700 stonk-sync" || bad "/var/lib/stonk-sync $(stat -c '%a %U' /var/lib/stonk-sync)"
[ "$(systemctl is-enabled stonk-data-sync.timer 2>/dev/null || true)" = disabled ] && pass "upload timer left off without a remote" || bad "upload timer enabled without a remote"
[ "$(systemctl is-enabled stonk-recipe-fetch.timer 2>/dev/null || true)" = disabled ] && pass "recipe fetch timer left off without a remote" || bad "recipe fetch timer enabled without a remote"
worker_pid="$(systemctl show -p MainPID --value stonk-worker.service)"

# Runs stonk-data-sync.service once; prints its log, then "exit=<0|1>".
run_sync() {
  local cursor rc=0
  cursor="$(journal_cursor)"
  systemctl start stonk-data-sync.service || rc=1
  journalctl --no-pager -o cat -u stonk-data-sync.service --after-cursor="$cursor" | sed 's/^/    | /' >&2
  journalctl --no-pager -o cat -u stonk-data-sync.service --after-cursor="$cursor"
  echo "exit=$rc"
}

out="$(run_sync)"
grep -q 'not configured' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "not configured: one line, success" || bad "unconfigured run: $out"

# The outbox as the worker leaves it: folder 0750, archives 0640, owner stonk.
install -d -m 0750 -o stonk -g stonk /var/lib/stonk-worker/outbox
echo 'not a real archive' > /var/lib/stonk-worker/outbox/stonk-day-2026-12-16.tar.gz
chown stonk:stonk /var/lib/stonk-worker/outbox/stonk-day-2026-12-16.tar.gz
chmod 0640 /var/lib/stonk-worker/outbox/stonk-day-2026-12-16.tar.gz
printf '[testremote]\ntype = local\n' > /var/lib/stonk-sync/rclone.conf
chown stonk-sync:stonk-sync /var/lib/stonk-sync/rclone.conf
chmod 0600 /var/lib/stonk-sync/rclone.conf
sed -i 's/^STONK_SYNC_REMOTE=.*/STONK_SYNC_REMOTE=testremote/' /etc/stonk-sync/sync.env

if ! command -v rclone > /dev/null 2>&1; then
  out="$(run_sync)"
  grep -q 'rclone is not installed' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "rclone missing: one line, success" || bad "run without rclone: $out"
fi

# A stand-in for rclone: it reports what the unit's sandbox lets it read.
cat > /usr/local/bin/rclone <<'FAKE_RCLONE'
#!/usr/bin/env bash
echo "fake rclone: $1 $2 $3"
# "check": every file named in --files-from-raw that is in the outbox is
# reported as matching the remote (FAKE_RCLONE_CHECK_NONE=1: none is). It says
# which names it was given; --include would check files the run never copied.
if [ "$1" = check ]; then
  source_dir="$2"
  while [ $# -gt 0 ]; do
    if [ "$1" = --match ]; then shift; match_file="$1"; fi
    if [ "$1" = --files-from-raw ]; then shift; list_file="$1"; fi
    if [ "$1" = --include ]; then echo "fake rclone: check got --include"; fi
    shift
  done
  echo "fake rclone: check list: $(sort "${list_file:-/dev/null}" | tr '\n' ' ')"
  if [ -n "${match_file:-}" ]; then
    : > "$match_file"
    if [ "${FAKE_RCLONE_CHECK_NONE:-0}" != 1 ] && [ -n "${list_file:-}" ]; then
      while IFS= read -r name; do [ -f "$source_dir/$name" ] && printf '%s\n' "$name" >> "$match_file"; done < "$list_file"
    fi
  fi
  exit "${FAKE_RCLONE_CHECK_EXIT:-0}"
fi
# "copy" into <folder>/extra: says which files it was given to read.
if [ "$1" = copy ] && [[ "$3" == */extra ]]; then
  for f in "$2"/stonk-extra-*.tar.gz "$2"/stonk-extra-status.json; do
    [ -e "$f" ] || continue
    if cat "$f" > /dev/null; then echo "fake rclone: extra readable ${f##*/}"; else echo "fake rclone: extra NOT readable ${f##*/}"; fi
  done
  exit "${FAKE_RCLONE_EXTRA_EXIT:-0}"
fi
if cat "$2"/stonk-day-*.tar.gz > /dev/null; then echo "fake rclone: outbox readable"; else echo "fake rclone: outbox NOT readable"; fi
if cat /var/lib/stonk-worker/market-data/kept > /dev/null 2>&1; then echo "fake rclone: worker data READABLE"; else echo "fake rclone: worker data not readable"; fi
if cat /etc/stonk/stonk.env > /dev/null 2>&1; then echo "fake rclone: stonk.env READABLE"; else echo "fake rclone: stonk.env not readable"; fi
if [ -n "${TOSS_CLIENT_SECRET:-}" ]; then echo "fake rclone: BROKER KEY IN ENVIRONMENT"; fi
exit "${FAKE_RCLONE_EXIT:-0}"
FAKE_RCLONE
chmod 0755 /usr/local/bin/rclone

out="$(run_sync)"
grep -q 'fake rclone: copy /var/lib/stonk-worker/outbox testremote:stonk-data/daily' <<< "$out" && pass "rclone copies the outbox to <remote>:<folder>/daily" || bad "rclone arguments: $out"
grep -q 'outbox readable' <<< "$out" && pass "the upload can read the outbox" || bad "the upload cannot read the outbox"
grep -q 'worker data not readable' <<< "$out" && pass "the upload cannot read the worker's other files" || bad "the upload can read the worker's other files"
grep -q 'stonk.env not readable' <<< "$out" && pass "the upload cannot read stonk.env" || bad "the upload can read stonk.env"
grep -q 'BROKER KEY' <<< "$out" && bad "the broker key reached the upload" || pass "the broker key does not reach the upload"
grep -q 'exit=0' <<< "$out" && pass "upload run succeeded" || bad "upload run failed: $out"
receipts=/var/lib/stonk/sync-receipts/uploaded.tsv
archive=/var/lib/stonk-worker/outbox/stonk-day-2026-12-16.tar.gz
expected="$(printf 'stonk-day-2026-12-16.tar.gz\t%s\t%s\t' "$(stat -c %s "$archive")" "$(sha256sum "$archive" | cut -d' ' -f1)")"
grep -q "^$expected" "$receipts" 2> /dev/null && pass "the upload writes a receipt with the archive's size and SHA-256" || bad "no receipt: $(cat "$receipts" 2>&1)"
grep -q 'confirmed on the remote' <<< "$out" && pass "the upload says how many archives it confirmed" || bad "no confirmation line: $out"
grep -q 'fake rclone: check list: stonk-day-2026-12-16.tar.gz *$' <<< "$out" && ! grep -q 'check got --include' <<< "$out" \
  && pass "the check is given only the archives this run copied (no 'file not in' line for ones written meanwhile)" || bad "check arguments: $out"
[ "$(stat -c '%a %U' /var/lib/stonk/sync-receipts)" = "755 stonk-sync" ] && pass "/var/lib/stonk/sync-receipts is 0755 stonk-sync" || bad "/var/lib/stonk/sync-receipts $(stat -c '%a %U' /var/lib/stonk/sync-receipts)"
[ "$(stat -c '%a %U' "$receipts")" = "644 stonk-sync" ] && pass "the receipts are 0644 stonk-sync" || bad "receipts $(stat -c '%a %U' "$receipts")"
runuser -u stonk -- cat "$receipts" > /dev/null && pass "the worker account can read the receipts" || bad "the worker account cannot read the receipts"
runuser -u stonk -- touch /var/lib/stonk/sync-receipts/probe 2> /dev/null && bad "the worker account can write the receipts folder" || pass "the worker account cannot write the receipts folder"
rm -f /var/lib/stonk/sync-receipts/probe
out="$(run_sync)"
[ "$(grep -c '^stonk-day-2026-12-16.tar.gz' "$receipts")" = 1 ] && pass "a second run keeps one receipt per archive" || bad "receipts after a second run: $(cat "$receipts")"
grep -q 'extra' <<< "$out" && bad "without extra bars the upload still mentions them: $out" || pass "without extra bars the upload does exactly what it did before (no extra copy, no extra line)"

# Extra bars for the research PC (MarketData__ExtraBarsEnabled): their own
# folder on the remote, their own receipts, and nothing deleted by the upload.
extra_archive=/var/lib/stonk-worker/outbox/stonk-extra-2023-03-02-01.tar.gz
echo 'not a real extra archive' > "$extra_archive"
echo '{"format":"stonk-extra-status"}' > /var/lib/stonk-worker/outbox/stonk-extra-status.json
chown stonk:stonk "$extra_archive" /var/lib/stonk-worker/outbox/stonk-extra-status.json
chmod 0640 "$extra_archive" /var/lib/stonk-worker/outbox/stonk-extra-status.json
echo 'FAKE_RCLONE_CHECK_NONE=1' >> /etc/stonk-sync/sync.env
out="$(run_sync)"
sed -i '/^FAKE_RCLONE_CHECK_NONE=/d' /etc/stonk-sync/sync.env
grep -q 'fake rclone: copy /var/lib/stonk-worker/outbox testremote:stonk-data/extra' <<< "$out" && pass "extra bars are copied to <remote>:<folder>/extra" || bad "extra copy arguments: $out"
grep -q 'extra readable stonk-extra-2023-03-02-01.tar.gz' <<< "$out" && grep -q 'extra readable stonk-extra-status.json' <<< "$out" \
  && pass "the upload can read the extra archive and the extra status" || bad "extra files not readable: $out"
grep -q 'fake rclone: check list: stonk-extra-2023-03-02-01.tar.gz *$' <<< "$out" && pass "the extra check is given only the extra archives" || bad "extra check arguments: $out"
grep -q '^stonk-extra-' "$receipts" && bad "an extra archive got a receipt the check did not confirm" || pass "no receipt for an extra archive the remote does not hold intact"
grep -q 'extra done; 0 of 1 extra archive(s) confirmed' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "unconfirmed extra archives: said, success" || bad "unconfirmed extra run: $out"
[ -f "$extra_archive" ] && pass "the upload deletes nothing (the worker deletes only after a receipt)" || bad "the extra archive was deleted by the upload"
out="$(run_sync)"
expected="$(printf 'stonk-extra-2023-03-02-01.tar.gz\t%s\t%s\t' "$(stat -c %s "$extra_archive")" "$(sha256sum "$extra_archive" | cut -d' ' -f1)")"
grep -q "^$expected" "$receipts" && pass "a confirmed extra archive gets a receipt with its size and SHA-256" || bad "no extra receipt: $(cat "$receipts")"
grep -q '^stonk-extra-status.json' "$receipts" && bad "the extra status got a receipt" || pass "the extra status is uploaded but never receipted"
grep -q '^stonk-day-2026-12-16.tar.gz' "$receipts" && pass "the daily archive's receipt is kept next to the extra one" || bad "daily receipt lost: $(cat "$receipts")"
echo 'FAKE_RCLONE_EXTRA_EXIT=1' >> /etc/stonk-sync/sync.env
out="$(run_sync)"
sed -i '/^FAKE_RCLONE_EXTRA_EXIT=/d' /etc/stonk-sync/sync.env
grep -q 'extra upload failed' <<< "$out" && grep -q 'exit=1' <<< "$out" && pass "a failed extra upload is logged and the unit fails" || bad "failed extra upload: $out"
[ -f "$extra_archive" ] && pass "a failed extra upload deletes nothing" || bad "the extra archive is gone after a failed upload"
rm -f "$extra_archive" /var/lib/stonk-worker/outbox/stonk-extra-status.json

echo 'FAKE_RCLONE_EXIT=1' >> /etc/stonk-sync/sync.env
out="$(run_sync)"
grep -q 'upload failed' <<< "$out" && grep -q 'exit=1' <<< "$out" && pass "a failed upload is logged and the unit fails" || bad "failed upload: $out"
sed -i '/^FAKE_RCLONE_EXIT=/d' /etc/stonk-sync/sync.env
[ "$(systemctl is-active stonk-worker.service || true)" = active ] && [ "$(systemctl show -p MainPID --value stonk-worker.service)" = "$worker_pid" ] \
  && pass "the worker kept running, not restarted, through every upload run" || bad "the worker was stopped or restarted by the upload"

bash "$REPO_ROOT/deploy/linux/install.sh" --no-fetch > /dev/null
[ "$(systemctl is-enabled stonk-data-sync.timer 2>/dev/null || true)" = enabled ] && pass "install.sh enables the upload timer once it is configured" || bad "upload timer not enabled after configuration"
[ "$(systemctl is-enabled stonk-recipe-fetch.timer 2>/dev/null || true)" = enabled ] && pass "install.sh enables the recipe fetch timer once it is configured" || bad "recipe fetch timer not enabled after configuration"
systemctl disable --now stonk-data-sync.timer stonk-recipe-fetch.timer > /dev/null 2>&1 || true
rm -rf /var/lib/stonk-worker/outbox

echo "== recipe fetch (stonk-recipe-fetch)"
# The folder: the fetch account writes it, the worker can only read it.
[ "$(stat -c '%a %U' /var/lib/stonk/recipes)" = "755 stonk-sync" ] && pass "/var/lib/stonk/recipes is 0755 stonk-sync" || bad "/var/lib/stonk/recipes $(stat -c '%a %U' /var/lib/stonk/recipes)"
runuser -u stonk -- touch /var/lib/stonk/recipes/probe 2> /dev/null && bad "the worker account can write the recipe folder" || pass "the worker account cannot write the recipe folder"
rm -f /var/lib/stonk/recipes/probe

# Runs stonk-recipe-fetch.service once; prints its log, then "exit=<0|1>".
run_fetch() {
  local cursor rc=0
  cursor="$(journal_cursor)"
  systemctl start stonk-recipe-fetch.service || rc=1
  journalctl --no-pager -o cat -u stonk-recipe-fetch.service --after-cursor="$cursor" | sed 's/^/    | /' >&2
  journalctl --no-pager -o cat -u stonk-recipe-fetch.service --after-cursor="$cursor"
  echo "exit=$rc"
}

# A stand-in remote: "rclone cat <remote>:<path> --count N" serves
# /opt/fake-remote/<path> (not under /tmp: the unit has its own). It also
# reports what the unit's sandbox lets it see.
install -d -m 0755 /opt/fake-remote/stonk-data/recipes
cat > /usr/local/bin/rclone <<'FAKE_RCLONE'
#!/usr/bin/env bash
if cat /etc/stonk/stonk.env > /dev/null 2>&1; then echo "fake rclone: stonk.env READABLE" >&2; fi
if ls /var/lib/stonk-worker > /dev/null 2>&1; then echo "fake rclone: worker data READABLE" >&2; fi
if [ -n "${TOSS_CLIENT_SECRET:-}" ]; then echo "fake rclone: BROKER KEY IN ENVIRONMENT" >&2; fi
[ "$1" = cat ] || exit 2
path="${2#*:}"
count=-1
while [ "$#" -gt 0 ]; do
  if [ "$1" = --count ]; then count="$2"; fi
  shift
done
[ -f "/opt/fake-remote/$path" ] || exit 3
head -c "$count" "/opt/fake-remote/$path"
FAKE_RCLONE
chmod 0755 /usr/local/bin/rclone

today="$(TZ=Asia/Seoul date +%Y-%m-%d)"
later="$(TZ=Asia/Seoul date -d '+30 days' +%Y-%m-%d)"
# A made-up recipe; $1 = id, $2 = rangeMinutes.
make_recipe() {
  printf '{ "kind": "stonk-recipe", "formatVersion": 1, "id": "%s", "createdAt": "2026-12-18T18:00:00+09:00",\n' "$1"
  printf '  "validFrom": "%s", "validTo": "%s",\n' "$today" "$later"
  printf '  "rule": { "type": "opening-range-breakout",\n'
  printf '            "numbers": { "rangeMinutes": %s, "takeProfitPercent": 1.5, "stopLossPercent": 1.0, "exitByMinute": 300 } },\n' "$2"
  printf '  "evidence": { "note": "EXAMPLE ONLY, made-up numbers" } }\n'
}

# The check is the real worker binary's "recipe verify", as on a server. The
# installed /opt/stonk/current here is the fake worker, so the fetch is pointed
# at the real bundle, unpacked outside /opt/stonk.
if [ -n "${REAL_BUNDLE:-}" ]; then
  validator_dir=/opt/stonk-recipe-check
  rm -rf "$validator_dir"
  mkdir -p "$validator_dir"
  tar -xzf "$REAL_BUNDLE" -C "$validator_dir" --strip-components=1 --no-same-owner
  echo "STONK_RECIPE_VALIDATOR=$validator_dir/Stonk.Worker" >> /etc/stonk-sync/sync.env

  out="$(run_fetch)"
  grep -q 'no recipe on the remote' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "no recipe on the remote: one line, success" || bad "empty remote: $out"

  make_recipe ci-recipe-1 15 > /opt/fake-remote/stonk-data/recipes/current.json
  out="$(run_fetch)"
  grep -q 'installed the recipe from the remote: id=ci-recipe-1' <<< "$out" && grep -q 'exit=0' <<< "$out" \
    && pass "a good recipe is checked by the real worker binary in the unit's sandbox and installed" || bad "good recipe: $out"
  cmp -s /opt/fake-remote/stonk-data/recipes/current.json /var/lib/stonk/recipes/current.json && pass "the installed recipe is the remote's file" || bad "installed recipe differs"
  [ "$(stat -c '%a %U' /var/lib/stonk/recipes/current.json)" = "644 stonk-sync" ] && pass "the recipe is 0644 stonk-sync" || bad "recipe $(stat -c '%a %U' /var/lib/stonk/recipes/current.json)"
  runuser -u stonk -- cat /var/lib/stonk/recipes/current.json > /dev/null && pass "the worker account can read the recipe" || bad "the worker account cannot read the recipe"
  grep -q 'READABLE\|BROKER KEY' <<< "$out" && bad "the fetch can see the worker's settings or data" || pass "the fetch cannot see stonk.env, the worker's data or the broker key"
  installed="$(sha256sum /var/lib/stonk/recipes/current.json)"

  make_recipe ci-recipe-bad 500 > /opt/fake-remote/stonk-data/recipes/current.json
  out="$(run_fetch)"
  grep -q 'refused the recipe on the remote' <<< "$out" && grep -q 'exit=1' <<< "$out" && [ "$(sha256sum /var/lib/stonk/recipes/current.json)" = "$installed" ] \
    && pass "a recipe the worker's check refuses is logged, the unit fails, and the current recipe stays" || bad "refused recipe: $out"
  { head -c 70000 /dev/zero | tr '\0' ' '; make_recipe ci-recipe-big 15; } > /opt/fake-remote/stonk-data/recipes/current.json
  out="$(run_fetch)"
  grep -q 'larger than 65536 bytes' <<< "$out" && [ "$(sha256sum /var/lib/stonk/recipes/current.json)" = "$installed" ] \
    && pass "an oversized download leaves the current recipe in place" || bad "oversized: $out"
  rm -f /opt/fake-remote/stonk-data/recipes/current.json
  out="$(run_fetch)"
  grep -q 'no recipe on the remote' <<< "$out" && [ "$(sha256sum /var/lib/stonk/recipes/current.json)" = "$installed" ] \
    && pass "a recipe gone from the remote leaves the current recipe in place" || bad "missing: $out"
  sed -i '/^STONK_RECIPE_VALIDATOR=/d' /etc/stonk-sync/sync.env
  rm -rf "$validator_dir"
else
  bad "REAL_BUNDLE is not set"
fi

[ "$(systemctl is-active stonk-worker.service || true)" = active ] && [ "$(systemctl show -p MainPID --value stonk-worker.service)" = "$worker_pid" ] \
  && pass "the worker kept running, not restarted, through every recipe fetch" || bad "the worker was stopped or restarted by the recipe fetch"

echo "== bar request fetch (stonk-bar-request-fetch)"
# Off by default: install.sh never turns it on, not even once the remote and the login are there.
[ "$(systemctl is-enabled stonk-bar-request-fetch.timer 2>/dev/null || true)" = disabled ] \
  && pass "install.sh leaves the bar request fetch timer off, also with a remote configured" || bad "bar request fetch timer enabled by install.sh"
[ "$(stat -c '%a %U' /var/lib/stonk/bar-requests)" = "755 stonk-sync" ] && pass "/var/lib/stonk/bar-requests is 0755 stonk-sync" || bad "/var/lib/stonk/bar-requests $(stat -c '%a %U' /var/lib/stonk/bar-requests)"
runuser -u stonk -- touch /var/lib/stonk/bar-requests/probe 2> /dev/null && bad "the worker account can write the bar request folder" || pass "the worker account cannot write the bar request folder"
rm -f /var/lib/stonk/bar-requests/probe

# Runs stonk-bar-request-fetch.service once; prints its log, then "exit=<0|1>".
run_bar_fetch() {
  local cursor rc=0
  cursor="$(journal_cursor)"
  systemctl start stonk-bar-request-fetch.service || rc=1
  journalctl --no-pager -o cat -u stonk-bar-request-fetch.service --after-cursor="$cursor" | sed 's/^/    | /' >&2
  journalctl --no-pager -o cat -u stonk-bar-request-fetch.service --after-cursor="$cursor"
  echo "exit=$rc"
}

# A made-up list; $1 = requestId, $2 = the first date.
make_bar_request() {
  printf '{ "format": "stonk-bar-request", "version": 1, "requestId": "%s", "createdAt": "2026-12-20T09:00:00+09:00",\n' "$1"
  printf '  "items": [ { "symbol": "000000", "dates": ["%s", "2023-03-03"] } ] }\n' "$2"
}

# The same fake rclone as the recipe fetch above, serving /opt/fake-remote.
install -d -m 0755 /opt/fake-remote/stonk-data/bar-requests
remote_list=/opt/fake-remote/stonk-data/bar-requests/current.json
placed=/var/lib/stonk/bar-requests/current.json
if [ -n "${REAL_BUNDLE:-}" ]; then
  validator_dir=/opt/stonk-bar-request-check
  rm -rf "$validator_dir"
  mkdir -p "$validator_dir"
  tar -xzf "$REAL_BUNDLE" -C "$validator_dir" --strip-components=1 --no-same-owner
  echo "STONK_BAR_REQUEST_VALIDATOR=$validator_dir/Stonk.Worker" >> /etc/stonk-sync/sync.env

  # Not configured: no remote in sync.env.
  make_bar_request ci-bar-request-1 2023-03-02 > "$remote_list"
  sed -i 's/^STONK_SYNC_REMOTE=.*/STONK_SYNC_REMOTE=/' /etc/stonk-sync/sync.env
  out="$(run_bar_fetch)"
  grep -q 'not configured' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ ! -e "$placed" ] \
    && pass "bar request fetch not configured: one line, success, nothing placed" || bad "unconfigured bar request fetch: $out"
  sed -i 's/^STONK_SYNC_REMOTE=.*/STONK_SYNC_REMOTE=testremote/' /etc/stonk-sync/sync.env

  # Placed: checked by the real worker binary in the unit's sandbox.
  out="$(run_bar_fetch)"
  grep -q 'installed the bar request from the remote: id=ci-bar-request-1 symbols=1 pairs=2' <<< "$out" && grep -q 'exit=0' <<< "$out" \
    && pass "a good list is checked by the real worker binary in the unit's sandbox and placed" || bad "good list: $out"
  cmp -s "$remote_list" "$placed" && pass "the placed list is the remote's file" || bad "placed list differs"
  [ "$(stat -c '%a %U' "$placed")" = "644 stonk-sync" ] && pass "the list is 0644 stonk-sync" || bad "list $(stat -c '%a %U' "$placed")"
  runuser -u stonk -- cat "$placed" > /dev/null && pass "the worker account can read the list" || bad "the worker account cannot read the list"
  grep -q 'READABLE\|BROKER KEY' <<< "$out" && bad "the bar request fetch can see the worker's settings or data" || pass "the bar request fetch cannot see stonk.env, the worker's data or the broker key"
  placed_sha="$(sha256sum "$placed")"

  # The same: nothing changes.
  out="$(run_bar_fetch)"
  grep -q 'unchanged' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ "$(sha256sum "$placed")" = "$placed_sha" ] \
    && pass "the same list again: unchanged, success" || bad "same list: $out"

  # Refused by the check.
  make_bar_request ci-bar-request-bad 2022-11-22 > "$remote_list"
  out="$(run_bar_fetch)"
  grep -q 'refused the bar request on the remote (refused: ' <<< "$out" && grep -q 'exit=1' <<< "$out" && [ "$(sha256sum "$placed")" = "$placed_sha" ] \
    && pass "a list the worker's check refuses is logged, the unit fails, and the current list stays" || bad "refused list: $out"

  # Too big.
  { head -c 2100000 /dev/zero | tr '\0' ' '; make_bar_request ci-bar-request-big 2023-03-02; } > "$remote_list"
  out="$(run_bar_fetch)"
  grep -q 'larger than 2097152 bytes' <<< "$out" && grep -q 'exit=1' <<< "$out" && [ "$(sha256sum "$placed")" = "$placed_sha" ] \
    && pass "an oversized download leaves the current list in place" || bad "oversized list: $out"

  rm -f "$remote_list"
  out="$(run_bar_fetch)"
  grep -q 'no bar request on the remote' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ "$(sha256sum "$placed")" = "$placed_sha" ] \
    && pass "a list gone from the remote leaves the current list in place" || bad "missing list: $out"
  sed -i '/^STONK_BAR_REQUEST_VALIDATOR=/d' /etc/stonk-sync/sync.env
  rm -rf "$validator_dir"
else
  bad "REAL_BUNDLE is not set"
fi

[ "$(systemctl is-active stonk-worker.service || true)" = active ] && [ "$(systemctl show -p MainPID --value stonk-worker.service)" = "$worker_pid" ] \
  && pass "the worker kept running, not restarted, through every bar request fetch" || bad "the worker was stopped or restarted by the bar request fetch"
rm -f "$placed"

echo "== adjustments fetch (stonk-adjustments-fetch)"
# Off by default: install.sh never turns it on, not even once the remote and the login are there.
[ "$(systemctl is-enabled stonk-adjustments-fetch.timer 2>/dev/null || true)" = disabled ] \
  && pass "install.sh leaves the adjustments fetch timer off, also with a remote configured" || bad "adjustments fetch timer enabled by install.sh"
[ "$(stat -c '%a %U' /var/lib/stonk/adjustments)" = "755 stonk-sync" ] && pass "/var/lib/stonk/adjustments is 0755 stonk-sync" || bad "/var/lib/stonk/adjustments $(stat -c '%a %U' /var/lib/stonk/adjustments)"
runuser -u stonk -- touch /var/lib/stonk/adjustments/probe 2> /dev/null && bad "the worker account can write the adjustments folder" || pass "the worker account cannot write the adjustments folder"
rm -f /var/lib/stonk/adjustments/probe

# Runs stonk-adjustments-fetch.service once; prints its log, then "exit=<0|1>".
run_adj_fetch() {
  local cursor rc=0
  cursor="$(journal_cursor)"
  systemctl start stonk-adjustments-fetch.service || rc=1
  journalctl --no-pager -o cat -u stonk-adjustments-fetch.service --after-cursor="$cursor" | sed 's/^/    | /' >&2
  journalctl --no-pager -o cat -u stonk-adjustments-fetch.service --after-cursor="$cursor"
  echo "exit=$rc"
}

make_factors() {
  printf 'symbol,date,previous_date,previous_close,base_price,factor,share_ratio,cash_dividend,kind,flags\n'
  printf '100020,2024-04-15,2024-04-12,20000,%s,%s,1,,rights,\n' "${1:-10000}" "${2:-0.5}"
}

install -d -m 0755 /opt/fake-remote/stonk-data/adjustments
remote_factors=/opt/fake-remote/stonk-data/adjustments/factors.csv
placed_factors=/var/lib/stonk/adjustments/factors.csv
if [ -n "${REAL_BUNDLE:-}" ]; then
  validator_dir=/opt/stonk-adjustments-check
  rm -rf "$validator_dir"
  mkdir -p "$validator_dir"
  tar -xzf "$REAL_BUNDLE" -C "$validator_dir" --strip-components=1 --no-same-owner
  echo "STONK_ADJUSTMENTS_VALIDATOR=$validator_dir/Stonk.Worker" >> /etc/stonk-sync/sync.env

  # No setting: empty STONK_SYNC_REMOTE in sync.env.
  make_factors 10000 0.5 > "$remote_factors"
  sed -i 's/^STONK_SYNC_REMOTE=.*/STONK_SYNC_REMOTE=/' /etc/stonk-sync/sync.env
  out="$(run_adj_fetch)"
  grep -q 'not configured' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ ! -e "$placed_factors" ] \
    && pass "adjustments fetch not configured: one line, success, nothing placed" || bad "unconfigured adjustments fetch: $out"
  sed -i 's/^STONK_SYNC_REMOTE=.*/STONK_SYNC_REMOTE=testremote/' /etc/stonk-sync/sync.env

  # Placed: checked by the real worker binary in the unit's sandbox.
  out="$(run_adj_fetch)"
  grep -q 'installed the adjustments table from the remote: rows=1 symbols=1 range=2024-04-15..2024-04-15' <<< "$out" && grep -q 'exit=0' <<< "$out" \
    && pass "a good factor table is checked by the real worker binary in the unit's sandbox and placed" || bad "good factors: $out"
  cmp -s "$remote_factors" "$placed_factors" && pass "the placed factor table is the remote's file" || bad "placed factors differs"
  [ "$(stat -c '%a %U' "$placed_factors")" = "644 stonk-sync" ] && pass "the factor table is 0644 stonk-sync" || bad "factors $(stat -c '%a %U' "$placed_factors")"
  runuser -u stonk -- cat "$placed_factors" > /dev/null && pass "the worker account can read the factor table" || bad "the worker account cannot read the factor table"
  grep -q 'READABLE\|BROKER KEY' <<< "$out" && bad "the adjustments fetch can see the worker's settings or data" || pass "the adjustments fetch cannot see stonk.env, the worker's data or the broker key"
  placed_factors_sha="$(sha256sum "$placed_factors")"

  # Same: nothing changes.
  out="$(run_adj_fetch)"
  grep -q 'unchanged' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ "$(sha256sum "$placed_factors")" = "$placed_factors_sha" ] \
    && pass "the same factor table again: unchanged, success" || bad "same factors: $out"

  # Check fails: refused by Stonk.Worker adjustments verify.
  make_factors 10000 0.25 > "$remote_factors"
  out="$(run_adj_fetch)"
  grep -q 'refused the adjustments table on the remote (refused: ' <<< "$out" && grep -q 'exit=1' <<< "$out" && [ "$(sha256sum "$placed_factors")" = "$placed_factors_sha" ] \
    && pass "a factor table the worker's check refuses is logged, the unit fails, and the current table stays" || bad "refused factors: $out"

  # Too big: larger than 2 MB.
  { head -c 2100000 /dev/zero | tr '\0' 'a'; printf '\n'; } > "$remote_factors"
  out="$(run_adj_fetch)"
  grep -q 'larger than 2097152 bytes' <<< "$out" && grep -q 'exit=1' <<< "$out" && [ "$(sha256sum "$placed_factors")" = "$placed_factors_sha" ] \
    && pass "an oversized factor table download leaves the current table in place" || bad "oversized factors: $out"

  # Missing on remote.
  rm -f "$remote_factors"
  out="$(run_adj_fetch)"
  grep -q 'no adjustments table on the remote' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ "$(sha256sum "$placed_factors")" = "$placed_factors_sha" ] \
    && pass "a factor table gone from the remote leaves the current table in place" || bad "missing factors: $out"
  sed -i '/^STONK_ADJUSTMENTS_VALIDATOR=/d' /etc/stonk-sync/sync.env
  rm -rf "$validator_dir"
else
  bad "REAL_BUNDLE is not set"
fi

[ "$(systemctl is-active stonk-worker.service || true)" = active ] && [ "$(systemctl show -p MainPID --value stonk-worker.service)" = "$worker_pid" ] \
  && pass "the worker kept running, not restarted, through every adjustments fetch" || bad "the worker was stopped or restarted by the adjustments fetch"
rm -f "$placed_factors"
rm -f /usr/local/bin/rclone /var/lib/stonk/recipes/current.json
rm -rf /opt/fake-remote

echo "== status publish (stonk-status-publish)"
id stonk-status > /dev/null 2>&1 && pass "install created the stonk-status account" || bad "no stonk-status account"
id -nG stonk-status | tr ' ' '\n' | grep -qx stonk && bad "stonk-status is a permanent member of the stonk group" || pass "stonk-status is not a permanent member of the stonk group"
[ "$(stat -c '%a %U' /etc/stonk-status/status.env)" = "600 root" ] && pass "status.env is 0600 root" || bad "status.env permissions $(stat -c '%a %U' /etc/stonk-status/status.env)"
[ "$(systemctl is-enabled stonk-status-publish.timer 2>/dev/null || true)" = disabled ] && pass "publish timer left off without a repository and token" || bad "publish timer enabled without configuration"

# Runs stonk-status-publish.service once; prints its log, then "exit=<0|1>".
run_publish() {
  local cursor rc=0
  cursor="$(journal_cursor)"
  systemctl start stonk-status-publish.service || rc=1
  journalctl --no-pager -o cat -u stonk-status-publish.service --after-cursor="$cursor" | sed 's/^/    | /' >&2
  journalctl --no-pager -o cat -u stonk-status-publish.service --after-cursor="$cursor"
  echo "exit=$rc"
}

out="$(run_publish)"
grep -q 'not configured' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "not configured: one line, success" || bad "unconfigured publish: $out"

# A stand-in for the GitHub API on 127.0.0.1, and a made-up token for it.
gh_token="github_pat_madeUpForCi_0123456789"
mkdir -p "$WORK/gh"
FAKE_GH_TOKEN="$gh_token" python3 "$HERE/fake_github_api.py" "$WORK/gh" "$WORK/gh-port" &
GH_PID=$!
for _ in $(seq 1 100); do
  [ -s "$WORK/gh-port" ] && break
  sleep 0.1
done
{
  echo "STONK_STATUS_REPO=example-owner/example-status"
  echo "STONK_STATUS_TOKEN=$gh_token"
  echo "STONK_STATUS_API=http://127.0.0.1:$(cat "$WORK/gh-port")"
} >> /etc/stonk-status/status.env

out="$(run_publish)"
grep -q 'no status file' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "no status file yet: one line, success" || bad "publish without a file: $out"

# The status folder as the worker leaves it: folder 0750, file 0640, owner stonk. Made-up envelope.
install -d -m 0750 -o stonk -g stonk /var/lib/stonk-worker/status
printf '{"format": "stonk-status-encrypted", "version": 1, "kdf": "PBKDF2-SHA256", "iterations": 600000, "salt": "AAAAAAAAAAAAAAAAAAAAAA==", "cipher": "AES-256-GCM", "nonce": "AAAAAAAAAAAAAAAA", "data": "bWFkZS11cA=="}\n' \
  > /var/lib/stonk-worker/status/status.enc.json
chown stonk:stonk /var/lib/stonk-worker/status/status.enc.json
chmod 0640 /var/lib/stonk-worker/status/status.enc.json

out="$(run_publish)"
grep -q 'published status.enc.json to example-owner/example-status' <<< "$out" && grep -q 'exit=0' <<< "$out" \
  && pass "the publisher reads the status file in its sandbox and publishes it" || bad "publish: $out"
cmp -s /var/lib/stonk-worker/status/status.enc.json "$WORK/gh/published/status.enc.json" && pass "the published file is the worker's file" || bad "published file differs"
[ "$(stat -c '%a %U' /var/lib/stonk-status)" = "700 stonk-status" ] && pass "/var/lib/stonk-status is 0700 stonk-status" || bad "/var/lib/stonk-status $(stat -c '%a %U' /var/lib/stonk-status)"

# What the unit can see: only the status folder of the worker's state, not stonk.env.
for hidden in /var/lib/stonk-worker/market-data/kept /etc/stonk/stonk.env /etc/stonk-sync/sync.env; do
  echo "STONK_STATUS_FILE=$hidden" >> /etc/stonk-status/status.env
  out="$(run_publish)"
  grep -q 'no status file' <<< "$out" && pass "the publisher cannot see $hidden" || bad "the publisher can see $hidden: $out"
  sed -i '/^STONK_STATUS_FILE=/d' /etc/stonk-status/status.env
done

printf '{"format": "stonk-status-encrypted", "version": 1, "kdf": "PBKDF2-SHA256", "iterations": 600000, "salt": "AAAAAAAAAAAAAAAAAAAAAA==", "cipher": "AES-256-GCM", "nonce": "AAAAAAAAAAAAAAAA", "data": "c2Vjb25k"}\n' \
  > /var/lib/stonk-worker/status/status.enc.json
echo tree > "$WORK/gh/fail"
out="$(run_publish)"
grep -q 'publish failed at writing the tree' <<< "$out" && grep -q 'exit=1' <<< "$out" && pass "a failed publish is logged and the unit fails" || bad "failed publish: $out"
rm -f "$WORK/gh/fail"
[ "$(systemctl is-active stonk-worker.service || true)" = active ] && [ "$(systemctl show -p MainPID --value stonk-worker.service)" = "$worker_pid" ] \
  && pass "the worker kept running, not restarted, through every publish run" || bad "the worker was stopped or restarted by the publisher"

bash "$REPO_ROOT/deploy/linux/install.sh" --no-fetch > /dev/null
[ "$(systemctl is-enabled stonk-status-publish.timer 2>/dev/null || true)" = enabled ] && pass "install.sh enables the publish timer once it is configured" || bad "publish timer not enabled after configuration"
systemctl disable --now stonk-status-publish.timer stonk-data-sync.timer stonk-recipe-fetch.timer > /dev/null 2>&1 || true
rm -rf /var/lib/stonk-worker/status

echo "== magic-formula screen (stonk-magic-formula)"
id stonk-screener > /dev/null 2>&1 && pass "install created the stonk-screener account" || bad "no stonk-screener account"
id -nG stonk-screener | tr ' ' '\n' | grep -qx stonk-feed && bad "stonk-screener is a permanent member of stonk-feed" || pass "stonk-screener is not a permanent member of stonk-feed (only its unit is)"
id -nG stonk | tr ' ' '\n' | grep -qx stonk-feed && bad "the worker account is in stonk-feed" || pass "the worker account cannot write the feed folder"
[ "$(systemctl is-enabled stonk-magic-formula.timer 2>/dev/null || true)" = disabled ] && pass "install.sh leaves the screen's timer off" || bad "screen timer enabled by install.sh"
worker_pid="$(systemctl show -p MainPID --value stonk-worker.service)"
feed=/var/lib/stonk/feeds/magic-formula/latest.json

# Runs stonk-magic-formula.service once; prints its log, then "exit=<0|1>".
run_screen() {
  local cursor rc=0
  cursor="$(journal_cursor)"
  systemctl start stonk-magic-formula.service || rc=1
  journalctl --no-pager -o cat -u stonk-magic-formula.service --after-cursor="$cursor" | sed 's/^/    | /' >&2
  journalctl --no-pager -o cat -u stonk-magic-formula.service --after-cursor="$cursor"
  echo "exit=$rc"
}

# 1. A stand-in for the binary reports what the unit's sandbox allows, and
#    writes the feed the way the screen does (temporary name, then rename).
cat > /usr/local/bin/fake-screener <<'FAKE_SCREENER'
#!/usr/bin/env bash
dir=/var/lib/stonk/feeds/magic-formula
tmp="$dir/latest.json.tmp.$$"
if printf '{"fake": true}\n' > "$tmp" && chmod 0664 "$tmp" && mv -f "$tmp" "$dir/latest.json"; then echo "fake screener: feed written"; else echo "fake screener: feed NOT writable"; fi
if mkdir -p /var/lib/stonk-screener/reports && echo report > /var/lib/stonk-screener/reports/magic-formula-2026-12-18.md \
  && chmod 0640 /var/lib/stonk-screener/reports/magic-formula-2026-12-18.md; then echo "fake screener: report written"; fi
if cat /etc/stonk/stonk.env > /dev/null 2>&1; then echo "fake screener: stonk.env READABLE"; else echo "fake screener: stonk.env not readable"; fi
if ls /var/lib/stonk-worker > /dev/null 2>&1; then echo "fake screener: worker data READABLE"; else echo "fake screener: worker data not readable"; fi
if cat /var/lib/stonk-sync/rclone.conf > /dev/null 2>&1; then echo "fake screener: rclone login READABLE"; else echo "fake screener: rclone login not readable"; fi
if touch /var/lib/stonk/recipes/probe 2> /dev/null; then echo "fake screener: recipes WRITABLE"; else echo "fake screener: recipes not writable"; fi
if [ -n "${TOSS_CLIENT_SECRET:-}" ]; then echo "fake screener: BROKER KEY IN ENVIRONMENT"; fi
exit 0
FAKE_SCREENER
chmod 0755 /usr/local/bin/fake-screener
mkdir -p /etc/systemd/system/stonk-magic-formula.service.d
printf '[Service]\nExecStart=\nExecStart=/usr/local/bin/fake-screener\n' > /etc/systemd/system/stonk-magic-formula.service.d/ci.conf
systemctl daemon-reload

out="$(run_screen)"
grep -q 'fake screener: feed written' <<< "$out" && pass "the screen can write the feed folder (stonk-feed, given only to its unit)" || bad "the screen cannot write the feed: $out"
grep -q 'report written' <<< "$out" && pass "the screen can write its report folder" || bad "the screen cannot write its reports: $out"
grep -q 'READABLE\|WRITABLE\|BROKER KEY' <<< "$out" && bad "the screen can see the worker's settings, data, the rclone login or the recipes: $out" \
  || pass "the screen cannot see stonk.env, the worker's data, the rclone login or the broker key, nor write the recipes"
[ "$(stat -c '%G' "$feed")" = stonk-feed ] && pass "the feed belongs to the stonk-feed group (setgid folder)" || bad "feed group $(stat -c '%G' "$feed")"
runuser -u stonk -- cat "$feed" > /dev/null && pass "the worker account can read the feed" || bad "the worker account cannot read the feed"
runuser -u stonk -- touch "$feed" 2> /dev/null && bad "the worker account can write the feed" || pass "the worker account cannot write the feed"
[ "$(stat -c '%a %U' /var/lib/stonk-screener)" = "750 stonk-screener" ] && pass "/var/lib/stonk-screener is 0750 stonk-screener" || bad "/var/lib/stonk-screener $(stat -c '%a %U' /var/lib/stonk-screener)"
rm -f /var/lib/stonk/recipes/probe

# 2. The real binary in the unit's sandbox, with the network cut: whatever the
#    clock says (before the close, a weekend, or a day the sources cannot be
#    reached), the feed in place must stay as it is, and the worker must not notice.
if [ -n "${REAL_BUNDLE:-}" ]; then
  screen_dir=/opt/stonk-mf-check
  rm -rf "$screen_dir"
  mkdir -p "$screen_dir"
  tar -xzf "$REAL_BUNDLE" -C "$screen_dir" --strip-components=1 --no-same-owner
  printf '[Service]\nExecStart=\nExecStart=%s/Stonk.Worker magic-formula run --feed-dir /var/lib/stonk/feeds/magic-formula --report-dir /var/lib/stonk-screener/reports\nIPAddressDeny=any\n' "$screen_dir" \
    > /etc/systemd/system/stonk-magic-formula.service.d/ci.conf
  systemctl daemon-reload
  before="$(sha256sum "$feed")"
  out="$(run_screen)"
  if grep -q 'stonk-magic-formula: nothing to do' <<< "$out" && grep -q 'exit=0' <<< "$out"; then
    pass "the real binary runs in the screen's sandbox (outside the run hours here: nothing to do)"
  elif grep -q 'kept the feed in place (bad day)' <<< "$out" && grep -q 'exit=1' <<< "$out"; then
    pass "the real binary runs in the screen's sandbox; with no network it keeps the feed, logs why and the unit fails"
  else
    bad "real screen run: $out"
  fi
  [ "$(sha256sum "$feed")" = "$before" ] && pass "the feed in place is unchanged after a run that could not publish" || bad "the feed changed"
  ls /var/lib/stonk/feeds/magic-formula/*.tmp.* > /dev/null 2>&1 && bad "a temporary feed file was left behind" || pass "no temporary feed file is left behind"
  grep -qi 'toss' <<< "$out" && bad "the screen's log mentions the broker: $out" || pass "the screen's log does not mention the broker"
  rm -rf "$screen_dir"
else
  bad "REAL_BUNDLE is not set"
fi
rm -rf /etc/systemd/system/stonk-magic-formula.service.d
systemctl daemon-reload
[ "$(systemctl is-active stonk-worker.service || true)" = active ] && [ "$(systemctl show -p MainPID --value stonk-worker.service)" = "$worker_pid" ] \
  && pass "the worker kept running, not restarted, through every screen run" || bad "the worker was stopped or restarted by the screen"

echo "== magic-formula report upload (stonk-magic-formula-upload)"
[ "$(systemctl is-enabled stonk-magic-formula-upload.timer 2>/dev/null || true)" = disabled ] || systemctl disable --now stonk-magic-formula-upload.timer > /dev/null 2>&1 || true
run_report_upload() {
  local cursor rc=0
  cursor="$(journal_cursor)"
  systemctl start stonk-magic-formula-upload.service || rc=1
  journalctl --no-pager -o cat -u stonk-magic-formula-upload.service --after-cursor="$cursor" | sed 's/^/    | /' >&2
  journalctl --no-pager -o cat -u stonk-magic-formula-upload.service --after-cursor="$cursor"
  echo "exit=$rc"
}
sed -i 's/^STONK_SYNC_REMOTE=.*/STONK_SYNC_REMOTE=/' /etc/stonk-sync/sync.env
out="$(run_report_upload)"
grep -q 'not configured' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "report upload not configured: one line, success" || bad "unconfigured report upload: $out"
sed -i 's/^STONK_SYNC_REMOTE=.*/STONK_SYNC_REMOTE=testremote/' /etc/stonk-sync/sync.env
printf '[testremote]\ntype = local\n' > /var/lib/stonk-sync/rclone.conf
chown stonk-sync:stonk-sync /var/lib/stonk-sync/rclone.conf
chmod 0600 /var/lib/stonk-sync/rclone.conf
cat > /usr/local/bin/rclone <<'FAKE_RCLONE'
#!/usr/bin/env bash
echo "fake rclone: $1 $2 $3"
# "check": every archive in the outbox is reported as matching the remote.
if [ "$1" = check ]; then
  source_dir="$2"
  while [ $# -gt 0 ]; do
    if [ "$1" = --match ]; then shift; match_file="$1"; fi
    shift
  done
  [ -n "${match_file:-}" ] && find "$source_dir" -maxdepth 1 -type f -name 'stonk-day-*.tar.gz' -printf '%f\n' > "$match_file"
  exit "${FAKE_RCLONE_CHECK_EXIT:-0}"
fi
if cat "$2"/magic-formula-*.md > /dev/null; then echo "fake rclone: reports readable"; else echo "fake rclone: reports NOT readable"; fi
if cat /etc/stonk/stonk.env > /dev/null 2>&1; then echo "fake rclone: stonk.env READABLE"; fi
if ls /var/lib/stonk-worker > /dev/null 2>&1; then echo "fake rclone: worker data READABLE"; fi
if [ -n "${TOSS_CLIENT_SECRET:-}" ]; then echo "fake rclone: BROKER KEY IN ENVIRONMENT"; fi
exit "${FAKE_RCLONE_EXIT:-0}"
FAKE_RCLONE
chmod 0755 /usr/local/bin/rclone
out="$(run_report_upload)"
grep -q 'fake rclone: copy /var/lib/stonk-screener/reports testremote:stonk-data/magic-formula' <<< "$out" && pass "rclone copies the reports to <remote>:<folder>/magic-formula" || bad "report upload arguments: $out"
grep -q 'reports readable' <<< "$out" && pass "the upload can read the screen's reports" || bad "the upload cannot read the reports: $out"
grep -q 'READABLE\|BROKER KEY' <<< "$out" && bad "the report upload can see the worker's settings or data: $out" || pass "the report upload cannot see stonk.env, the worker's data or the broker key"
grep -q 'exit=0' <<< "$out" && pass "report upload succeeded" || bad "report upload failed: $out"
echo 'FAKE_RCLONE_EXIT=1' >> /etc/stonk-sync/sync.env
out="$(run_report_upload)"
grep -q 'upload failed' <<< "$out" && grep -q 'exit=1' <<< "$out" && pass "a failed report upload is logged and the unit fails" || bad "failed report upload: $out"
sed -i '/^FAKE_RCLONE_EXIT=/d' /etc/stonk-sync/sync.env

bash "$REPO_ROOT/deploy/linux/install.sh" --no-fetch > /dev/null
[ "$(systemctl is-enabled stonk-magic-formula-upload.timer 2>/dev/null || true)" = enabled ] && pass "install.sh enables the report upload timer once rclone is configured" || bad "report upload timer not enabled after configuration"
[ "$(systemctl is-enabled stonk-magic-formula.timer 2>/dev/null || true)" = disabled ] && pass "install.sh still leaves the screen's timer off" || bad "screen timer enabled by install.sh"
systemctl enable stonk-magic-formula.timer > /dev/null 2>&1
bash "$REPO_ROOT/deploy/linux/install.sh" --no-fetch > /dev/null
[ "$(systemctl is-enabled stonk-magic-formula.timer 2>/dev/null || true)" = enabled ] && pass "a re-install leaves the screen's timer on once a person turned it on" || bad "re-install turned the screen timer off"
systemctl disable --now stonk-magic-formula.timer stonk-magic-formula-upload.timer stonk-data-sync.timer stonk-recipe-fetch.timer stonk-status-publish.timer > /dev/null 2>&1 || true
rm -rf /var/lib/stonk-screener/reports /usr/local/bin/fake-screener
rm -f "$feed"

echo "== stonk-update status"
/usr/local/bin/stonk-update status

echo
if [ "$FAILED" -gt 0 ]; then
  echo "failed checks: $FAILED"
  exit 1
fi
echo "all systemd checks passed"
