#!/usr/bin/env bash
# Build freestanding x86-64 ET_EXEC ring-3 POSIX libc guest (posix_guest.elf).
# Matches user/dotnet-pal/build_gcc.sh conventions with strict W^X PT_LOAD layout.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo_root=$(cd "$here/../.." && pwd)
out=${1:-/tmp/posix_guest.elf}

if ! command -v gcc >/dev/null 2>&1 || ! command -v ld >/dev/null 2>&1; then
    echo "error: gcc and ld are required to link $out" >&2
    exit 1
fi

ldscript="$repo_root/tools/rbt-posix-sdk/rbt-posix.ld"
if [ ! -f "$ldscript" ]; then
    echo "error: linker script not found: $ldscript" >&2
    exit 1
fi

flags=(
    -std=c11
    -O2
    -Wall
    -Wextra
    -Werror
    -pedantic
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
    -D_FORTIFY_SOURCE=0
)

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

objs=()
compile() {
    local src=$1
    local name=$2
    gcc "${flags[@]}" -c "$src" -o "$tmp/$name.o"
    objs+=("$tmp/$name.o")
}

compile "$here/../dotnet-pal/rbt_pal.c" rbt_pal
compile "$here/rbt_crt0.c" rbt_crt0
compile "$here/rbt_freestanding.c" rbt_freestanding
compile "$here/rbt_posix.c" rbt_posix
compile "$here/rbt_posix_pal_adapter.c" rbt_posix_pal_adapter
compile "$here/rbt_dl.c" rbt_dl
compile "$here/rbt_dl_pal.c" rbt_dl_pal
compile "$here/rbt_posix_sig.c" rbt_posix_sig
compile "$here/posix_guest.c" posix_guest

ld -static -z max-page-size=4096 -T "$ldscript" \
    -o "$tmp/posix_guest.elf" "${objs[@]}"
install -m 0755 "$tmp/posix_guest.elf" "$out"
