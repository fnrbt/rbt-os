#!/usr/bin/env bash
# Usage: test.sh BUNDLE.rbo [SCREENSHOT.ppm]   (build.sh emits the bundle)
# SCREENSHOT.ppm also gets a sibling SCREENSHOT-ime.ppm with mixed scripts and a composition.
# HOST may name a directory with a built ManagedRbo.dll; otherwise one is built.
set -euo pipefail
bundle=$(realpath -e -- "${1:?bundle .rbo path}")
shot=()
if [[ -n ${2:-} ]]; then shot=("$(realpath -m -- "$2")"); fi
here=$(dirname "$(realpath -e "$0")")
if [[ -n ${HOST:-} ]]; then host=$(realpath -e -- "$HOST"); fi
cd "$here/../../.."
ulimit -c 0
mkdir -p .cache
work=$(mktemp -d "$PWD/.cache/pkg-write-test.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
if [[ -z ${HOST:-} ]]; then
    compiler=$(dirname "$(realpath -e "${RBTC:-$(tools/build/b path rbtc)}")")
    host=$work/host
    dotnet build tools/managed-rbo/ManagedRbo.fsproj --artifacts-path "$work" -o "$host" -p:CompilerDir="$compiler" --nologo -v:q
fi
dotnet build "$here/WriteTests.fsproj" --artifacts-path "$work" -o "$work/test" -p:HostDir="$host" --nologo -v:q
cd tools/managed-rbo
dotnet "$work/test/WriteTests.dll" "$bundle" "${shot[@]}"
