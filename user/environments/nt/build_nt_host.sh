#!/usr/bin/env bash
# Build freestanding Ring-3 DirectInProcess Win64 PE32+ host (`rbt_nt_host.elf`).
# Usage: bash user/environments/nt/build_nt_host.sh [OUT_ELF]
set -euo pipefail
export TMPDIR="${TMPDIR:-/srv/rbt/dev/tmp}"
mkdir -p "$TMPDIR"

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
ROOT=$(cd -- "$HERE/../../.." && pwd -P)
OUT="${1:-$TMPDIR/rbt_nt_host.elf}"

flags=(
    -std=c11 -O2 -Wall -Wextra -Wno-unused-parameter
    -ffreestanding -fno-pic -fno-pie -mcmodel=large -mno-red-zone
    -fno-stack-protector -fno-asynchronous-unwind-tables
    -U__linux__ -U__unix__
)

work=$(mktemp -d "$TMPDIR/nt-host.XXXXXX")
trap 'rm -rf -- "$work"' EXIT

gcc "${flags[@]}" -c "$ROOT/user/dotnet-pal/rbt_pal.c" -o "$work/rbt_pal.o"
gcc "${flags[@]}" -c "$ROOT/user/dotnet-pal/sys_native_rbt.c" -o "$work/sys_native_rbt.o"
gcc "${flags[@]}" -c "$ROOT/user/avalonia/rbt_avalonia_shim.c" -o "$work/rbt_avalonia_shim.o"
gcc "${flags[@]}" -c "$HERE/rbt_nt_host.c" -o "$work/rbt_nt_host.o"
ld -static -z max-page-size=4096 -T "$ROOT/user/dotnet-pal/pal.ld" \
    -o "$work/rbt_nt_host.elf" \
    "$work/rbt_nt_host.o" "$work/rbt_avalonia_shim.o" "$work/sys_native_rbt.o" "$work/rbt_pal.o"
install -m 0755 "$work/rbt_nt_host.elf" "$OUT"
ls -lh "$OUT"
