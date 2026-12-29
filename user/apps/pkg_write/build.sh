#!/usr/bin/env bash
set -euo pipefail
out="${1:?output .rbo path}"
out=$(realpath -m -- "$out")
cd "$(dirname "$0")/../../.."
[[ $(uname -sm) == 'Linux x86_64' ]] || { echo 'Requires Linux x86-64' >&2; exit 1; }
compiler=$(dirname "$(realpath -e "${RBTC:-$(tools/build/b path rbtc)}")")
mkdir -p .cache "$(dirname "$out")"
work=$(mktemp -d "$PWD/.cache/pkg-write-rbo.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
ulimit -c 0
mapfile -t sources < <(bash scripts/os_files.sh user/apps/pkg_write/sources.txt)
cd tools/managed-rbo
dotnet build ManagedRbo.fsproj --artifacts-path "$work" -o "$work/host" -p:CompilerDir="$compiler" --nologo -v:q
dotnet "$work/host/ManagedRbo.dll" emit-app "$out" "${sources[@]/#/../../}"
