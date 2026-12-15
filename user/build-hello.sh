#!/bin/bash
# Compile hello.c into an ELF for ring-3 execution, then dump the bytes into
# an F# array literal for the kernel to embed.
set -e

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$SCRIPT_DIR"

# User VA the OS maps ring-3 code at (matches umUserVaBase in os/usermode.fs).
USER_VA=0x8000000000

clang \
    -ffreestanding -nostdlib -fno-pic -fno-stack-protector \
    -mcmodel=large -mno-red-zone \
    -static \
    -Wl,--build-id=none -Wl,--image-base=$USER_VA -Wl,-e_start \
    -O2 \
    -o hello.elf hello.c

# Strip section headers / symbols / debug to keep the embedded blob small.
strip --strip-all hello.elf 2>/dev/null || true

# Generate os/user_blobs.fs with the ELF bytes as an int[] literal.
python3 emit-blob.py hello.elf > "$SCRIPT_DIR/../os/user_blobs.fs"

ls -l hello.elf
echo "Wrote os/user_blobs.fs"
