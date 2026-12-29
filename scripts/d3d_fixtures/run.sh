#!/usr/bin/env bash
# Capture each D3D fixture, then diff its replayed frames.
# Usage: bash scripts/d3d_fixtures/run.sh OUTDIR [case ...]
# Use a fresh OUTDIR: a case whose diff directory is not empty fails.
# The first successful capture's engine objects are reused by later captures in this
# run. Set D3D9_NATIVE_REUSE_DIR to reuse existing objects from the start.
# Exit: 0 all passed, 1 any case failed, 2 usage error.
set -euo pipefail

[[ -n ${1:-} ]] || { echo "usage: $0 OUTDIR [case ...]" >&2; exit 2; }
fixtures=$(CDPATH='' cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
harness=$(dirname -- "$fixtures")/d3d_diff
mkdir -p -- "$1"
outdir=$(CDPATH='' cd -- "$1" && pwd -P)
shift
if (( ! $# )); then
  set -- lifecycle raster shading levels stateblock pure
  echo "note: skipping mip: derivative-based mip point filtering is unsupported." \
    "Opt in: bash scripts/d3d_fixtures/run.sh OUTDIR mip"
fi

reuse=${D3D9_NATIVE_REUSE_DIR:-}
unset D3D9_NATIVE_REUSE_DIR D3D9_NATIVE_OBJECT_DIR
temp=$(realpath -e -- "$(mktemp -d)")
trap 'rm -rf -- "$temp"' EXIT

status=0
attempt=0
fail() { echo "FAIL $1 ($2)" >&2; status=1; }

capture() {
  if [[ -n $reuse ]]; then
    D3D9_NATIVE_REUSE_DIR=$reuse bash "$harness/capture.sh" "$1" "$2"
    return
  fi
  # A failed capture may leave objects behind, so each attempt gets a new directory.
  attempt=$((attempt + 1))
  local objects=$temp/objects-$attempt
  D3D9_NATIVE_OBJECT_DIR=$objects bash "$harness/capture.sh" "$1" "$2" || return
  reuse=$objects
}

for arg in "$@"; do
  name=${arg#"$fixtures/"}; name=${name%.json}
  if [[ ! $name =~ ^[A-Za-z0-9_][A-Za-z0-9_.-]*$ || ! -f $fixtures/$name.c || ! -f $fixtures/$name.json ]]; then
    echo "error: invalid or unknown case: '$name'" >&2
    exit 2
  fi
  dest=$outdir/$name
  if [[ -d $dest/diff && -n $(ls -A -- "$dest/diff") ]]; then
    echo "error: diff directory is not empty: $dest/diff; use a fresh OUTDIR" >&2
    fail "$name" "stale output"
    continue
  fi
  # Replay only after a successful capture, so stale frames are never used.
  if ! capture "$fixtures/$name.c" "$dest" || [[ ! -s $dest/frames ]]; then
    fail "$name" capture
  elif ! bash "$harness/run.sh" "$dest/frames" "$fixtures/$name.json" "$dest/diff"; then
    fail "$name" replay
  else
    echo "PASS $name"
  fi
done
exit "$status"
