#!/usr/bin/env bash
# Runs deploy/linux/stonk-adjustments-fetch directly (no root, no systemd)
# against a fake rclone that serves files from a local folder, with the REAL
# worker binary as the check (Stonk.Worker adjustments verify):
#
#   tests/deploy/test-adjustments-fetch.sh <path to a built Stonk.Worker>
#
# What it checks: a good factor table is put in place under a temporary name and
# renamed; the same one again changes nothing; an invalid, oversized, empty,
# cut-off or missing download, a failed fetch, and a missing worker binary all
# leave the table in place. Every row here is made up.
# "check && pass || bad" is intended: pass only echoes and never fails.
# shellcheck disable=SC2015
set -uo pipefail

if [ "$#" -ne 1 ] || [ ! -x "$1" ]; then
  echo "usage: $0 <path to a built Stonk.Worker>" >&2
  exit 2
fi
VALIDATOR="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"

HERE="$(cd "$(dirname "$0")" && pwd)"
FETCH="$HERE/../../deploy/linux/stonk-adjustments-fetch"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

FAILED=0
pass() { echo "ok: $*"; }
bad() {
  echo "FAIL: $*"
  FAILED=$((FAILED + 1))
}

mkdir -p "$WORK/bin" "$WORK/remote/stonk-data/adjustments" "$WORK/adjustments" "$WORK/state"
REMOTE_FILE="$WORK/remote/stonk-data/adjustments/factors.csv"
TARGET="$WORK/adjustments/factors.csv"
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

# A made-up factor table; $1 = base price (default 10000), $2 = factor (default 0.5).
table() {
  printf 'symbol,date,previous_date,previous_close,base_price,factor,share_ratio,cash_dividend,kind,flags\n'
  printf '100020,2024-04-15,2024-04-12,20000,%s,%s,1,,rights,\n' "${1:-10000}" "${2:-0.5}"
}

run_fetch() {
  local out rc
  out="$(env PATH="$WORK/bin:$PATH" FAKE_REMOTE_ROOT="$WORK/remote" FAKE_RCLONE_CALLS="$CALLS" \
    STONK_SYNC_RCLONE_CONFIG="$WORK/state/rclone.conf" STONK_ADJUSTMENTS_FILE="$TARGET" \
    STONK_ADJUSTMENTS_STAGING="$WORK/state/staging" STONK_ADJUSTMENTS_VALIDATOR="${VALIDATOR_OVERRIDE:-$VALIDATOR}" \
    "$@" bash "$FETCH" 2>&1)"
  rc=$?
  printf '%s\n' "$out" | sed 's/^/    | /' >&2
  printf '%s\nexit=%s\n' "$out" "$rc"
}

hash_of() { if [ -f "$1" ]; then sha256sum "$1" | cut -d' ' -f1; else echo none; fi; }
no_leftovers() { [ -z "$(find "$WORK/adjustments" -name '.*' -type f)" ] && [ ! -e "$WORK/state/staging/download.csv" ]; }

echo "== not configured"
out="$(run_fetch STONK_SYNC_REMOTE=)"
grep -q 'not configured' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ ! -e "$TARGET" ] && pass "no remote: one line, success, nothing written" || bad "unconfigured: $out"
out="$(run_fetch STONK_SYNC_REMOTE='-x')"
grep -q 'not a plain rclone remote name' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "a remote name that looks like a flag is not used" || bad "flag-like remote: $out"

export STONK_SYNC_REMOTE=testremote

echo "== nothing on the remote yet"
out="$(run_fetch)"
grep -q 'no adjustments table on the remote' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ ! -e "$TARGET" ] && pass "missing on the remote: success, nothing written" || bad "missing: $out"

echo "== a good factor table"
table 10000 0.5 > "$REMOTE_FILE"
: > "$CALLS"
out="$(run_fetch)"
grep -q 'installed the adjustments table from the remote: rows=1 symbols=1 range=2024-04-15..2024-04-15' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "a good table is installed" || bad "good table: $out"
cmp -s "$REMOTE_FILE" "$TARGET" && pass "the installed file is the remote's, byte for byte" || bad "installed file differs"
grep -q 'cat testremote:stonk-data/adjustments/factors.csv .*--count 2097153' "$CALLS" && pass "at most 2 MB + 1 byte is read from <remote>:<folder>/adjustments/factors.csv" || bad "rclone call: $(cat "$CALLS")"
no_leftovers && pass "no temporary file or download is left behind" || bad "leftovers: $(ls -la "$WORK/adjustments" "$WORK/state/staging")"
if [ "$(uname -s)" = Linux ]; then
  [ "$(stat -c '%a' "$TARGET")" = 644 ] && pass "the table is 0644 (the worker reads it)" || bad "table mode $(stat -c '%a' "$TARGET")"
fi
good="$(hash_of "$TARGET")"

out="$(run_fetch)"
grep -q 'unchanged' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ "$(hash_of "$TARGET")" = "$good" ] && pass "the same table again: unchanged" || bad "same again: $out"

keeps() {
  local what="$1" expect="$2" code="$3"
  shift 3
  local out
  out="$(run_fetch "$@")"
  if grep -q "$expect" <<< "$out" && grep -q "exit=$code" <<< "$out" && [ "$(hash_of "$TARGET")" = "$good" ] && no_leftovers; then
    pass "$what: logged, the current table stays"
  else
    bad "$what: $out (table now $(hash_of "$TARGET"))"
  fi
}

echo "== downloads that must not replace it"
table 10000 0.25 > "$REMOTE_FILE"
keeps "inconsistent factor" "refused the adjustments table on the remote (refused: " 1
printf 'not-a-header\n' > "$REMOTE_FILE"
keeps "bad header" "refused the adjustments table on the remote (refused: " 1
{ head -c 2100000 /dev/zero | tr '\0' 'a'; printf '\n'; } > "$REMOTE_FILE"
keeps "an oversized file" "larger than 2097152 bytes" 1
: > "$REMOTE_FILE"
keeps "an empty file" "the file is empty" 1
printf 'symbol,date,previous_date,previous_close,base_price,factor,share_ratio,cash_dividend,kind,flags\n100020,2024-04-15,2024-04-12,20000,10000,0.5,1,,rights,' > "$REMOTE_FILE"
keeps "a cut-off file (no trailing newline)" "refused the adjustments table on the remote (refused: " 1
table 10000 0.5 > "$REMOTE_FILE"
keeps "a failed fetch" "fetch failed (rclone exit 1)" 1 FAKE_RCLONE_EXIT=1
VALIDATOR_OVERRIDE="$WORK/no-such-worker" keeps "no worker binary to check with" "is not installed, so a download cannot be checked" 0
rm -f "$REMOTE_FILE"
keeps "the table removed from the remote" "no adjustments table on the remote" 0
out="$(run_fetch STONK_ADJUSTMENTS_FILE="$WORK/no-folder/factors.csv")"
grep -q 'does not exist or is not writable' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "no adjustments folder: one line, success" || bad "no folder: $out"

echo "== a newer good factor table"
{
  table 10000 0.5
  printf '100010,2024-04-25,2024-04-08,517000,103400,0.2,5,,split-merge,relist-open\n'
} > "$REMOTE_FILE"
out="$(run_fetch)"
grep -q 'installed the adjustments table from the remote: rows=2 symbols=2 range=2024-04-15..2024-04-25' <<< "$out" \
  && grep -q "replaced the table in place (sha256=${good:0:12})" <<< "$out" \
  && pass "a newer table replaces the old one, and the log names both" || bad "newer: $out"
cmp -s "$REMOTE_FILE" "$TARGET" && no_leftovers && pass "the newer file is in place, nothing left over" || bad "newer file not in place"

echo "== a v2 factor table with cash dividends (H6)"
{
  printf 'symbol,date,previous_date,previous_close,base_price,factor,share_ratio,cash_dividend,dividend_factor,record_date,pay_date,disclosed_date,kind,flags\n'
  printf '100110,2024-02-28,2024-02-27,20000,20000,1,,1000,0.95,2024-02-29,2024-04-19,2024-02-07,cash-dividend,\n'
  printf '100010,2024-04-25,2024-04-08,517000,103400,0.2,5,,1,,,,split-merge,relist-open\n'
} > "$REMOTE_FILE"
out="$(run_fetch)"
grep -q 'installed the adjustments table from the remote: rows=2 symbols=2 range=2024-02-28..2024-04-25' <<< "$out" \
  && grep -q 'exit=0' <<< "$out" \
  && pass "a v2 table with cash dividends is installed" || bad "v2 table: $out"
cmp -s "$REMOTE_FILE" "$TARGET" && no_leftovers && pass "the v2 file is in place, nothing left over" || bad "v2 file not in place"

echo
if [ "$FAILED" -gt 0 ]; then
  echo "failed checks: $FAILED"
  exit 1
fi
echo "all adjustments fetch checks passed"
