#!/usr/bin/env bash
# Build winspool.drv. ABSOLUTE_OUT receives the DLL, its import library, and in obj/ its objects.
# transport.obj alone defines PrintRequest, so a test can link the others with a transport of its own.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
out=$1
mkdir -p "$out/obj"
work=$(mktemp -d "$out/.winspool.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

# Only Zig's MinGW headers are used, neither its compiler nor its CRT.
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
compile() {
    clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -std=c23 -fms-extensions \
        -Wall -Wextra -Werror -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c "$1" -o "$2"
}
compile winspool.c "$work/winspool-abi.obj"
compile transport.c "$work/transport.obj"
# RbtResourceCall, the only system call, which only transport.obj uses.
clang --target=x86_64-w64-windows-gnu -c ../resources/transport.S -o "$work/resource.obj"
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/winspool-fs.obj" Winspool.fs

# The import list is complete: using anything else fails to link.
llvm-dlltool -m i386:x86-64 -D kernel32.dll -d kernel32.def -l "$work/kernel32.lib"
lld-link /dll /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /entry:DllMain /def:winspool.def /out:"$work/winspool.drv" /implib:"$work/winspool.lib" \
    "$work"/{winspool-abi,winspool-fs,transport,resource}.obj "$work/kernel32.lib"

# It may reach nothing but KERNEL32, and in particular no other spooler.
imports=$(llvm-readobj --coff-imports "$work/winspool.drv" | sed -n 's/^ *Name: //p' | sort | xargs)
[[ $imports == kernel32.dll ]] || { echo "winspool.drv: unexpected imports: $imports" >&2; exit 1; }
exports=$(llvm-readobj --coff-exports "$work/winspool.drv" | sed -n 's/^ *Name: //p' | sort | xargs)
expected=$(sed -n 's/^    //p' winspool.def | sort | xargs)
[[ $exports == "$expected" ]] || { echo "winspool.drv: unexpected exports: $exports" >&2; exit 1; }

mv "$work"/{winspool-abi,winspool-fs,transport,resource}.obj "$out/obj/"
mv "$work"/winspool.{drv,lib} "$out/"
