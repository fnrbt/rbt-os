#!/usr/bin/env bash
# Build xinput-probe.exe, which runs in the guest, into ABSOLUTE_OUT. xinput1_3.dll is not needed
# here: the .def files next to this script are the complete import lists.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT' >&2; exit 2; }
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.xinput-probe.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"

# Only Zig's MinGW headers are used, neither its compiler nor its CRT.
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -ffunction-sections -fdata-sections \
    -fms-extensions -fwrapv -std=c23 -Wall -Wextra -Werror -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c probe.c -o "$work/probe.obj"
libs=()
for dll in xinput1_3 kernel32 ntdll; do
    llvm-dlltool -m i386:x86-64 -D "$dll.dll" -d "$dll.def" -l "$work/$dll.lib"
    libs+=("$work/$dll.lib")
done
lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /entry:ProbeMain /out:"$work/xinput-probe.exe" "$work/probe.obj" "${libs[@]}"
mv "$work/xinput-probe.exe" "$out/"
