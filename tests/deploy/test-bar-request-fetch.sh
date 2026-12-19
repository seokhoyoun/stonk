#!/usr/bin/env bash
# Runs deploy/linux/stonk-bar-request-fetch directly (no root, no systemd)
# against a fake rclone that serves files from a local folder, with the REAL
# worker binary as the check (Stonk.Worker bar-request verify):
#
#   tests/deploy/test-bar-request-fetch.sh <path to a built Stonk.Worker>
#
# What it checks: a good list is put in place under a temporary name and
# renamed; the same one again changes nothing; an invalid, oversized, empty or
# missing download, a failed fetch, and a missing worker binary all leave the
# list in place. Every symbol and date here is made up.
# "check && pass || bad" is intended: pass only echoes and never fails.
# shellcheck disable=SC2015
set -uo pipefail

if [ "$#" -ne 1 ] || [ ! -x "$1" ]; then
  echo "usage: $0 <path to a built Stonk.Worker>" >&2
  exit 2
fi
VALIDATOR="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"

HERE="$(cd "$(dirname "$0")" && pwd)"
FETCH="$HERE/../../deploy/linux/stonk-bar-request-fetch"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

FAILED=0
pass() { echo "ok: $*"; }
bad() {
  echo "FAIL: $*"
  FAILED=$((FAILED + 1))
}

mkdir -p "$WORK/bin" "$WORK/remote/stonk-data/bar-requests" "$WORK/bar-requests" "$WORK/state"
REMOTE_FILE="$WORK/remote/stonk-data/bar-requests/current.json"
TARGET="$WORK/bar-requests/current.json"
CALLS="$WORK/rclone-calls"

# A stand-in for rclone: "cat <remote>:<path> ... --count N" prints at most N
# bytes of <FAKE_REMOTE_ROOT>/<path>; a missing file is rclone's exit 3.
cat > "$WORK/bin/rclone" <<'FAKE_RCLONE'
#!/usr/bin/env bash
echo "$*" >> "$FAKE_RCLONE_CALLS"
[ "$1" = cat ] || { echo "fake rclone: only cat is faked" >&2; exit 2; }
if [ -n "${FAKE_RCLONE_EXIT:-}" ]; then
  echo "fake rclone: failing on purpose" >&2
  exit "$FAKE_RCLONE_EXIT"
fi
path="${2#*:}"
count=-1
while [ "$#" -gt 0 ]; do
  if [ "$1" = --count ]; then count="$2"; fi
  shift
done
file="$FAKE_REMOTE_ROOT/$path"
[ -f "$file" ] || { echo "fake rclone: directory not found" >&2; exit 3; }
if [ "$count" -ge 0 ]; then head -c "$count" "$file"; else cat "$file"; fi
FAKE_RCLONE
chmod 0755 "$WORK/bin/rclone"
printf '[testremote]\ntype = local\n' > "$WORK/state/rclone.conf"

# A made-up list; $1 = requestId, $2 = the first date, $3 = an extra top-level field (optional).
bar_request() {
  cat <<JSON
{
  "format": "stonk-bar-request",
  "version": 1,
  "requestId": "$1",
  "createdAt": "2026-12-20T09:00:00+09:00",${3:-}
  "items": [
    { "symbol": "000000", "dates": ["$2", "2023-03-03"] },
    { "symbol": "00000K", "dates": ["2024-01-02"] }
  ]
}
JSON
}

# Runs the fetch once; prints its output, then "exit=<code>".
run_fetch() {
  local out rc
  out="$(env PATH="$WORK/bin:$PATH" FAKE_REMOTE_ROOT="$WORK/remote" FAKE_RCLONE_CALLS="$CALLS" \
    STONK_SYNC_RCLONE_CONFIG="$WORK/state/rclone.conf" STONK_BAR_REQUEST_FILE="$TARGET" \
    STONK_BAR_REQUEST_STAGING="$WORK/state/staging" STONK_BAR_REQUEST_VALIDATOR="${VALIDATOR_OVERRIDE:-$VALIDATOR}" \
    "$@" bash "$FETCH" 2>&1)"
  rc=$?
  printf '%s\n' "$out" | sed 's/^/    | /' >&2
  printf '%s\nexit=%s\n' "$out" "$rc"
}

hash_of() { if [ -f "$1" ]; then sha256sum "$1" | cut -d' ' -f1; else echo none; fi; }
no_leftovers() { [ -z "$(find "$WORK/bar-requests" -name '.*' -type f)" ] && [ ! -e "$WORK/state/staging/download.json" ]; }

echo "== not configured"
out="$(run_fetch STONK_SYNC_REMOTE=)"
grep -q 'not configured' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ ! -e "$TARGET" ] && pass "no remote: one line, success, nothing written" || bad "unconfigured: $out"
out="$(run_fetch STONK_SYNC_REMOTE='-x')"
grep -q 'not a plain rclone remote name' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "a remote name that looks like a flag is not used" || bad "flag-like remote: $out"

export STONK_SYNC_REMOTE=testremote

echo "== nothing on the remote yet"
out="$(run_fetch)"
grep -q 'no bar request on the remote' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ ! -e "$TARGET" ] && pass "missing on the remote: success, nothing written" || bad "missing: $out"

echo "== a good list"
bar_request fetch-test-1 2023-03-02 > "$REMOTE_FILE"
: > "$CALLS"
out="$(run_fetch)"
grep -q 'installed the bar request from the remote: id=fetch-test-1 symbols=2 pairs=3 sha256=' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "a good list is installed" || bad "good list: $out"
cmp -s "$REMOTE_FILE" "$TARGET" && pass "the installed file is the remote's, byte for byte" || bad "installed file differs"
grep -q 'cat testremote:stonk-data/bar-requests/current.json .*--count 2097153' "$CALLS" && pass "at most 2 MB + 1 byte is read from <remote>:<folder>/bar-requests/current.json" || bad "rclone call: $(cat "$CALLS")"
no_leftovers && pass "no temporary file or download is left behind" || bad "leftovers: $(ls -la "$WORK/bar-requests" "$WORK/state/staging")"
if [ "$(uname -s)" = Linux ]; then
  [ "$(stat -c '%a' "$TARGET")" = 644 ] && pass "the list is 0644 (the worker can read it)" || bad "list mode $(stat -c '%a' "$TARGET")"
fi
good="$(hash_of "$TARGET")"

out="$(run_fetch)"
grep -q 'unchanged' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ "$(hash_of "$TARGET")" = "$good" ] && pass "the same list again: unchanged" || bad "same again: $out"

# Each of these must leave the good list in place.
keeps() {
  local what="$1" expect="$2" code="$3"
  shift 3
  local out
  out="$(run_fetch "$@")"
  if grep -q "$expect" <<< "$out" && grep -q "exit=$code" <<< "$out" && [ "$(hash_of "$TARGET")" = "$good" ] && no_leftovers; then
    pass "$what: logged, the current list stays"
  else
    bad "$what: $out (list now $(hash_of "$TARGET"))"
  fi
}

echo "== downloads that must not replace it"
bar_request fetch-test-early 2022-11-22 > "$REMOTE_FILE"
keeps "a date before the first day of minute bars" "refused the bar request on the remote (refused: " 1
bar_request fetch-test-future 2099-01-02 > "$REMOTE_FILE"
keeps "a date that is not yet past" "refused the bar request on the remote (refused: " 1
bar_request fetch-test-key 2023-03-02 '
  "key": "not-a-real-key",' > "$REMOTE_FILE"
keeps "a field a list may not have" "unknown field(s) key" 1
{ head -c 2100000 /dev/zero | tr '\0' ' '; bar_request fetch-test-big 2023-03-02; } > "$REMOTE_FILE"
keeps "an oversized file" "larger than 2097152 bytes" 1
: > "$REMOTE_FILE"
keeps "an empty file" "the file is empty" 1
printf '{ "format": "stonk-bar-request", ' > "$REMOTE_FILE"
keeps "a cut-off file" "refused the bar request on the remote" 1
bar_request fetch-test-2 2023-03-06 > "$REMOTE_FILE"
keeps "a failed fetch" "fetch failed (rclone exit 1)" 1 FAKE_RCLONE_EXIT=1
VALIDATOR_OVERRIDE="$WORK/no-such-worker" keeps "no worker binary to check with" "is not installed, so a download cannot be checked" 0
rm -f "$REMOTE_FILE"
keeps "the list removed from the remote" "no bar request on the remote" 0
out="$(run_fetch STONK_BAR_REQUEST_FILE="$WORK/no-folder/current.json")"
grep -q 'does not exist or is not writable' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "no list folder: one line, success" || bad "no folder: $out"

echo "== a newer good list"
bar_request fetch-test-2 2023-03-06 > "$REMOTE_FILE"
out="$(run_fetch)"
grep -q 'installed the bar request from the remote: id=fetch-test-2' <<< "$out" && grep -q "replaced the list in place (sha256=${good:0:12})" <<< "$out" && pass "a newer list replaces the old one, and the log names both" || bad "newer: $out"
cmp -s "$REMOTE_FILE" "$TARGET" && no_leftovers && pass "the newer file is in place, nothing left over" || bad "newer file not in place"

echo
if [ "$FAILED" -gt 0 ]; then
  echo "failed checks: $FAILED"
  exit 1
fi
echo "all bar request fetch checks passed"
