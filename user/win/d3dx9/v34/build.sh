#!/usr/bin/env bash
# Build d3dx9_34.dll and its import library. Nothing is deployed.
#   bash build.sh ABSOLUTE_OUT
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
# Needs clang, lld-link and the system's MinGW-w64 headers.
#
# With --compile, the DLL also exports D3DXCompileShader, and imports msvcrt.dll:
#   VKD3D_ARCHIVE=/absolute/vkd3d-2.2.tar.xz VKD3D_SPIRV_INCLUDE=/absolute/headers/usr/include \
#       bash build.sh ABSOLUTE_OUT --compile
# It then contains vkd3d-shader, which is under the LGPL. compile.sh says where to get these inputs, and how
# to relink the DLL with d3dx9_34-relink in the output. d3dx9_34-licenses there belongs to the DLL too.
#
# tests/check.sh sources this file for wincc and build_d3dx9_34, to test the objects it links.
set -euo pipefail

wincc=(clang --target=x86_64-w64-windows-gnu -std=c23 -Wall -Wextra -Werror -O2 -ffreestanding
       -fms-extensions -fno-stack-protector -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601)

# Link the objects and kernel32.lib in the directory $1 to d3dx9_34.dll and d3dx9_34.lib in $2. Further
# arguments are for the linker.
link_d3dx9_34() {
    local objects=$1 out=$2 here
    shift 2
    here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
    lld-link /dll /noentry /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
        /def:"$here/d3dx9_34.def" /out:"$out/d3dx9_34.dll" /implib:"$out/d3dx9_34.lib" \
        "$objects/d3dx934-abi.obj" "$objects/disassembly-abi.obj" "$objects/surfaces-abi.obj" \
        "$objects/constants-abi.obj" "$objects/save-abi.obj" "$objects/d3dx934-fs.obj" "$objects/kernel32.lib" "$@"
}

# Leave d3dx9_34.dll, d3dx9_34.lib, d3dx934-abi.obj, disassembly-abi.obj, surfaces-abi.obj,
# constants-abi.obj, save-abi.obj, d3dx934-fs.obj and kernel32.lib in the directory $1. Further arguments
# are for the linker.
build_d3dx9_34() {
    local work=$1 here
    shift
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
    # Without further arguments, the import list is complete: using the CRT or anything else of KERNEL32
    # fails to link.
    lld-link /lib /def:"$here/kernel32.def" /machine:x64 /out:"$work/kernel32.lib"
    link_d3dx9_34 "$work" "$work" "$@"
}

if [[ ${BASH_SOURCE[0]} == "$0" ]]; then
    [[ $# -ge 1 && $# -le 2 && $1 == /* && ${2:---compile} == --compile ]] ||
        { echo 'usage: build.sh ABSOLUTE_OUT [--compile]' >&2; exit 2; }
    if [[ $# == 2 ]]; then
        [[ ${VKD3D_ARCHIVE:-} == /* && ${VKD3D_SPIRV_INCLUDE:-} == /* ]] ||
            { echo 'build.sh: --compile needs absolute VKD3D_ARCHIVE and VKD3D_SPIRV_INCLUDE' >&2; exit 2; }
    fi
    mkdir -p "$1"
    work=$(mktemp -d "$1/.d3dx9_34.XXXXXXXX")
    trap 'rm -rf "$work"' EXIT
    if [[ $# == 1 ]]; then
        build_d3dx9_34 "$work"
    else
        here=$(cd "$(dirname "$0")" && pwd)
        source "$here/compile.sh"
        unpack_vkd3d "$work" "$work/vkd3d"
        "${wincc[@]}" -I"$work/vkd3d-2.2/include" -c "$here/compile.c" -o "$work/compile-abi.obj"
        build_vkd3d "$work/vkd3d-2.2" "$work/vkd3d"
        build_d3dx9_34 "$work" "$work/compile-abi.obj" "${vkd3d_link[@]}"
        save_vkd3d_notices "$work/vkd3d-2.2" "$work/vkd3d" "$1/d3dx9_34-licenses"
        mkdir -p "$1/d3dx9_34-relink"
        cp "$work"/*-abi.obj "$work/d3dx934-fs.obj" "$work/kernel32.lib" \
            "$here/d3dx9_34.def" "$here/build.sh" "$here/compile.sh" "$1/d3dx9_34-relink/"
    fi
    mv "$work"/d3dx9_34.{dll,lib} "$1/"
fi
