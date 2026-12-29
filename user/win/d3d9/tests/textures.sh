#!/usr/bin/env bash
# Run the Direct3D 9 texture code natively, then render the commands it sent and
# compare what each view samples.
set -euo pipefail
[[ $# == 0 ]] || { echo 'usage: textures.sh' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: texture test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global

sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
wincc=(clang --target=x86_64-w64-windows-gnu -std=gnu2x -Wall -Wextra -Werror -O2 -ffreestanding
       -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables
       -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601
       -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -I "$work")

dotnet ../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc.dll \
    --shared --no-heap --target x86_64-windows --emit-obj -o "$work/textures-fs.obj" \
    ../../../../rbt-gpu/src/Core/BlockCompression.fs Textures.fs
dotnet fsi texture-commands.fsx "$work/texture-commands.inc"
"${wincc[@]}" -c textures.c -o "$work/textures.obj"
"${wincc[@]}" -c tests/texture-consumer.c -o "$work/consumer.obj"
"${wincc[@]}" -c tests/texture-formats.c -o "$work/formats.obj"
lld-link /machine:x64 /entry:TestMain /fixed /base:0x8000000000 /nodefaultlib /subsystem:windows /timestamp:0 \
    /out:"$work/consumer.exe" "$work/consumer.obj" "$work/formats.obj" "$work/textures.obj" "$work/textures-fs.obj"
clang -std=gnu2x -Wall -Wextra -Werror -O2 tests/texture-host.c -o "$work/host"

"$work/host" "$work/consumer.exe" "$work/trace"
dotnet fsi tests/texture-replay.fsx "$work/trace"
