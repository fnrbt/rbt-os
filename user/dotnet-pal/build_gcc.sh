#!/usr/bin/env bash
# Build freestanding x86-64 ET_EXEC capability PAL guest with GCC + GNU ld.
# Produces RX PT_LOAD at 0x8000010000 and RW PT_LOAD at 0x8000020000.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:-/tmp/test_pal_guest.elf}

if ! command -v gcc >/dev/null 2>&1 || ! command -v ld >/dev/null 2>&1; then
    echo "error: gcc and ld are required to link $out" >&2
    exit 1
fi

flags=(
    -std=c11
    -O2
    -Wall
    -Wextra
    -Werror
    -ffreestanding
    -fno-pic
    -fno-pie
    -mcmodel=large
    -mno-red-zone
    -fno-stack-protector
    -fno-asynchronous-unwind-tables
    -U__linux__
    -U__unix__
)

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

gcc "${flags[@]}" -c "$here/rbt_pal.c" -o "$tmp/rbt_pal.o"
gcc "${flags[@]}" -c "$here/sys_native_rbt.c" -o "$tmp/sys_native_rbt.o"
gcc "${flags[@]}" -c "$here/test_pal_guest.c" -o "$tmp/test_pal_guest.o"
ld -static -z max-page-size=4096 -T "$here/pal.ld" \
    -o "$tmp/test_pal_guest.elf" "$tmp/test_pal_guest.o" "$tmp/sys_native_rbt.o" "$tmp/rbt_pal.o"
install -m 0755 "$tmp/test_pal_guest.elf" "$out"
