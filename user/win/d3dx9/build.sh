#!/usr/bin/env bash
# Build d3dx9_43.dll and its import library for the ReactOS desktop.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.d3dx9.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

# Only Zig's MinGW headers are used, neither its compiler nor its CRT.
sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -std=c23 -fms-extensions \
    -Wall -Wextra -Werror -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
    -c d3dx9.c -o "$work/d3dx9-abi.obj"
# Compilation order. Textures.fs needs BlockCompression.fs.
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/d3dx9-fs.obj" \
    ../../../../rbt-gpu/src/Core/BlockCompression.fs ../d3d9/Textures.fs D3dx9.fs
# The import list is complete: using anything else of KERNEL32 fails to link.
llvm-dlltool -m i386:x86-64 -D kernel32.dll -d kernel32.def -l "$work/kernel32.lib"
lld-link /dll /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /entry:DllMain /def:d3dx9_43.def /out:"$work/d3dx9_43.dll" /implib:"$work/d3dx9_43.lib" \
    "$work/d3dx9-abi.obj" "$work/d3dx9-fs.obj" "$work/kernel32.lib"
mv "$work"/d3dx9_43.{dll,lib} "$out/"
