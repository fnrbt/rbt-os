#!/usr/bin/env bash
set -euo pipefail
if [[ $# != 1 || $1 != /* ]]; then
    echo 'usage: build-client.sh <absolute-output-dir>' >&2
    exit 2
fi
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.build-client.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work
cd "$(dirname "$0")"

cc=(clang --target=x86_64-pc-windows-msvc)
cflags=(-ffreestanding -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables
        -O2 -Wall -Wextra -Werror)
link=(lld-link /machine:x64 /subsystem:native /nodefaultlib /fixed /nxcompat /timestamp:0)

./rtl/build.sh "$work" win64
"${cc[@]}" "${cflags[@]}" -DBUILD_NTDLL -c ntdll.c -o "$work/ntdll.obj"
"${cc[@]}" -c syscalls.S -o "$work/syscalls.obj"
"${link[@]}" /dll /noentry /base:0x8000010000 /def:ntdll.def \
    /out:"$work/ntdll.dll" /implib:"$work/ntdll.lib" "$work/ntdll.obj" "$work/syscalls.obj" "$work/rtl.obj"

./hive/build.sh "$work" win64
"${cc[@]}" "${cflags[@]}" -c client.c -o "$work/client.obj"
"${link[@]}" /entry:ClientMain /base:0x8000000000 /out:"$work/client.exe" \
    /opt:ref "$work/client.obj" "$work/hive.lib" "$work/ntdll.lib"

mv "$work/client.exe" "$work/ntdll.dll" "$out/"
