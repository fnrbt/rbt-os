#!/usr/bin/env bash
# Build winmm.dll and its import library for the ReactOS desktop.
#
# WINMM_SDK selects the MinGW headers. Neither choice uses a CRT or a MinGW compiler.
#   zig    (default) Zig's; needs zig, python3 and llvm-dlltool.
#   mingw  the system's in /usr/x86_64-w64-mingw32/include; needs only clang 18 or later and lld-link.
set -euo pipefail
usage='usage: [WINMM_SDK=zig|mingw] [RBTC=COMPILER] build.sh ABSOLUTE_OUT'
[[ $# == 1 && $1 == /* ]] || { echo "$usage" >&2; exit 2; }
sdk=${WINMM_SDK:-zig}
[[ $sdk == zig || $sdk == mingw ]] || { echo "$usage" >&2; exit 2; }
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

# The import list is complete: using anything else of KERNEL32, or a CRT, fails to link.
if [[ $sdk == zig ]]; then
    include=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
    headers=(-isystem "$include/x86_64-windows-gnu" -isystem "$include/any-windows-any")
    llvm-dlltool -m i386:x86-64 -D kernel32.dll -d kernel32.def -l "$work/kernel32.lib"
else
    include=/usr/x86_64-w64-mingw32/include
    [[ -f $include/windows.h ]] || { echo "WINMM_SDK=mingw needs the MinGW x86_64 headers in $include" >&2; exit 2; }
    headers=(-isystem "$include")
    lld-link /lib /machine:x64 /def:kernel32.def /out:"$work/kernel32.lib"
fi

# Unlike in ../build-client.sh, unwind tables stay: the desktop's loader accepts them, and callbacks
# unwind through this DLL. The SDK declares these functions as imports; this DLL defines them.
# c2x is C23 by the name that Clang 18 and its successors all accept.
objects=()
for source in winmm timer wavein mci mmio playsound; do
    clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -std=c2x -fms-extensions \
        -Wall -Wextra -Werror -Wno-inconsistent-dllimport \
        -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        "${headers[@]}" -c "$source.c" -o "$work/$source.obj"
    objects+=("$work/$source.obj")
done
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/winmm-fs.obj" Wave.fs mmio.fs
# Each entry point calls the next: PlaySoundMain, WinmmMain in timer.c, DllMain in winmm.c.
lld-link /dll /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /entry:PlaySoundMain /def:winmm.def /out:"$work/winmm.dll" /implib:"$work/winmm.lib" \
    "${objects[@]}" "$work/winmm-fs.obj" "$work/kernel32.lib"
mv "$work"/winmm.{dll,lib} "$out/"
