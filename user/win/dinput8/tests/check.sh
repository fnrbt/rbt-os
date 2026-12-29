#!/usr/bin/env bash
# Run an SDK consumer natively against the objects of a build.sh output, the same ones that
# are in dinput8.dll. A synthetic USER32 and KERNEL32 replace the imports, so this proves the
# library's behavior on the documented USER32 and \\.\RbtMouse contracts, not the other side of
# either: neither ReactOS nor the compositor that grants the mouse runs here.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: check.sh ABSOLUTE_BUILD_OUTPUT' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: DirectInput consumer test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
built=$1
for name in dinput8.dll obj/dinput8-abi.obj obj/dinput8-fs.obj; do
    [[ -f $built/$name ]] || { echo "missing $built/$name: run build.sh first" >&2; exit 2; }
done
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"

exports=$(llvm-readobj --coff-exports "$built/dinput8.dll" | sed -n 's/^ *Name: //p')
[[ $exports == DirectInput8Create ]] || { echo "dinput8.dll: unexpected exports: $exports" >&2; exit 1; }

sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
for name in endpoint consumer; do
    # Freestanding, since there is no CRT: Clang must not turn loops into memset calls.
    clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -ffunction-sections -fdata-sections \
        -fms-extensions -fwrapv -std=c23 -Wall -Wextra -Werror -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c "$name.c" -o "$work/$name.obj"
done
# 4217: the objects import functions that endpoint.obj defines, as intended here.
# noref: lld-link synthesizes the __imp_ slots for those functions, but its section GC does not
# keep the -ffunction-sections definitions they point to. Every slot would then hold the image
# base, and the first USER32 or KERNEL32 call would fault there.
lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0 /ignore:4217 /opt:noref \
    /entry:TestMain /base:0x8000000000 /out:"$work/consumer.exe" \
    "$work/consumer.obj" "$work/endpoint.obj" "$built/obj/dinput8-abi.obj" "$built/obj/dinput8-fs.obj"
python3 -s -B flatten.py "$work/consumer.exe" "$work/consumer.image"
clang -O2 -Wall -Wextra -Werror ../../d3d11/tests/run.c -o "$work/run"

status=0
"$work/run" "$work/consumer.image" consumer.c || status=$?
case $status in
    0|1|2) ;; # run already explained these.
    159) echo 'consumer.c: killed by SIGSYS: PE code made a system call' >&2 ;;
    *) echo "consumer.c: exited with status $status (139 is a memory fault)" >&2 ;;
esac
exit "$status"
