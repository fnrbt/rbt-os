#!/usr/bin/env bash
# Usage: tools/build/b run bash harness/rbt/xheap.sh [--strict DEFINE SOURCE...]
# --strict only compiles main (5L), enabling DEFINE, RBT and ADDR64.
set -euo pipefail
D=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
R=$(cd "$D/../.." && pwd)
: "${RBTC:?run this harness with tools/build/b run}"
sources=("$R/os/rbt_prelude.fs" "$R/os/rc_attrs.fs")
if [[ $# == 0 ]]; then
    args=("${sources[@]}" "$D/xheap/Probe.fs")
elif [[ $# -ge 3 && $1 == --strict ]]; then
    args=("$1" "$2" "${sources[@]}" "${@:3}")
else
    echo 'Usage: xheap.sh [--strict DEFINE SOURCE...]' >&2
    exit 2
fi
b="$R/tools/build/b"
mkdir -p "$R/.cache"
W=$(mktemp -d -p "$R/.cache" rbt-xheap.XXXXXX)
trap 'rm -rf "$W"' EXIT
export TMPDIR="$W"
ulimit -c 0
# The CLI uses report mode. Exercise strict mode in the same pinned compiler
# assemblies, rather than accepting a successful compile as a rejection.
if ! "$b" slot --tag rbt-xheap-build -- dotnet build "$D/xheap/Xheap.fsproj" -c Release \
        --artifacts-path "$W/artifacts" -o "$W/driver" -p:RbtDir="$(dirname "$RBTC")" \
        -nodeReuse:false > "$W/build.log" 2>&1; then
    cat "$W/build.log" >&2
    exit 1
fi
"$b" slot --tag rbt-xheap -- dotnet "$W/driver/Xheap.dll" "${args[@]}"
