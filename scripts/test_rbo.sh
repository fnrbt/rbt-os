#!/usr/bin/env bash
# Compare the freestanding linker with the host packer on real compiler
# output, then lower the loader against the actual IPC and memory layers.
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p .cache
work=$(mktemp -d "$PWD/.cache/rbo.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
compiler=("${RBTC:-$(tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
export TMPDIR=$work
"${compiler[@]}" -o "$work/blend.rbo" --entry main user/boxes/Port.fs ../rbt-renderer/PixelRaster.fs user/boxes/Blend.fs
dotnet fsi --exec tools/osimg/box.fsx "$work/blend.rbo" "$work/blend.rbx"
dotnet fsi --define:RBO_HOST --exec scripts/test_rbo.fsx "$work"
dotnet fsi --define:RBO_HOST --exec scripts/test_rbo_foreign.fsx
"${compiler[@]}" --run --define RBO_HOST --entry main os/rbo.fs "$work/probe.fs" 2>&1 | tee "$work/run.log"
grep -qx 'result 1' "$work/run.log"

mapfile -t layers < <(awk 'NF && $1 !~ /^#/ {print $1} $1 == "os/ipc.fs" {exit}' os/files.txt)
"${compiler[@]}" --kernel --define ADDR64 --define RBT -o "$work/probe.rbo" --entry main \
    os/rbt_prelude.fs "${layers[@]}" os/rbo.fs "$work/probe.fs"
echo 'PASS: RBTAOTM1 scalar linker and native IPC loader compile'
