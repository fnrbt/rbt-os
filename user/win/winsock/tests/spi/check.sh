#!/usr/bin/env bash
# Build the guest consumers, test their peer echo.py, and run an SPI consumer natively against the provider's own
# objects over loopback TCP. Only KERNEL32 and RbtTcpCall's system call are replaced.
# Everything is written below /tmp/rbt-spi-test.
set -euo pipefail
[[ $# == 0 ]] || { echo 'usage: check.sh' >&2; exit 2; }
# shellcheck disable=SC1091
source /tmp/rbt-d3d-tools/env
cd "$(dirname "$0")"
root=/tmp/rbt-spi-test
mkdir -p "$root"
bash guest.sh "$root"
python3 -s -B echo_test.py

if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: Winsock SPI test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
work=$(mktemp -d "$root/work.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
wincc=(clang --target=x86_64-w64-windows-gnu -std=c23 -O2 -ffreestanding -fno-builtin -fno-stack-protector
       -fno-unwind-tables -fno-asynchronous-unwind-tables -Wall -Wextra -Werror -Wno-inconsistent-dllimport
       -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601
       -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any")

for name in consumer kernel32; do
    "${wincc[@]}" -c "$name.c" -o "$work/$name.obj"
done
clang -std=gnu2x -O2 -pthread -Wall -Wextra -Werror host.c -o "$work/host"

if [[ ! -f ../../build.sh ]]; then
    echo 'Winsock SPI test NOT RUN: the provider has no build.sh yet' >&2
    exit 1
fi
bash ../../build.sh "$work/provider"
exports=$(llvm-readobj --coff-exports "$work/provider/rbttcp.dll" | sed -n 's/^ *Name: //p')
[[ $exports == WSPStartup ]] || { echo "rbttcp.dll: unexpected exports: $exports" >&2; exit 1; }

# Like dinput8/build.sh, the provider's leaves the objects of the DLL in OUT/obj. Take all
# but the one that defines RbtTcpCall, which consumer.c replaces.
objects=() calls=()
for object in "$work"/provider/obj/*.obj; do
    [[ -f $object ]] || { echo 'Winsock SPI test NOT RUN: build.sh left no OUT/obj/*.obj' >&2; exit 1; }
    symbols=$(llvm-nm --defined-only --format=just-symbols "$object")
    if grep -qx RbtTcpCall <<< "$symbols"; then calls+=("$object"); else objects+=("$object"); fi
done
[[ ${#calls[@]} == 1 && ${#objects[@]} != 0 ]] || {
    echo "expected RbtTcpCall in one object of its own, found it in ${#calls[@]}" >&2
    exit 1
}
# 4217 and noref: see dinput8/tests/check.sh.
lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0 /ignore:4217 /opt:noref \
    /entry:TestMain /base:0x8000000000 /out:"$work/consumer.exe" \
    "$work/consumer.obj" "$work/kernel32.obj" "${objects[@]}"

status=0
timeout -s KILL 60 "$work/host" "$work/consumer.exe" || status=$?
case $status in
    0|1|2) ;; # host already explained these.
    *) echo "Winsock SPI test: exited with status $status (137 is the timeout, 139 a memory fault)" >&2 ;;
esac
exit "$status"
