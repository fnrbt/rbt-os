#!/usr/bin/env bash
# Build the Orbit package: build.sh OUTPUT.rbo [HOST-DIRECTORY]
# With a directory, keeps the ManagedRbo host there for scripts/test_orbit_guest.fsx.
set -euo pipefail
out="${1:?output .rbo path}"
out=$(realpath -m -- "$out")
host="${2:+$(realpath -m -- "$2")}"
cd "$(dirname "$0")/../../.."
[[ $(uname -sm) == 'Linux x86_64' ]] || { echo 'Requires Linux x86-64' >&2; exit 1; }
compiler=$(dirname "$(realpath -e "${RBTC:-$(tools/build/b path rbtc)}")")
mkdir -p .cache "$(dirname "$out")"
work=$(mktemp -d "$PWD/.cache/pkg-orbit-rbo.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
host=${host:-$work/host}
ulimit -c 0
mapfile -t sources < <(bash scripts/os_files.sh user/apps/pkg_orbit/sources.txt)
cd tools/managed-rbo
dotnet build ManagedRbo.fsproj -m:1 --disable-build-servers --artifacts-path "$work" -o "$host" -p:CompilerDir="$compiler" --nologo -v:q
# Not run-app: that exercises Notes.
dotnet "$host/ManagedRbo.dll" emit-app "$out" "${sources[@]/#/../../}"
