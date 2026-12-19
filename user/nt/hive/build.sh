#!/usr/bin/env bash
# CMLIB_HOST is the upstream host-tools port. Use it for both consumers;
# keep the C sources, their headers and their licensing notices intact.
set -euo pipefail
[[ $# == 2 && $1 == /* && ( $2 == host || $2 == win64 ) ]] || exit 2
here=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$1"
work=$(mktemp -d "$1/.cmlib.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work
cc=("${CC:-cc}")
flags=(-std=gnu11 -DCMLIB_HOST -DPAGE_SIZE=4096 -fshort-wchar -Wno-multichar -ffunction-sections -fdata-sections -O2 -I"$work/include" -I"$work/upstream")
if [[ $2 == win64 ]]; then
    cc=(clang --target=x86_64-pc-windows-msvc)
    flags+=(-ffreestanding -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables -include "$here/win/host.h" -I"$work/crt")
    mkdir "$work/crt"
    for h in assert ctype stdio stdlib string wchar; do
        ln -s "$here/win/host.h" "$work/crt/$h.h"
    done
fi
while read -r hash path; do
    case $path in
        upstream/CMakeLists.txt) continue ;;
        upstream/*) remote=sdk/lib/cmlib/${path#upstream/} ;;
        include/*) remote=sdk/include/host/${path#include/} ;;
        *) exit 1 ;;
    esac
    bash "$here/../reactos-source.sh" "$remote" "$hash" "$work/$path"
done < "$here/sources.sha256"
for file in "$work"/upstream/*.c "$here/service.c"; do
    "${cc[@]}" "${flags[@]}" -c "$file" -o "$work/$(basename "$file" .c).o"
done
if [[ $2 == host ]]; then
    "$here/../rtl/build.sh" "$work" host
    "${cc[@]}" "${flags[@]}" "$here/test.c" "$here/posix.c" "$work/"*.o -Wl,--gc-sections -o "$1/hive-test"
else
    "${cc[@]}" "${flags[@]}" -c "$here/win/binding.c" -o "$work/binding.o"
    "$here/build.sh" "$work" host
    "$work/hive-test" "$work/hive" >&2
    [[ $(stat -c %s "$work/hive") == 8192 ]]
    # Match the Win64 compiler's alignment for vector loads of the byte array.
    (cd "$work" && printf '.section .rdata,"dr"\n.p2align 4\n.globl HiveImage\nHiveImage:\n.incbin "hive"\n' |
        "${cc[@]}" -x assembler -c - -o fixture.o)
    llvm-ar rcs "$work/hive.lib" "$work/"*.o
    mv "$work/hive.lib" "$1/"
fi
