#!/usr/bin/env bash
# Build unchanged pinned CMLIB for the private desktop page binding.
set -euo pipefail
[[ ( $# == 2 || ( $# == 3 && $3 == --test ) ) && $1 == /* && $2 == /* ]] || {
    echo 'usage: build-hive.sh ABSOLUTE_REACTOS_CACHE ABSOLUTE_WORKDIR [--test]' >&2
    exit 2
}
here=$(cd -- "$(dirname -- "$0")" && pwd)
hive=$here/../../nt/hive
src=$1/src
out=$2
mkdir -p "$out"
work=$(mktemp -d "$out/.app-hive.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work

upstream=$src/sdk/lib/cmlib
include=$src/sdk/include/host
mkdir "$work/crt"
for header in assert ctype stdio stdlib string wchar; do
    ln -s "$hive/win/host.h" "$work/crt/$header.h"
done

cc=(clang --target=x86_64-pc-windows-msvc -std=gnu11 -DCMLIB_HOST -DPAGE_SIZE=4096
    -fshort-wchar -ffreestanding -fno-stack-protector -fno-unwind-tables
    -fno-asynchronous-unwind-tables -ffunction-sections -fdata-sections -O2
    -Wno-multichar -Wno-pragma-pack -include "$hive/win/host.h"
    -I"$work/crt" -I"$include" -I"$upstream")
sources=()
while read -r hash path; do
    case $path in
        upstream/*) file=$upstream/${path#upstream/} ;;
        include/*) file=$include/${path#include/} ;;
        *) exit 1 ;;
    esac
    printf '%s  %s\n' "$hash" "$file" | sha256sum --check --status || {
        echo "ReactOS checksum mismatch: $file" >&2
        exit 1
    }
    if [[ $file == *.c ]]; then sources+=("$file"); fi
done < "$hive/sources.sha256"
objects=()
for file in "${sources[@]}" "$hive/service.c" "$here/app-hive.c"; do
    object=$work/${file##*/}.obj
    "${cc[@]}" -c "$file" -o "$object"
    objects+=("$object")
done
llvm-ar rcs "$work/app-hive.lib" "${objects[@]}"
if [[ $# == 3 ]]; then
    export ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
    sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
    wincc=(clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector
        -fno-unwind-tables -fno-asynchronous-unwind-tables -O2 -ffunction-sections -fdata-sections
        -fms-extensions -fwrapv -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -Wall -Wextra -Werror)
    for unit in storage storage-test memory; do
        "${wincc[@]}" -c "$here/$unit.c" -o "$work/$unit.obj"
    done
    llvm-dlltool -m i386:x86-64 -D kernel32.dll -d "$1/out/dll/win32/kernel32/libkernel32_implib.def" \
        -l "$work/kernel32.lib"
    lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0 \
        /entry:StorageTest /base:0x8000000000 /out:"$work/storage-test.exe" \
        "$work"/{storage,storage-test,memory}.obj "$work/app-hive.lib" "$1/ntdll.lib" "$work/kernel32.lib"
    PYTHONPATH="$1/pefile.whl:$hive/../modules" python3 -s -B "$here/storage-test.py" "$1" "$work"
fi
mv "$work/app-hive.lib" "$out/"
