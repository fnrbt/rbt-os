#!/usr/bin/env bash
# Run shader-constants.c natively against the Direct3D 9 engine, then render the frames
# it submitted in software and compare every pixel.
set -euo pipefail
[[ $# == 0 ]] || { echo 'usage: shader-constants.sh' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: shader constant test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

bash ../../../scripts/d3d_diff/capture.sh tests/shader-constants.c "$work"
dotnet fsi --quiet --nologo tests/replay.fsx constants "$work/frames"
