#!/usr/bin/env bash
# Build the shared desktop server, Wisp shell and renderer as one guest.
# Exercise the linked package before publishing it for provisioning.
set -euo pipefail
output=
if [[ $# == 2 && $1 == --emit ]]; then
    output=$(realpath -m "$2")
elif [[ $# != 0 ]]; then
    echo "usage: $0 [--emit Composit.rbo]" >&2
    exit 2
fi
cd "$(dirname "$0")/../.."
[[ $(uname -sm) == 'Linux x86_64' ]] || { echo 'Requires Linux x86-64' >&2; exit 1; }
compiler=$(dirname "$(realpath -e "${RBTC:-$(tools/build/b path rbtc)}")")
mkdir -p .cache
work=$(mktemp -d "$PWD/.cache/composit-rbo.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
ulimit -c 0
dotnet fsi --exec ../rbt-composit/tools/generate-motif-shaders.fsx --check
mapfile -t sources < <(bash scripts/os_files.sh tools/managed-rbo/composit.txt)
cd tools/managed-rbo
dotnet build ManagedRbo.fsproj --artifacts-path "$work" -o "$work/host" -p:CompilerDir="$compiler" --nologo -v:q
host=$work/host/ManagedRbo.dll
dotnet "$host" emit-compositor "$work/Composit.rbo" "${sources[@]/#/../../}"
dotnet "$host" run-compositor "$work/Composit.rbo"
if [[ -n $output ]]; then cp -- "$work/Composit.rbo" "$output"; fi
