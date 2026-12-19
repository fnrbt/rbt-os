#!/usr/bin/env bash
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_EXE' >&2; exit 2; }

sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
zig cc -target x86_64-windows-gnu -nostdlib -ffreestanding -fno-stack-protector \
    -Wall -Wextra -Werror -Os \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
    -Wl,--entry,DistanceMain,--subsystem,windows,--image-base,0x140000000,--dynamicbase \
    "$(dirname -- "$0")/distance.c" -luser32 -lkernel32 -lgdi32 -o "$1"
