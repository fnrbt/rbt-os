#!/usr/bin/env bash
# Experimental Win64 ABI gate: bash pe/run.sh ABSOLUTE_OUTPUT (a directory holding rbtx_nt.dll).
set -euo pipefail

here=$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
out=${1:-}
if [[ $out != /* || ! -f $out/rbtx_nt.dll ]]; then
    echo "usage: run.sh ABSOLUTE_OUTPUT (containing rbtx_nt.dll)" >&2
    exit 2
fi
cd -- "$out"
python3 "$here/publish.py"

wine=${WINE:-wine}
wineserver=${WINESERVER:-wineserver}
export WINEARCH=${WINEARCH-win64} WINEDEBUG=${WINEDEBUG--all}
export WINEDLLOVERRIDES=${WINEDLLOVERRIDES-mscoree,mshtml=}

prefix=$(mktemp -d "$PWD/wineprefix.XXXXXX")
export WINEPREFIX=$prefix
cleanup() {
    "$wineserver" -k || :
    "$wineserver" -w || :
    rm -rf -- "$prefix"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

timeout --foreground -k 5 180 "$wine" wineboot.exe -i

# The clients rendezvous through named events, so they must overlap.
timeout -k 5 60 "$wine" static.exe & static_pid=$!
timeout -k 5 60 "$wine" dynamic.exe & dynamic_pid=$!
static=0 dynamic=0
wait "$static_pid" || static=$?
wait "$dynamic_pid" || dynamic=$?
if ((static || dynamic)); then
    echo "FAIL: static.exe exited $static, dynamic.exe exited $dynamic (124 = timeout)" >&2
    exit 1
fi
echo "PASS: static.exe and dynamic.exe"
