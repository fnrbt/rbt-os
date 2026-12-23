#!/usr/bin/env bash
# Build freestanding x86-64 capability PAL prototype for rbt-os ring-3 user processes.
# Matches user/media/build.sh flags (no host libc, no Linux ABI, PIC above 2 GiB).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:-"$here/test_pal_guest.elf"}

if ! command -v clang >/dev/null 2>&1 || ! command -v ld.lld >/dev/null 2>&1; then
    echo "error: clang and ld.lld are required to link $out" >&2
    exit 1
fi

flags=(
    --target=x86_64-linux-musl
    -ffreestanding
    -fPIC
    -mno-red-zone
    -fno-stack-protector
    -fno-asynchronous-unwind-tables
    -ffunction-sections
    -fdata-sections
    -U__linux__
    -U__unix__
    -std=c11
    -O2
    -Wall
    -Wextra
    -Werror
)

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

clang "${flags[@]}" -c "$here/rbt_pal.c" -o "$tmp/rbt_pal.o"
clang "${flags[@]}" -c "$here/sys_native_rbt.c" -o "$tmp/sys_native_rbt.o"
clang "${flags[@]}" -c "$here/test_pal_guest.c" -o "$tmp/test_pal_guest.o"
ld.lld -static -s --gc-sections --no-relax -z max-page-size=4096 \
    -e _start -o "$tmp/test_pal_guest.elf" "$tmp/test_pal_guest.o" "$tmp/sys_native_rbt.o" "$tmp/rbt_pal.o"
install -m 0755 "$tmp/test_pal_guest.elf" "$out"
