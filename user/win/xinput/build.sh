#!/usr/bin/env bash
# Build xinput1_3.dll. ABSOLUTE_OUT receives the DLL and its import library.
# Needs clang, lld-link and zig on PATH.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.xinput.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

# Only Zig's MinGW headers are used, neither its compiler nor its CRT.
sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -ffunction-sections -fdata-sections \
    -fms-extensions -fwrapv -std=c23 -Wall -Wextra -Werror -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c xinput.c -o "$work/abi.obj"
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/fs.obj" Xinput.fs

# The only system call. With it, the DLL needs no imports and no entry point.
clang --target=x86_64-w64-windows-gnu -c ../resources/transport.S -o "$work/resource.obj"
lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /dll /noentry /def:xinput1_3.def /out:"$work/xinput1_3.dll" /implib:"$work/xinput1_3.lib" \
    "$work/abi.obj" "$work/fs.obj" "$work/resource.obj"
mv "$work"/xinput1_3.{dll,lib} "$out/"
