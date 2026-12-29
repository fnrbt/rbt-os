#!/bin/bash
# Build the two ring-3 programs and embed them in the kernel's blob module.
set -eu

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$SCRIPT_DIR"

# Match umUserWindowBase. The worker ELF is an intermediate; only its
# embedded copy is needed by the OS.
USER_VA=0x8000000000
work=$(mktemp -d "$SCRIPT_DIR/.build-hello.XXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR="$work"

for name in hello worker; do
    clang \
        -ffreestanding -nostdlib -fno-pic -fno-stack-protector \
        -mcmodel=large -mno-red-zone -static -O2 -Wall -Wextra -Werror \
        -Wl,--build-id=none,-Ttext-segment="$USER_VA",-z,separate-code,-e,_start,-s \
        -o "$work/$name.elf" "$name.c"
done

python3 emit-blob.py "$work/hello.elf" "$work/worker.elf" > "$work/user_blobs.fs"
mv "$work/hello.elf" hello.elf
mv "$work/user_blobs.fs" ../harness/probes/user_blobs.fs
