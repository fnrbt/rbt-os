#!/usr/bin/env bash
# Build winhttp.dll and its import library in ABSOLUTE_OUT. See winhttp.c for what it is not.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.winhttp.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

# Only Zig's MinGW headers are used, neither its compiler nor its CRT.
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-builtin -fno-stack-protector -O2 -std=c23 -fms-extensions \
    -Wall -Wextra -Werror -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c winhttp.c -o "$work/winhttp.obj"
clang --target=x86_64-w64-windows-gnu -c ../resources/transport.S -o "$work/transport.obj"
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/winhttp-fs.obj" WinHttp.fs

# The import list is complete: using anything else fails to link.
llvm-dlltool -m i386:x86-64 -D kernel32.dll -d kernel32.def -l "$work/kernel32.lib"
lld-link /dll /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /entry:DllMain /def:winhttp.def /out:"$work/winhttp.dll" /implib:"$work/winhttp.lib" \
    "$work/winhttp.obj" "$work/winhttp-fs.obj" "$work/transport.obj" "$work/kernel32.lib"

imports=$(llvm-readobj --coff-imports "$work/winhttp.dll" | sed -n 's/^ *Name: //p' | sort | xargs)
[[ $imports == kernel32.dll ]] || { echo "winhttp.dll: unexpected imports: $imports" >&2; exit 1; }
exports=$(llvm-readobj --coff-exports "$work/winhttp.dll" | sed -n 's/^ *Name: //p' | sort | xargs)
expected=$(sed '1,2d' winhttp.def | sort | xargs)
[[ $exports == "$expected" ]] || { echo "winhttp.dll: unexpected exports: $exports" >&2; exit 1; }
mv "$work"/winhttp.{dll,lib} "$out/"
