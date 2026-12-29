#!/usr/bin/env bash
# Build xaudio2_7.dll over ../wave's winmm.dll. ABSOLUTE_OUT receives the DLL and, in obj/, the two
# objects it is linked from. There is no import library: applications get the DLL from COM.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
out=$1
mkdir -p "$out/obj"
work=$(mktemp -d "$out/.xaudio2.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

# Only Zig's MinGW headers are used, neither its compiler nor its CRT.
sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 \
    -ffunction-sections -fdata-sections -fms-extensions -fwrapv -std=c23 -Wall -Wextra -Werror \
    -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c xaudio2.c -o "$work/xaudio2-abi.obj"
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/xaudio2-fs.obj" Xaudio2.fs

# The import lists are complete: using anything else of these DLLs fails to link.
for dll in winmm kernel32 advapi32; do
    llvm-dlltool -m i386:x86-64 -D "$dll.dll" -d "$dll.def" -l "$work/$dll.lib"
done
lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /dll /entry:DllMain /def:xaudio2_7.def /out:"$work/xaudio2_7.dll" /implib:"$work/unused.lib" \
    "$work/xaudio2-abi.obj" "$work/xaudio2-fs.obj" "$work/winmm.lib" "$work/kernel32.lib" "$work/advapi32.lib"
mv "$work"/xaudio2-{abi,fs}.obj "$out/obj/"
mv "$work/xaudio2_7.dll" "$out/"
