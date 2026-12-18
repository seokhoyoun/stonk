#!/usr/bin/env bash
# Publish the research tool (stonk-research) for one runtime and pack it as a release asset.
#
#   scripts/package-research.sh <version> <commit> <rid> <out-dir>
#
#   version  SemVer without the leading "v", e.g. 1.2.3 or 1.2.3-rc.1
#   commit   full git commit SHA the build comes from
#   rid      win-x64 or linux-x64
#   out-dir  directory that receives the archive and its .sha256 file
#
# Produces:
#   <out-dir>/stonk-research-v<version>-win-x64.zip      (+ .sha256)
#   <out-dir>/stonk-research-v<version>-linux-x64.tar.gz (+ .sha256)
#
# The archive holds one top-level folder named like the archive and exactly the
# files in the allow list: the self-contained single-file executable and
# BUILD_INFO. The build references no broker code; this script fails if the
# publish output has any other file. It can run on Linux for both targets
# (publishing for another OS needs no extra tools).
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

case "$rid" in
  win-x64)
    exe="stonk-research.exe"
    ext="zip"
    ;;
  linux-x64)
    exe="stonk-research"
    ext="tar.gz"
    ;;
  *)
    echo "error: rid '$rid' is not one of win-x64, linux-x64" >&2
    exit 2
    ;;
esac

ALLOWED_FILES=("$exe" "BUILD_INFO")

repo_root="$(cd "$(dirname "$0")/.." && pwd)"
name="stonk-research-v${version}-${rid}"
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

echo "Publishing stonk-research $version ($commit) for $rid"
dotnet publish "$repo_root/src/Stonk.Backtest.Cli/Stonk.Backtest.Cli.csproj" \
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

cat > "$bundle_dir/BUILD_INFO" <<INFO
version=$version
tag=v$version
commit=$commit
rid=$rid
INFO

# Allow list: the publish output must hold exactly the expected files.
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

archive="$name.$ext"
rm -f "$out_dir/$archive"
if [ "$ext" = "tar.gz" ]; then
  chmod 0755 "$bundle_dir/$exe"
  chmod 0644 "$bundle_dir/BUILD_INFO"
  # GNU tar options keep the archive free of local user/group names.
  tar --owner=0 --group=0 --numeric-owner --sort=name \
    -czf "$out_dir/$archive" -C "$stage" "$name"
else
  python_bin=""
  for candidate in python3 python; do
    if command -v "$candidate" >/dev/null 2>&1 && "$candidate" -c "import zipfile" >/dev/null 2>&1; then
      python_bin="$candidate"
      break
    fi
  done
  if [ -z "$python_bin" ]; then
    echo "error: python is required to write the zip" >&2
    exit 1
  fi
  "$python_bin" - "$stage" "$name" "$out_dir/$archive" <<'PY'
import os
import sys
import zipfile

stage, name, target = sys.argv[1:4]
folder = os.path.join(stage, name)
with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as z:
    for entry in sorted(os.listdir(folder)):
        info = zipfile.ZipInfo(f"{name}/{entry}", date_time=(1980, 1, 1, 0, 0, 0))
        info.compress_type = zipfile.ZIP_DEFLATED
        info.external_attr = 0o644 << 16
        with open(os.path.join(folder, entry), "rb") as f:
            z.writestr(info, f.read())
PY
fi
(cd "$out_dir" && sha256sum "$archive" > "$archive.sha256")

echo "Bundle: $out_dir/$archive"
cat "$out_dir/$archive.sha256"

if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
  {
    echo "### $archive"
    echo ""
    echo "SHA-256: \`$(cut -d' ' -f1 "$out_dir/$archive.sha256")\`"
    echo ""
  } >> "$GITHUB_STEP_SUMMARY"
fi
