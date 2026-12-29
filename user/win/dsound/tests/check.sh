#!/usr/bin/env bash
# Run an SDK consumer natively against the objects of a build.sh output, the same ones that are in
# dsound.dll, on top of the real ../../wave/{winmm,wavein,mci}.c and Wave.fs. Only KERNEL32 and the
# device are simulated (../../wave/tests/host), so this proves neither ReactOS's side nor the PE
# import tables.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: check.sh ABSOLUTE_OUT' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: DirectSound consumer test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
built=$1
for name in obj/dsound-abi.obj obj/dsound-fs.obj; do
    [[ -f $built/$name ]] || { echo "missing $built/$name: run build.sh first" >&2; exit 2; }
done
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

# As in ../build.sh: Zig's MinGW headers if it is installed, or else the system's.
if command -v zig >/dev/null; then
    sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
    headers=(-isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any")
else
    sdk=/usr/x86_64-w64-mingw32/include
    [[ -f $sdk/windows.h ]] || { echo "need zig or the MinGW x86_64 headers in $sdk" >&2; exit 2; }
    headers=(-isystem "$sdk" -Wno-inconsistent-dllimport)
fi
# compile SOURCE OBJECT [OPTION...]
compile() {
    # Freestanding, since there is no CRT: Clang must not turn loops into memset calls.
    clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -fms-extensions -fwrapv -std=c2x \
        -Wall -Wextra -Werror -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        "${headers[@]}" -c "$1" -o "$2" "${@:3}"
}
compile consumer.c "$work/consumer.obj"
compile bridge.c "$work/bridge.obj"
# As in ../../wave/build.sh, except that dsound.dll's DllMain is in the same image.
for source in winmm wavein mci; do
    compile "../../wave/$source.c" "$work/$source.obj" \
        -DUNICODE -D_UNICODE -Wno-inconsistent-dllimport -DDllMain=WaveDllMain
done
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/wave.obj" ../../wave/Wave.fs

# 4217: the objects import functions that winmm.obj and bridge.obj define, as intended here.
# noref: as in ../../dinput8/tests/check.sh, section GC would drop what the imports point to.
lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0 /ignore:4217 /opt:noref \
    /entry:TestMain /base:0x8000000000 /out:"$work/consumer.exe" \
    "$work/consumer.obj" "$work/bridge.obj" "$built/obj/dsound-abi.obj" "$built/obj/dsound-fs.obj" \
    "$work"/{winmm,wavein,mci,wave}.obj
python3 -s -B ../../dinput8/tests/flatten.py "$work/consumer.exe" "$work/consumer.image"
"${CC:-cc}" -std=gnu2x -O1 -g -fshort-wchar -pthread -Wall -Wextra -Werror -I../../wave/tests/host \
    runner.c ../../wave/tests/host/kernel32.c -o "$work/runner"

status=0
timeout -s KILL 120 "$work/runner" "$work/consumer.image" consumer.c || status=$?
case $status in
    0|1|2) ;; # The runner already explained these.
    134) echo 'consumer.c: aborted: a KERNEL32 or device call that the real system would not survive' >&2 ;;
    137) echo 'consumer.c: timed out' >&2 ;;
    139) echo 'consumer.c: memory fault, perhaps past the end of a heap block or after its release' >&2 ;;
    *) echo "consumer.c: exited with status $status" >&2 ;;
esac
exit "$status"
