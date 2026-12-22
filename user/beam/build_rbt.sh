#!/usr/bin/env bash
# Build freestanding x86-64 ET_EXEC ring-3 BEAM guest ELF (beam_guest.elf)
# linking read-only against ../dotnet-pal/rbt_pal.c and ../dotnet-pal/pal.ld.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:-$here/beam_guest.elf}

for tool in python3 gcc ld; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        echo "error: $tool is required to build $out" >&2
        exit 1
    fi
done

flags=(
    -std=c11
    -Os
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
    -DBEAM_FREESTANDING
)

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

python3 "$here/mk_beam.py" --emit-header "$tmp/beam_fixtures.h"

gcc "${flags[@]}" -c "$here/../dotnet-pal/rbt_pal.c" -o "$tmp/rbt_pal.o"
gcc "${flags[@]}" -c "$here/beam_iff.c" -o "$tmp/beam_iff.o"
gcc "${flags[@]}" -c "$here/beam_vm.c" -o "$tmp/beam_vm.o"
gcc "${flags[@]}" -I"$tmp" -c "$here/beam_guest.c" -o "$tmp/beam_guest.o"

ld -static -z max-page-size=4096 -T "$here/../dotnet-pal/pal.ld" \
    -o "$tmp/beam_guest.elf" \
    "$tmp/beam_guest.o" \
    "$tmp/beam_iff.o" \
    "$tmp/beam_vm.o" \
    "$tmp/rbt_pal.o"

install -m 0755 "$tmp/beam_guest.elf" "$out"
echo "built $out"
