#!/usr/bin/env bash
# Provision once, then pass this same image to each application boot.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $# == 1 ]] || { echo 'usage: scripts/build_root_env.sh NEW_IMAGE' >&2; exit 2; }
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir "$work/seed"
export RBTC=${RBTC:-$(tools/build/b path rbtc)}
bash tools/managed-rbo/run.sh "$work/seed"
sh user/dinah/build.sh "$work/unit"
cp "$work/unit/"{dinah.elf,environment.dnu} "$work/seed/"
compiler=("$RBTC")
if [[ $RBTC == *.dll ]]; then compiler=(dotnet "$RBTC"); fi
"${compiler[@]}" -o "$work/seed/blend.rbo" --entry main user/boxes/Port.fs ../rbt-renderer/PixelRaster.fs user/boxes/Blend.fs
for n in 1 2 3; do
    printf 'module Accent\nlet main () = Port.input () + %sL\n' "$n" >"$work/Accent.fs"
    "${compiler[@]}" -o "$work/seed/accent$n.rbo" --entry main user/boxes/Port.fs "$work/Accent.fs"
done
# Provider schema 1, document 1. No session endpoint is serialized.
printf '\001\001' >"$work/seed/grants"
python3 scripts/storage/root_disk.py "$1" "$work/seed"
