#!/usr/bin/env bash
# Build the native Render/1 probe as a freestanding ring-3 guest.
set -euo pipefail
if [[ $# != 1 || $1 != /* ]]; then
    echo "usage: $0 /absolute/output.elf" >&2
    exit 2
fi
cd "$(dirname "$0")"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

# Same conventions as ../libc/build_guest.sh. The probe never allocates, so the
# runtime's static heap is kept at its minimum.
flags=(-std=c11 -O2 -Wall -Wextra -Werror -pedantic -ffreestanding -fno-builtin
       -fno-pic -fno-pie -mcmodel=large -mno-red-zone -fno-stack-protector
       -fno-asynchronous-unwind-tables -U__linux__ -U__unix__ -D_FORTIFY_SOURCE=0
       -DRBT_FREESTANDING_HEAP_SIZE=4096U)
objects=()
for src in native_probe.c ../dotnet-pal/rbt_pal.c ../libc/rbt_{crt0,freestanding}.c; do
    object="$tmp/$(basename "$src" .c).o"
    gcc "${flags[@]}" -c "$src" -o "$object"
    objects+=("$object")
done

ld -static -z max-page-size=4096 -z noexecstack -T ../../tools/rbt-posix-sdk/rbt-posix.ld \
   -o "$tmp/probe.elf" "${objects[@]}"
mkdir -p "$(dirname "$1")"
install -m 0755 "$tmp/probe.elf" "$1"
