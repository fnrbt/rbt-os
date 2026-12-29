#!/usr/bin/env bash
# Run the functions of Microsoft's unmodified Vertices.cpp natively against the
# DLLs of a build-client.sh --vertices output. The window stays hidden, so this
# proves API behavior up to the first show, not rendered pixels.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: check.sh ABSOLUTE_OUTPUT' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: Vertices consumer test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
dlls=$1
for name in user32 d3d9 kernel32; do
    [[ -f $dlls/$name.dll ]] || { echo "missing $dlls/$name.dll: run build-client.sh with --vertices" >&2; exit 2; }
done
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")/../.."

# What vertices.sh expects from build-client.sh.
sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
roscc=(clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -fno-unwind-tables
       -fno-asynchronous-unwind-tables -O2 -ffunction-sections -fdata-sections)
rosincludes=(-DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601
             -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any")
link=(lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0)
# The sample object, startup object and SDK import libraries, as in client.exe.
source d3d9/tests/vertices.sh --objects

"${roscc[@]}" "${rosincludes[@]}" -std=gnu++17 -nostdinc++ -fno-exceptions -fno-rtti -Wall -Wextra -Werror \
    -c d3d9/tests/consumer.cpp -o "$work/consumer.obj"
# wWinMain is never called, but keeps the sample's exact import list, which
# pe.py requires.
"${link[@]}" /entry:TestMain /include:wWinMain /base:0x8000000000 /out:"$work/consumer.exe" \
    "$work/consumer.obj" "$work/client.obj" "${libraries[@]}"
python3 -s -B d3d11/tests/image.py "$work/consumer.exe" "$dlls" "$work/consumer.image" d3d9 kernel32
clang -O2 -Wall -Wextra -Werror d3d11/tests/run.c -o "$work/run"

status=0
"$work/run" "$work/consumer.image" consumer.cpp || status=$?
case $status in
    0|1|2) ;; # run already explained these.
    159) echo 'consumer.cpp: killed by SIGSYS: PE code made a system call' >&2 ;;
    *) echo "consumer.cpp: exited with status $status (139 is a memory fault)" >&2 ;;
esac
exit "$status"
