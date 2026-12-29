#!/usr/bin/env bash
# Build avifil32.dll. ABSOLUTE_OUT receives the DLL, its import library, and in obj/ the two objects
# it is linked from. Needs clang 18 or later, lld-link, and MinGW-w64 headers: Zig's or the system's.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
# RBTC overrides the pinned F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
out=$1
cd "$(dirname "$0")"
if [[ -z $rbtc ]]; then rbtc=$(../../../tools/build/b path rbtc); fi
mkdir -p "$out/obj"
work=$(mktemp -d "$out/.avifil32.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global

# Only the headers are used, neither Zig's compiler nor any CRT.
if command -v zig >/dev/null; then
    sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
    headers=(-isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any")
else
    headers=(-isystem /usr/x86_64-w64-mingw32/include)
fi
# c2x is C23 by the name that Clang 18 and its successors all accept.
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -ffunction-sections -fdata-sections \
    -fms-extensions -fwrapv -std=c2x -Wall -Wextra -Werror \
    -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 "${headers[@]}" -c avifil32.c -o "$work/avifil32-abi.obj"
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/avifil32-fs.obj" Avi.fs

# The import list is complete: using anything else of KERNEL32, or a CRT, fails to link.
# lld-link makes the import library, since not every LLVM package has llvm-dlltool.
lld-link /lib /machine:x64 /def:kernel32.def /out:"$work/kernel32.lib"
lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /dll /entry:DllMain /def:avifil32.def /out:"$work/avifil32.dll" /implib:"$work/avifil32.lib" \
    "$work/avifil32-abi.obj" "$work/avifil32-fs.obj" "$work/kernel32.lib"
mv "$work"/avifil32-{abi,fs}.obj "$out/obj/"
mv "$work"/avifil32.{dll,lib} "$out/"
