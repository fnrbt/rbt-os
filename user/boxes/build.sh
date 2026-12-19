#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
if (( $# < 2 )); then echo 'usage: build.sh OUT.rbx SOURCE.fs ...' >&2; exit 2; fi
out=$1; shift
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
compiler=("${RBTC:-$(cd "$root" && tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
"${compiler[@]}" -o "$work/box.rbo" --entry main "$root/user/boxes/Port.fs" "$@"
dotnet fsi --exec "$root/tools/osimg/box.fsx" "$work/box.rbo" "$out"
