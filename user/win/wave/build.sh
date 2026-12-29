#!/usr/bin/env bash
# Build winmm.dll and its import library for the ReactOS desktop.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.winmm.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

# As in ../build-client.sh, only Zig's MinGW headers are used. Unlike there, unwind
# tables stay: the desktop's loader accepts them, and callbacks unwind through this DLL.
sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
# The SDK declares these functions as imports; this DLL defines them.
for source in winmm timer; do
    clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -std=c23 -fms-extensions \
        -Wall -Wextra -Werror -Wno-inconsistent-dllimport \
        -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
        -c "$source.c" -o "$work/$source.obj"
done
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/wave.obj" Wave.fs
llvm-dlltool -m i386:x86-64 -D kernel32.dll -d kernel32.def -l "$work/kernel32.lib"
lld-link /dll /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /entry:WinmmMain /def:winmm.def /out:"$work/winmm.dll" /implib:"$work/winmm.lib" \
    "$work/winmm.obj" "$work/timer.obj" "$work/wave.obj" "$work/kernel32.lib"
mv "$work"/winmm.{dll,lib} "$out/"
