#!/usr/bin/env bash
# Build dinput8.dll for the desktop ReactOS USER32 and KERNEL32. ABSOLUTE_OUT receives the
# DLL, its import library, and in obj/ the two objects that tests/check.sh links.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
out=$1
mkdir -p "$out/obj"
work=$(mktemp -d "$out/.dinput8.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

# Only Zig's MinGW headers are used, neither its compiler nor its CRT.
sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -ffunction-sections -fdata-sections \
    -fms-extensions -fwrapv -std=c23 -Wall -Wextra -Werror -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c dinput8.c -o "$work/dinput8-abi.obj"
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/dinput8-fs.obj" Dinput8.fs

# The import lists are complete: using anything else of either DLL fails to link.
for dll in user32 kernel32; do
    llvm-dlltool -m i386:x86-64 -D "$dll.dll" -d "$dll.def" -l "$work/$dll.lib"
done
lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /dll /entry:DllMain /def:dinput8.def /out:"$work/dinput8.dll" /implib:"$work/dinput8.lib" \
    "$work/dinput8-abi.obj" "$work/dinput8-fs.obj" "$work/user32.lib" "$work/kernel32.lib"
mv "$work"/dinput8-{abi,fs}.obj "$out/obj/"
mv "$work"/dinput8.{dll,lib} "$out/"
