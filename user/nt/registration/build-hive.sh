#!/usr/bin/env bash
# Build a stock .DEFAULT hive from the upstream default-user registry INF.
# Use the same UTF-16 conversion and hive compiler as the ReactOS boot media.
set -euo pipefail
[[ $# == 2 ]] || { echo 'usage: build-hive.sh REACTOS_CACHE OUTPUT_DIR' >&2; exit 2; }
upstream=$(realpath -- "$1")
out=$(realpath -m -- "$2")
case "$out/" in
    "$upstream/"*) echo 'hive output must be outside the ReactOS cache' >&2; exit 2 ;;
esac
boot=$upstream/src/boot/bootdata
tools=$upstream/out/host-tools/bin
mkdir -p -- "$out"
work=$(mktemp -d "$out/.default-hive.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
export TMPDIR=$work
cd "$work"
"$tools/utf16le" "$boot/hivedef.inf" hivedef.inf
"$tools/mkhive" -h:DEFAULT -d:. hivedef.inf
mv -fT -- default "$out/default.hiv"
