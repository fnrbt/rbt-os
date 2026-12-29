#!/usr/bin/env bash
# Build dsound.dll over ../wave's winmm.dll. ABSOLUTE_OUT receives the DLL, its import library,
# and in obj/ the two objects it is linked from.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
out=$1
mkdir -p "$out/obj"
work=$(mktemp -d "$out/.dsound.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

# Only MinGW headers are used, Zig's if it is installed or else the system's: no Zig compiler, no CRT.
if command -v zig >/dev/null; then
    sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
    headers=(-isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any")
else
    sdk=/usr/x86_64-w64-mingw32/include
    [[ -f $sdk/windows.h ]] || { echo "need zig or the MinGW x86_64 headers in $sdk" >&2; exit 2; }
    headers=(-isystem "$sdk" -Wno-inconsistent-dllimport)
fi
# c2x: Clang 18 and later both accept this name.
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -ffunction-sections -fdata-sections \
    -fms-extensions -fwrapv -std=c2x -Wall -Wextra -Werror -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    "${headers[@]}" -c dsound.c -o "$work/dsound-abi.obj"
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/dsound-fs.obj" Dsound.fs

# The import lists are complete: using anything else of either DLL fails to link.
for dll in winmm kernel32; do
    if command -v llvm-dlltool >/dev/null; then
        llvm-dlltool -m i386:x86-64 -D "$dll.dll" -d "$dll.def" -l "$work/$dll.lib"
    else
        lld-link /lib /machine:x64 /def:"$dll.def" /out:"$work/$dll.lib"
    fi
done
lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /dll /entry:DllMain /def:dsound.def /out:"$work/dsound.dll" /implib:"$work/dsound.lib" \
    "$work/dsound-abi.obj" "$work/dsound-fs.obj" "$work/winmm.lib" "$work/kernel32.lib"
mv "$work"/dsound-{abi,fs}.obj "$out/obj/"
mv "$work"/dsound.{dll,lib} "$out/"
