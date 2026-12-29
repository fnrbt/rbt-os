#!/usr/bin/env bash
# Build crypt32.dll. ABSOLUTE_OUT receives the DLL, its import library, and in obj/ its objects.
# transport.obj alone defines RbtResourceCall, so a test can link the others with a transport of its own.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
out=$1
mkdir -p "$out/obj"
work=$(mktemp -d "$out/.crypt32.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

# Only Zig's MinGW headers are used, neither its compiler nor its CRT.
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -std=c23 -fms-extensions \
    -Wall -Wextra -Werror -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
    -c crypt32.c -o "$work/crypt32-abi.obj"
clang --target=x86_64-w64-windows-gnu -c ../resources/transport.S -o "$work/transport.obj"
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/crypt32-fs.obj" Crypt32.fs

# The import list is complete: using anything else fails to link.
llvm-dlltool -m i386:x86-64 -D kernel32.dll -d kernel32.def -l "$work/kernel32.lib"
lld-link /dll /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /entry:DllMain /def:crypt32.def /out:"$work/crypt32.dll" /implib:"$work/crypt32.lib" \
    "$work/crypt32-abi.obj" "$work/crypt32-fs.obj" "$work/transport.obj" "$work/kernel32.lib"

imports=$(llvm-readobj --coff-imports "$work/crypt32.dll" | sed -n 's/^ *Name: //p' | sort | xargs)
[[ $imports == kernel32.dll ]] || { echo "crypt32.dll: unexpected imports: $imports" >&2; exit 1; }
exports=$(llvm-readobj --coff-exports "$work/crypt32.dll" | sed -n 's/^ *Name: //p' | sort)
[[ $exports == "$(sed -n 's/^    //p' crypt32.def)" ]] || { echo "crypt32.dll: unexpected exports: $exports" >&2; exit 1; }

mv "$work"/{crypt32-abi,crypt32-fs,transport}.obj "$out/obj/"
mv "$work"/crypt32.{dll,lib} "$out/"
