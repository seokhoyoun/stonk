#!/usr/bin/env bash
# Runs deploy/linux/stonk-status-publish directly (no root, no systemd) against a
# local fake of the GitHub API (fake_github_api.py) with the real curl:
#
#   tests/deploy/test-status-publish.sh
#
# What it checks: not configured or no file yet is one line and success; a file
# that is not an encrypted status file is never sent; a good file becomes the
# only commit of the branch (no parent, forced), with the repository's other
# files kept; an unchanged file is not sent again; a failed call is one line,
# exit 1, and is tried again next time; the token is sent only as a header and
# never appears on curl's command line or in the output. Every value is made up.
# "check && pass || bad" is intended: pass only echoes and never fails.
# shellcheck disable=SC2015
set -uo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
PUBLISH="$HERE/../../deploy/linux/stonk-status-publish"
WORK="$(mktemp -d)"
SERVER_PID=""
cleanup() {
  if [ -n "$SERVER_PID" ]; then kill "$SERVER_PID" 2>/dev/null || true; fi
  rm -rf "$WORK"
}
trap cleanup EXIT

FAILED=0
pass() { echo "ok: $*"; }
bad() {
  echo "FAIL: $*"
  FAILED=$((FAILED + 1))
}

# python3, or (Git Bash on Windows) python when python3 is only the store stub.
PYTHON=""
for candidate in python3 python; do
  if command -v "$candidate" > /dev/null 2>&1 && "$candidate" -c '' > /dev/null 2>&1; then
    PYTHON="$(command -v "$candidate")"
    break
  fi
done
[ -n "$PYTHON" ] || { echo "python3 is needed" >&2; exit 2; }
TOKEN="github_pat_madeUpForTests_0123456789abcdef"
mkdir -p "$WORK/api" "$WORK/state" "$WORK/status" "$WORK/bin"
FAKE_GH_TOKEN="$TOKEN" "$PYTHON" "$HERE/fake_github_api.py" "$WORK/api" "$WORK/port" &
SERVER_PID=$!
for _ in $(seq 1 100); do
  [ -s "$WORK/port" ] && break
  sleep 0.1
done
API="http://127.0.0.1:$(cat "$WORK/port")"

# A curl that writes down its own command line, then runs the real one.
REAL_CURL="$(command -v curl)"
cat > "$WORK/bin/curl" <<FAKE_CURL
#!/usr/bin/env bash
printf '%s\n' "\$*" >> "$WORK/curl-argv"
exec "$REAL_CURL" "\$@"
FAKE_CURL
chmod 0755 "$WORK/bin/curl"
if ! python3 -c '' > /dev/null 2>&1; then
  printf '#!/usr/bin/env bash\nexec "%s" "$@"\n' "$PYTHON" > "$WORK/bin/python3"
  chmod 0755 "$WORK/bin/python3"
fi

STATUS="$WORK/status/status.enc.json"
# A made-up envelope: the publisher checks its shape, not its contents.
envelope() {
  printf '{\n  "format": "stonk-status-encrypted",\n  "version": 1,\n  "kdf": "PBKDF2-SHA256",\n  "iterations": 600000,\n'
  printf '  "salt": "AAAAAAAAAAAAAAAAAAAAAA==",\n  "cipher": "AES-256-GCM",\n  "nonce": "AAAAAAAAAAAAAAAA",\n  "data": "%s"\n}\n' "$1"
}

# Runs the publisher; prints its output, then "exit=<code>".
run() {
  local rc=0 out
  out="$(env -i PATH="$WORK/bin:$PATH" HOME="$WORK" \
    STONK_STATUS_REPO="${REPO-example-owner/example-status}" STONK_STATUS_TOKEN="${TOK-$TOKEN}" \
    STONK_STATUS_API="${API_URL-$API}" STONK_STATUS_FILE="$STATUS" STONK_STATUS_STATE="$WORK/state" \
    bash "$PUBLISH" 2>&1)" || rc=$?
  printf '%s\n' "$out" | sed 's/^/    | /' >&2
  printf '%s\nexit=%s\n' "$out" "$rc"
}
requests() { wc -l < "$WORK/api/requests.log" 2>/dev/null || echo 0; }

out="$(REPO='' run)"
grep -q 'not configured' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "not configured: one line, success" || bad "not configured: $out"
out="$(TOK='abc def' run)"
grep -q 'characters a GitHub token does not have' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "a token with spaces is refused, nothing sent" || bad "bad token: $out"
out="$(API_URL='http://example.invalid' run)"
grep -q 'must be https' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "a plain-http API (not this machine) is refused" || bad "http api: $out"
out="$(run)"
grep -q 'no status file' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "no status file yet: one line, success" || bad "no file: $out"
[ "$(requests)" -eq 0 ] && pass "nothing was sent while not configured or without a file" || bad "requests were sent: $(cat "$WORK/api/requests.log")"

echo '{"kind": "stonk-status", "mode": {"dryRun": true}, "note": "a PLAIN made-up snapshot"}' > "$STATUS"
out="$(run)"
grep -q 'not an encrypted status file' <<< "$out" && grep -q 'exit=1' <<< "$out" && pass "a plain (unencrypted) file is refused and the unit fails" || bad "plain file: $out"
[ "$(requests)" -eq 0 ] && pass "a plain file is never sent" || bad "a plain file was sent"

{ envelope "$(head -c 1100000 /dev/zero | tr '\0' 'A')"; } > "$STATUS"
out="$(run)"
grep -q 'larger than' <<< "$out" && grep -q 'exit=1' <<< "$out" && pass "an oversized file is refused" || bad "oversized: $out"

envelope "Zmlyc3QgbWFkZS11cCBjaXBoZXJ0ZXh0" > "$STATUS"
out="$(run)"
grep -q 'published status.enc.json to example-owner/example-status (main' <<< "$out" && grep -q 'exit=0' <<< "$out" && pass "a good file is published" || bad "publish: $out"
cmp -s "$STATUS" "$WORK/api/published/status.enc.json" && pass "the published file is the worker's file, unchanged" || bad "published file differs"
[ "$(tail -n 1 "$WORK/api/commits.jsonl" | "$PYTHON" -c 'import json,sys; print(json.load(sys.stdin)["parents"])')" = "[]" ] \
  && pass "the commit has no parent (the branch keeps one commit)" || bad "commit parents: $(cat "$WORK/api/commits.jsonl")"
grep -q '"base_tree": "[0-9a-f]\{40\}"' "$WORK/api/last-tree.json" && pass "the tree is based on the current commit's files (the README stays)" || bad "tree: $(cat "$WORK/api/last-tree.json")"
grep -q '^PATCH /repos/example-owner/example-status/git/refs/heads/main$' "$WORK/api/requests.log" && pass "the branch is moved (forced) to the new commit" || bad "no branch move"
head_after="$(cat "$WORK/api/head")"

before="$(requests)"
out="$(run)"
grep -q 'unchanged' <<< "$out" && grep -q 'exit=0' <<< "$out" && [ "$(requests)" -eq "$before" ] && pass "an unchanged file is not sent again (no request at all)" || bad "unchanged: $out"

envelope "c2Vjb25kIG1hZGUtdXAgY2lwaGVydGV4dA==" > "$STATUS"
echo tree > "$WORK/api/fail"
out="$(run)"
grep -q 'publish failed at writing the tree (HTTP 500: Server Error)' <<< "$out" && grep -q 'exit=1' <<< "$out" && pass "a failed call is one line and the unit fails" || bad "failed call: $out"
[ "$(cat "$WORK/api/head")" = "$head_after" ] && pass "a failed publish leaves the branch as it was" || bad "branch moved after a failure"
rm -f "$WORK/api/fail"
out="$(run)"
grep -q 'published' <<< "$out" && cmp -s "$STATUS" "$WORK/api/published/status.enc.json" && pass "the next run publishes the file the failed run could not" || bad "retry: $out"
[ "$(grep -c '"parents": \[\]' "$WORK/api/commits.jsonl")" -eq "$(wc -l < "$WORK/api/commits.jsonl")" ] && pass "every commit is parentless" || bad "a commit had a parent"

envelope "dGhpcmQgbWFkZS11cA==" > "$STATUS"
out="$(TOK='github_pat_wrongMadeUpToken' run)"
grep -q 'HTTP 401: Bad credentials' <<< "$out" && grep -q 'exit=1' <<< "$out" && pass "a wrong token is one line naming the answer" || bad "wrong token: $out"

grep -q "$TOKEN" "$WORK/curl-argv" && bad "the token was on curl's command line" || pass "the token is never on curl's command line"
grep -rq "$TOKEN" "$WORK/state" && bad "the token was written to the state folder" || pass "the token is not written anywhere"
all="$(REPO='' run; run)"
grep -q "$TOKEN" <<< "$all" && bad "the token appears in the output" || pass "the token never appears in the output"

echo
if [ "$FAILED" -gt 0 ]; then
  echo "failed checks: $FAILED"
  exit 1
fi
echo "all status publish checks passed"
