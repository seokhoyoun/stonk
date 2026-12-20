#!/usr/bin/env bash
# The fixed small benchmark of `stonk-research search` (issue #129): made-up prices only, a fixed seed. Run it with two
# builds of the tool (before and after a change) and compare: the hashes must be the same, only the times may differ.
#
#   scripts/search-bench.sh <stonk-research> <work folder> [threads]
#
# <stonk-research> is the tool (a release's file, or `dotnet publish src/Stonk.Backtest.Cli -c Release -o <dir>`
# and <dir>/stonk-research). The work folder gets the made-up prices (made once, kept for the next run) and one
# result folder per search. Prints per search: wall seconds, the tool's own load and generation lines, the SHA-256 of
# search-ranking.json (without '\r') and of recipe.json without its createdAt line.
set -euo pipefail

if [ $# -lt 2 ]; then
  echo "usage: $0 <stonk-research> <work folder> [threads]" >&2
  exit 2
fi

tool=$1
work=$2
threads=${3:-4}
symbols=010000,010100,010200,010300,010400,010500,010600,010700,010800,010900

mkdir -p "$work"
if [ ! -d "$work/fake" ]; then
  "$tool" generate-synthetic --out "$work/fake" --symbols "$symbols" --from 2025-01-06 --days 220 --seed 42 >/dev/null
fi
mkdir -p "$work/daily" # empty: the daily bars are the regular-session minute bars folded (docs/daily-bar-format.md)

sha() { if command -v sha256sum >/dev/null; then sha256sum | cut -d' ' -f1; else shasum -a 256 | cut -d' ' -f1; fi; }

run() {
  local name=$1
  shift
  local out="$work/$name"
  rm -rf "$out"
  local start end
  start=$(date +%s.%N)
  "$tool" search --data "$work/fake" --out "$out" --cash 10000000 --symbols "$symbols" --blocks on \
    --population 16 --generations 3 --threads "$threads" --resume off --time-limit off --stall-generations off \
    --min-trades 2 --min-traded-days 1 --min-traded-symbols 1 --keep 3 "$@" >"$out.log" 2>&1
  end=$(date +%s.%N)
  echo "== $name"
  echo "wall $(awk "BEGIN { printf \"%.1f\", $end - $start }")s"
  grep -E '메모리에 올렸습니다|세대 [0-9]+/|확인 끝' "$out.log" || true
  echo "search-ranking.json sha256 $(tr -d '\r' <"$out/search-ranking.json" | sha)"
  echo "recipe.json (without createdAt) sha256 $(tr -d '\r' <"$out/recipe.json" | grep -v '"createdAt"' | sha)"
}

run holding --holding on --daily "$work/daily"
run blocks --folds 2
