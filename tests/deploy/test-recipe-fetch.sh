#!/usr/bin/env bash
# Runs deploy/linux/stonk-recipe-fetch directly (no root, no systemd) against a
# fake rclone that serves files from a local folder, with the REAL worker
# binary as the check (Stonk.Worker recipe verify):
#
#   tests/deploy/test-recipe-fetch.sh <path to a built Stonk.Worker>
#
# What it checks: a good recipe is put in place under a temporary name and
# renamed; the same one again changes nothing; an invalid, ended, oversized,
# empty or missing download, a failed fetch, and a missing worker binary all
# leave the recipe in place. Every recipe here is made up.
# "check && pass || bad" is intended: pass only echoes and never fails.
# shellcheck disable=SC2015
set -uo pipefail

if [ "$#" -ne 1 ] || [ ! -x "$1" ]; then
  echo "usage: $0 <path to a built Stonk.Worker>" >&2
  exit 2
fi
VALIDATOR="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"

HERE="$(cd "$(dirname "$0")" && pwd)"
FETCH="$HERE/../../deploy/linux/stonk-recipe-fetch"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

FAILED=0
pass() { echo "ok: $*"; }
bad() {
  echo "FAIL: $*"
  FAILED=$((FAILED + 1))
}

mkdir -p "$WORK/bin" "$WORK/remote/stonk-data/recipes" "$WORK/recipes" "$WORK/state"
REMOTE_FILE="$WORK/remote/stonk-data/recipes/current.json"
TARGET="$WORK/recipes/current.json"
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

today="$(date +%Y-%m-%d)"
later="$(date -d '+30 days' +%Y-%m-%d)"

# A made-up recipe; $1 = id, $2 = rangeMinutes, $3 = validTo, $4 = extra field, $5 = validFrom (optional: today).
recipe() {
  cat <<EOF
{
  "kind": "stonk-recipe",
  "formatVersion": 1,
  "id": "$1",
  "createdAt": "2026-12-18T18:00:00+09:00",
  "validFrom": "${5:-$today}",
  "validTo": "$3",
  "rule": {
    "type": "opening-range-breakout",
    "numbers": { "rangeMinutes": $2, "takeProfitPercent": 1.5, "stopLossPercent": 1.0, "exitByMinute": 300 }
  },${4:-}
  "evidence": { "note": "EXAMPLE ONLY, made-up numbers" }
}
EOF
}

# Runs the fetch once; prints its output, then "exit=<code>".
run_fetch() {
  local out rc
  out="$(env PATH="$WORK/bin:$PATH" FAKE_REMOTE_ROOT="$WORK/remote" FAKE_RCLONE_CALLS="$CALLS" \
    STONK_SYNC_RCLONE_CONFIG="$WORK/state/rclone.conf" STONK_RECIPE_FILE="$TARGET" \
    STONK_RECIPE_STAGING="$WORK/state/staging" STONK_RECIPE_VALIDATOR="${VALIDATOR_OVERRIDE:-$VALIDATOR}" \
    "$@" bash "$FETCH" 2>&1)"
  rc=$?
  printf '%s\n' "$out" | sed 's/^/    | /' >&2
  printf '%s\nexit=%s\n' "$out" "$rc"
}

hash_of() { if [ -f "$1" ]; then sha256sum "$1" | cut -d' ' -f1; else echo none; fi; }
no_leftovers() { [ -z "$(find "$WORK/recipes" -name '.*' -type f)" ] && [ ! -e "$WORK/state/staging/download.json" ]; }

echo "== not configured"
out="$(run_fetch STONK_SYNC_REMOTE=)"
grep -q 'not configured' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ ! -e "$TARGET" ] && pass "no remote: one line, success, nothing written" || bad "unconfigured: $out"
out="$(run_fetch STONK_SYNC_REMOTE='-x')"
grep -q 'not a plain rclone remote name' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "a remote name that looks like a flag is not used" || bad "flag-like remote: $out"

export STONK_SYNC_REMOTE=testremote

echo "== nothing on the remote yet"
out="$(run_fetch)"
grep -q 'no recipe on the remote' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ ! -e "$TARGET" ] && pass "missing on the remote: success, nothing written" || bad "missing: $out"

echo "== a good recipe"
recipe fetch-test-1 15 "$later" > "$REMOTE_FILE"
: > "$CALLS"
out="$(run_fetch)"
grep -q 'installed the recipe from the remote: id=fetch-test-1' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "a good recipe is installed" || bad "good recipe: $out"
cmp -s "$REMOTE_FILE" "$TARGET" && pass "the installed file is the remote's, byte for byte" || bad "installed file differs"
grep -q 'cat testremote:stonk-data/recipes/current.json .*--count 65537' "$CALLS" && pass "at most 64 KB + 1 byte is read from <remote>:<folder>/recipes/current.json" || bad "rclone call: $(cat "$CALLS")"
no_leftovers && pass "no temporary file or download is left behind" || bad "leftovers: $(ls -la "$WORK/recipes" "$WORK/state/staging")"
if [ "$(uname -s)" = Linux ]; then
  [ "$(stat -c '%a' "$TARGET")" = 644 ] && pass "the recipe is 0644 (the worker reads it)" || bad "recipe mode $(stat -c '%a' "$TARGET")"
fi
good="$(hash_of "$TARGET")"

out="$(run_fetch)"
grep -q 'unchanged' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ "$(hash_of "$TARGET")" = "$good" ] && pass "the same recipe again: unchanged" || bad "same again: $out"

# Each of these must leave the good recipe in place.
keeps() {
  local what="$1" expect="$2" code="$3"
  shift 3
  local out
  out="$(run_fetch "$@")"
  if grep -q "$expect" <<< "$out" && grep -q "exit=$code" <<< "$out" && [ "$(hash_of "$TARGET")" = "$good" ] && no_leftovers; then
    pass "$what: logged, the current recipe stays"
  else
    bad "$what: $out (recipe now $(hash_of "$TARGET"))"
  fi
}

echo "== downloads that must not replace it"
recipe fetch-test-bad 500 "$later" > "$REMOTE_FILE"
keeps "a number out of range" "refused the recipe on the remote (refused: .*rangeMinutes" 1
recipe fetch-test-real 15 "$later" '
  "dryRun": false,' > "$REMOTE_FILE"
keeps "a field a recipe may not have (dryRun)" "refused the recipe on the remote" 1
recipe fetch-test-ended 15 "2020-01-31" "" "2020-01-02" > "$REMOTE_FILE"
keeps "a recipe that has already ended" "ended on 2020-01-31" 1
{ head -c 70000 /dev/zero | tr '\0' ' '; recipe fetch-test-big 15 "$later"; } > "$REMOTE_FILE"
keeps "an oversized file" "larger than 65536 bytes" 1
: > "$REMOTE_FILE"
keeps "an empty file" "the file is empty" 1
printf '{ "kind": "stonk-recipe", ' > "$REMOTE_FILE"
keeps "a cut-off file" "refused the recipe on the remote" 1
recipe fetch-test-2 20 "$later" > "$REMOTE_FILE"
keeps "a failed fetch" "fetch failed (rclone exit 1)" 1 FAKE_RCLONE_EXIT=1
VALIDATOR_OVERRIDE="$WORK/no-such-worker" keeps "no worker binary to check with" "is not installed, so a download cannot be checked" 0
rm -f "$REMOTE_FILE"
keeps "the recipe removed from the remote" "no recipe on the remote" 0
out="$(run_fetch STONK_RECIPE_FILE="$WORK/no-folder/current.json")"
grep -q 'does not exist or is not writable' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "no recipe folder: one line, success" || bad "no folder: $out"

echo "== a newer good recipe"
recipe fetch-test-2 20 "$later" > "$REMOTE_FILE"
out="$(run_fetch)"
grep -q 'installed the recipe from the remote: id=fetch-test-2' <<< "$out" && grep -q "replaced the recipe in place (sha256=${good:0:12})" <<< "$out" && pass "a newer recipe replaces the old one, and the log names both" || bad "newer: $out"
cmp -s "$REMOTE_FILE" "$TARGET" && no_leftovers && pass "the newer file is in place, nothing left over" || bad "newer file not in place"

echo
if [ "$FAILED" -gt 0 ]; then
  echo "failed checks: $FAILED"
  exit 1
fi
echo "all recipe fetch checks passed"
