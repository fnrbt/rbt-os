#!/bin/sh
set -eu
[ "$#" = 1 ] || { echo 'usage: build.sh OUT.elf' >&2; exit 2; }
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
mkdir -p -- "$(dirname -- "$1")"
# Match umUserWindowBase and the freestanding layout in user/build-hello.sh.
"${CC:-cc}" -ffreestanding -nostdlib -fno-pic -fno-stack-protector \
    -mcmodel=large -mno-red-zone -mstackrealign -static -O2 -Wall -Wextra -Werror \
    -Wl,--build-id=none,-Ttext-segment=0x8000000000,-z,separate-code,-e,_start,-s \
    -o "$1" "$here/client.c"
