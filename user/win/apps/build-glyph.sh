#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 && $1 == /* && $2 == /* ]] || {
    echo 'usage: build-glyph.sh ABSOLUTE_REACTOS_CACHE ABSOLUTE_WORKDIR' >&2
    exit 2
}
here=$(cd -- "$(dirname -- "$0")" && pwd)
src=$1/src
out=$2
ntgdi=win32ss/gdi/ntgdi

# Pin the complete sources, including the line numbers used below.
(cd "$src" && sha256sum --check --quiet) <<EOF_HASH
5f150aec4ce4943e715d76fac6171eae53f097dbd2ca51552e398cf948fc0eb3  $ntgdi/font.h
ae6d09101f92e51f56ba32388198257a73a914b4bea5fe33e67c42e8efe4c7ce  $ntgdi/freetype.c
EOF_HASH

mkdir -p "$out"
work=$(mktemp -d "$out/.app-glyph.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global

extract() {
    local file=$1 first=$2 last=$3
    printf '#line %s "%s"\n' "$first" "$file"
    sed -n "${first},${last}p" "$src/$file"
}
{
    extract "$ntgdi/font.h" 26 64          # FONT_ASPECT, FONT_CACHE_HASHED, FONT_CACHE_ENTRY
    extract "$ntgdi/freetype.c" 201 201    # identityMat
    extract "$ntgdi/freetype.c" 237 240    # cache globals
    extract "$ntgdi/freetype.c" 461 493    # RemoveCachedEntry, RemoveCacheEntries
    extract "$ntgdi/freetype.c" 3765 3880  # hash, lookup, bitmap render / cache insertion
    extract "$ntgdi/freetype.c" 4928 4965  # IntGetRealGlyph
} > "$work/ros-glyph-win32k.inc"

sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector \
    -fno-unwind-tables -fno-asynchronous-unwind-tables -O2 -ffunction-sections -fdata-sections \
    -fms-extensions -fwrapv -fno-strict-aliasing -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -D__REACTOS__ -isystem "$src/sdk/lib/3rdparty/freetype/include" \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -I"$work" \
    -Wall -Wextra -Werror -Wno-pragma-pack -c "$here/ros-glyph.c" -o "$work/app-glyph.obj"
mv -- "$work/app-glyph.obj" "$out/"
