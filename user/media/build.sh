#!/usr/bin/env bash
# Usage: build.sh /path/to/browser/media output.elf
# Host tools: clang/clang++, ld.lld, binutils, cmake,
# make, perl, pkg-config, curl, tar. No host codec or libc objects are used.
set -euo pipefail
[[ $# == 2 ]] || { echo "usage: $0 BROWSER_MEDIA OUTPUT.elf" >&2; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
media=$(realpath "$1")
cache=$(realpath -m "${RBT_MEDIA_CACHE:-$here/../../.cache/media-guest}")
mkdir -p "$cache/archives"
source "$here/build-deps.sh"
key=$( { clang --version; sha256sum "$here"/build*.sh "$here"/../libc/{build.sh,runtime.c}; } | sha256sum | cut -c1-20)
work=$cache/$key
root=$work/root
# Use the musl data model and Clang's ELF linker driver, not the Linux host
# runtime. PIC keeps all addresses representable above the low 2 GiB.
flags=(--target=x86_64-linux-musl --sysroot="$root" -isystem "$root/include"
       -ffreestanding -fPIC -mno-red-zone -fno-stack-protector -fno-asynchronous-unwind-tables
       -ffunction-sections -fdata-sections -U__linux__ -U__unix__)
exec 9>"$cache/build.lock"
flock 9
if [[ ! -f $work/complete ]]; then
    mkdir -p "$work"
    echo "Building guest C runtime and decoder libraries ($work/build.log)" >&2
    ( cd "$work"; build_deps ) >"$work/build.log" 2>&1
    touch "$work/complete"
fi
flock -u 9

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
cc=(clang "${flags[@]}" -std=c11 -O2 -Wall -Wextra -Werror -I"$media" -c)
"${cc[@]}" "$media/rbt_media.c" -o "$tmp/media.o"
"${cc[@]}" "$here/guest.c" -o "$tmp/guest.o"
ld.lld -static -s --gc-sections --no-relax -z max-page-size=4096 -T "$here/build.ld" \
    -o "$tmp/worker" "$tmp/guest.o" "$tmp/media.o" -L"$root/lib" \
    -lavformat -lavcodec -lswscale -lswresample -lavutil -laom -lz -lc
install -m 0755 "$tmp/worker" "$2"
