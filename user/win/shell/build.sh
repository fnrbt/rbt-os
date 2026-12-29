#!/usr/bin/env bash
# Build rbtshell.dll. ABSOLUTE_OUT receives the DLL, its import library, and in obj/ its objects.
# transport.obj alone defines RbtResourceCall, the only system call, so a test can link the others
# with a transport of its own.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
out=$1
mkdir -p "$out/obj"
work=$(mktemp -d "$out/.rbtshell.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

# Only Zig's MinGW headers are used, neither its compiler nor its CRT.
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -std=c23 -fms-extensions \
    -Wall -Wextra -Werror -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c rbtshell.c -o "$work/rbtshell.obj"
clang --target=x86_64-w64-windows-gnu -c ../resources/transport.S -o "$work/transport.obj"
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/rbtshell-fs.obj" RbtShell.fs

# The import list is complete: using anything else fails to link.
llvm-dlltool -m i386:x86-64 -D kernel32.dll -d kernel32.def -l "$work/kernel32.lib"
lld-link /dll /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /entry:DllMain /def:rbtshell.def /out:"$work/rbtshell.dll" /implib:"$work/rbtshell.lib" \
    "$work/rbtshell.obj" "$work/rbtshell-fs.obj" "$work/transport.obj" "$work/kernel32.lib"

imports=$(llvm-readobj --coff-imports "$work/rbtshell.dll" | sed -n 's/^ *\(Name\|Symbol\): //p' | xargs)
[[ $imports == 'kernel32.dll SetLastError (0)' ]] || { echo "rbtshell.dll: unexpected imports: $imports" >&2; exit 1; }
exports=$(llvm-readobj --coff-exports "$work/rbtshell.dll" | sed -n 's/^ *Name: //p' | sort | xargs)
[[ $exports == 'ShellExecuteExW ShellExecuteW' ]] || { echo "rbtshell.dll: unexpected exports: $exports" >&2; exit 1; }

mv "$work"/{rbtshell,rbtshell-fs,transport}.obj "$out/obj/"
mv "$work"/rbtshell.{dll,lib} "$out/"
