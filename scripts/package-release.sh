#!/usr/bin/env bash
# Publish Stonk.Worker for one runtime and pack it as a release bundle.
#
#   scripts/package-release.sh <version> <commit> <rid> <out-dir>
#
#   version  SemVer without the leading "v", e.g. 1.2.3 or 1.2.3-rc.1
#   commit   full git commit SHA the build comes from
#   rid      .NET runtime identifier, e.g. linux-x64 or linux-arm64
#   out-dir  directory that receives the bundle and its .sha256 file
#
# Produces:
#   <out-dir>/stonk-worker-v<version>-<rid>.tar.gz
#   <out-dir>/stonk-worker-v<version>-<rid>.tar.gz.sha256
#
# The bundle holds exactly the files in ALLOWED_FILES below, inside one
# top-level folder named like the archive. It never holds server
# configuration (appsettings.Local.json, .env, user secrets): the script fails
# if the publish output contains any file that is not on the allow list, or if
# appsettings.json does not carry the safe defaults (DryRun on, empty
# credentials).
set -euo pipefail

if [ "$#" -ne 4 ]; then
  echo "usage: $0 <version> <commit> <rid> <out-dir>" >&2
  exit 2
fi

version="$1"
commit="$2"
rid="$3"
out_dir="$4"

semver_re='^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z]+(\.[0-9A-Za-z]+)*)?$'
if ! [[ "$version" =~ $semver_re ]]; then
  echo "error: version '$version' is not SemVer (x.y.z or x.y.z-suffix)" >&2
  exit 2
fi
if ! [[ "$commit" =~ ^[0-9a-f]{7,40}$ ]]; then
  echo "error: commit '$commit' is not a git SHA" >&2
  exit 2
fi
if ! [[ "$rid" =~ ^[a-z0-9]+-[a-z0-9]+$ ]]; then
  echo "error: rid '$rid' is not a runtime identifier" >&2
  exit 2
fi

# Files a bundle may contain. Anything else in the publish output fails the
# build, so a stray appsettings.Development.json or secrets file can never ship.
ALLOWED_FILES=("Stonk.Worker" "appsettings.json" "BUILD_INFO")

repo_root="$(cd "$(dirname "$0")/.." && pwd)"
name="stonk-worker-v${version}-${rid}"
mkdir -p "$out_dir"
out_dir="$(cd "$out_dir" && pwd)"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT
bundle_dir="$stage/$name"

version_prefix="${version%%-*}"
version_suffix=""
if [[ "$version" == *-* ]]; then
  version_suffix="${version#*-}"
fi

echo "Publishing Stonk.Worker $version ($commit) for $rid"
dotnet publish "$repo_root/src/Stonk.Worker/Stonk.Worker.csproj" \
  --configuration Release \
  --runtime "$rid" \
  --self-contained true \
  --output "$bundle_dir" \
  -p:PublishSingleFile=true \
  -p:DebugType=none \
  -p:GenerateDocumentationFile=false \
  -p:VersionPrefix="$version_prefix" \
  -p:VersionSuffix="$version_suffix" \
  -p:SourceRevisionId="$commit" \
  -p:ContinuousIntegrationBuild=true

cat > "$bundle_dir/BUILD_INFO" <<EOF
version=$version
tag=v$version
commit=$commit
rid=$rid
EOF

# 1. Allow list: the publish output must hold exactly the expected files.
unexpected=0
while IFS= read -r -d '' file; do
  rel="${file#"$bundle_dir"/}"
  allowed=0
  for ok in "${ALLOWED_FILES[@]}"; do
    if [ "$rel" = "$ok" ]; then allowed=1; fi
  done
  if [ "$allowed" -ne 1 ]; then
    echo "error: unexpected file in bundle: $rel" >&2
    unexpected=1
  fi
done < <(find "$bundle_dir" -mindepth 1 \( -type f -o -type l \) -print0)
for ok in "${ALLOWED_FILES[@]}"; do
  if [ ! -f "$bundle_dir/$ok" ]; then
    echo "error: expected file missing from bundle: $ok" >&2
    unexpected=1
  fi
done
if [ -n "$(find "$bundle_dir" -mindepth 1 -type d -print -quit)" ]; then
  echo "error: bundle contains subdirectories:" >&2
  find "$bundle_dir" -mindepth 1 -type d >&2
  unexpected=1
fi
if [ "$unexpected" -ne 0 ]; then
  exit 1
fi

# 2. Safe defaults in the shipped appsettings.json.
python_bin=""
for candidate in python3 python; do
  if command -v "$candidate" >/dev/null 2>&1 && "$candidate" -c "import json" >/dev/null 2>&1; then
    python_bin="$candidate"
    break
  fi
done
if [ -z "$python_bin" ]; then
  echo "error: python is required to check appsettings.json" >&2
  exit 1
fi
"$python_bin" - "$bundle_dir/appsettings.json" <<'PY'
import json
import sys

path = sys.argv[1]
with open(path, encoding="utf-8-sig") as f:
    cfg = json.load(f)

problems = []
# Orders stay off: DryRun must be the JSON value true (the worker also treats a
# missing or unreadable value as true, but the shipped file must say it).
if cfg.get("Trading", {}).get("DryRun") is not True:
    problems.append("Trading:DryRun must be true")
toss = cfg.get("Toss", {})
for key in ("ClientId", "ClientSecret"):
    if toss.get(key, "") != "":
        problems.append(f"Toss:{key} must be empty")
if "AccountSeq" in toss:
    problems.append("Toss:AccountSeq must not be shipped")
# Nothing of the removed KIS adapter may come back.
if "Kis" in cfg:
    problems.append("the Kis section must not be shipped")
for section in ("ConnectionStrings",):
    if section in cfg:
        problems.append(f"{section} must not be shipped")
if problems:
    for p in problems:
        print(f"error: appsettings.json: {p}", file=sys.stderr)
    sys.exit(1)
print("appsettings.json: safe defaults confirmed (Trading:DryRun=true, empty Toss credentials)")
PY

# 3. Pack. GNU tar options keep the archive free of local user/group names.
chmod 0755 "$bundle_dir/Stonk.Worker"
chmod 0644 "$bundle_dir/appsettings.json" "$bundle_dir/BUILD_INFO"
archive="$name.tar.gz"
tar --owner=0 --group=0 --numeric-owner --sort=name \
  -czf "$out_dir/$archive" -C "$stage" "$name"
(cd "$out_dir" && sha256sum "$archive" > "$archive.sha256")

echo "Bundle: $out_dir/$archive"
cat "$out_dir/$archive.sha256"
echo "Contents:"
tar -tvzf "$out_dir/$archive"

if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
  {
    echo "### $archive"
    echo ""
    echo "SHA-256: \`$(cut -d' ' -f1 "$out_dir/$archive.sha256")\`"
    echo ""
    echo "| File | Mode | Size (bytes) |"
    echo "| --- | --- | --- |"
    tar -tvzf "$out_dir/$archive" | awk '{ print "| " $6 " | " $1 " | " $3 " |" }'
    echo ""
  } >> "$GITHUB_STEP_SUMMARY"
fi
