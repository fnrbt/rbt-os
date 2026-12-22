#!/usr/bin/env bash
# Build freestanding x86-64 ET_EXEC ring-3 JVM guest (jvm_guest.elf) for rbt-os UmSandbox.
# Reuses ../dotnet-pal/rbt_pal.c and ../dotnet-pal/pal.ld read-only (base syscalls 0x1001..0x100D).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
pal_dir="$here/../dotnet-pal"
out=${1:-/tmp/jvm_guest.elf}

if ! command -v python3 >/dev/null 2>&1 || ! command -v gcc >/dev/null 2>&1 || ! command -v ld >/dev/null 2>&1; then
    echo "error: python3, gcc, and ld are required to build $out" >&2
    exit 1
fi

flags=(
    -std=c11
    -Os
    -fno-jump-tables
    -ffunction-sections
    -fdata-sections
    -Wall
    -Wextra
    -Werror
    -ffreestanding
    -fno-builtin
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

python3 "$here/mk_class.py" "$tmp/fixtures"

gcc "${flags[@]}" -I"$pal_dir" -c "$pal_dir/rbt_pal.c" -o "$tmp/rbt_pal.o"
gcc "${flags[@]}" -I"$here" -c "$here/jvm_class.c" -o "$tmp/jvm_class.o"
gcc "${flags[@]}" -I"$here" -c "$here/jvm_vm.c" -o "$tmp/jvm_vm.o"
gcc "${flags[@]}" -I"$here" -I"$pal_dir" -I"$tmp/fixtures" -c "$here/jvm_guest.c" -o "$tmp/jvm_guest.o"

ld -static --gc-sections -z max-page-size=4096 -T "$pal_dir/pal.ld" \
    -o "$tmp/jvm_guest.elf" \
    "$tmp/jvm_guest.o" "$tmp/jvm_vm.o" "$tmp/jvm_class.o" "$tmp/rbt_pal.o"

install -m 0755 "$tmp/jvm_guest.elf" "$out"
echo "Built freestanding ring-3 JVM guest: $out"
