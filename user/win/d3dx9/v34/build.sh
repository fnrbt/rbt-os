#!/usr/bin/env bash
# Build d3dx9_34.dll and its import library. Nothing is deployed.
#   bash build.sh ABSOLUTE_OUT
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
# Needs clang, lld-link and the system's MinGW-w64 headers.
#
# tests/check.sh sources this file for wincc and build_d3dx9_34, to test the objects it links.
set -euo pipefail

wincc=(clang --target=x86_64-w64-windows-gnu -std=c23 -Wall -Wextra -Werror -O2 -ffreestanding
       -fms-extensions -fno-stack-protector -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601)

# Leave d3dx9_34.dll, d3dx9_34.lib, d3dx934-abi.obj, disassembly-abi.obj, surfaces-abi.obj,
# constants-abi.obj, save-abi.obj and d3dx934-fs.obj in the directory $1.
build_d3dx9_34() {
    local work=$1 here
    here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
    local rbtc=${RBTC:-$here/../../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
    "${wincc[@]}" -c "$here/d3dx934.c" -o "$work/d3dx934-abi.obj"
    "${wincc[@]}" -c "$here/disassembly.c" -o "$work/disassembly-abi.obj"
    "${wincc[@]}" -c "$here/surfaces.c" -o "$work/surfaces-abi.obj"
    "${wincc[@]}" -c "$here/constants.c" -o "$work/constants-abi.obj"
    "${wincc[@]}" -c "$here/save.c" -o "$work/save-abi.obj"
    # Compilation order
    TMPDIR=$work "$rbtc" --shared --no-heap --target x86_64-windows --emit-obj \
        -o "$work/d3dx934-fs.obj" "$here/D3dx934.fs" "$here/Disassembly.fs" "$here/Surfaces.fs" \
        "$here/Constants.fs" "$here/Save.fs" "$here/SaveJpeg.fs"
    # The import list is complete: using the CRT or anything else of KERNEL32 fails to link.
    lld-link /lib /def:"$here/kernel32.def" /machine:x64 /out:"$work/kernel32.lib"
    lld-link /dll /noentry /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
        /def:"$here/d3dx9_34.def" /out:"$work/d3dx9_34.dll" /implib:"$work/d3dx9_34.lib" \
        "$work/d3dx934-abi.obj" "$work/disassembly-abi.obj" "$work/surfaces-abi.obj" \
        "$work/constants-abi.obj" "$work/save-abi.obj" "$work/d3dx934-fs.obj" "$work/kernel32.lib"
}

if [[ ${BASH_SOURCE[0]} == "$0" ]]; then
    [[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
    mkdir -p "$1"
    work=$(mktemp -d "$1/.d3dx9_34.XXXXXXXX")
    trap 'rm -rf "$work"' EXIT
    build_d3dx9_34 "$work"
    mv "$work"/d3dx9_34.{dll,lib} "$1/"
fi
