#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 && $1 == /* && $2 == /* ]] || {
    echo 'usage: build-ft.sh ABSOLUTE_REACTOS_CACHE ABSOLUTE_WORKDIR' >&2
    exit 2
}
cache=$1
work=$2
mkdir -p "$work"
scratch=$(mktemp -d "$work/.ft.XXXXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
export TMPDIR=$scratch ZIG_LOCAL_CACHE_DIR=$scratch/zig-local ZIG_GLOBAL_CACHE_DIR=$scratch/zig-global

here=$(cd -- "$(dirname -- "$0")" && pwd)
ft=$cache/src/sdk/lib/3rdparty/freetype
sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
cc=(clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector
    -fno-unwind-tables -fno-asynchronous-unwind-tables -O2 -ffunction-sections
    -fdata-sections -fms-extensions -fwrapv -fno-strict-aliasing
    -D__REACTOS__ -D_CRTIMP= -D_CRT_SECURE_NO_WARNINGS -D_CRT_NONSTDC_NO_WARNINGS
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any")

# Build the original rasterizers, TrueType engine and default-module initializer.
# The private configuration replaces OS support, not font handling.
units=(src/base/{ftbase,ftbitmap,ftglyph,ftinit,ftsynth}.c builds/windows/ftdebug.c
       src/autofit/autofit.c src/psnames/psnames.c src/raster/raster.c
       src/sfnt/sfnt.c src/smooth/smooth.c src/truetype/truetype.c)
objects=()
for unit in "${units[@]}"; do
    obj=$scratch/$(basename "${unit%.c}").obj
    "${cc[@]}" -DFT2_BUILD_LIBRARY '-DFT_CONFIG_MODULES_H="ft-modules.h"' \
        -I "$here" -isystem "$ft/include" -include "$here/ft-private.h" \
        -c "$ft/$unit" -o "$obj"
    objects+=("$obj")
done
"${cc[@]}" -DFT2_BUILD_LIBRARY -isystem "$ft/include" -Wall -Wextra -Werror \
    -c "$here/ft-runtime.c" -o "$scratch/runtime.obj"
"${cc[@]}" -Dqsort=AppFtSort -c "$cache/src/sdk/lib/crt/stdlib/qsort.c" -o "$scratch/qsort.obj"

# These vcruntime leaves save and restore the full Win64 register state.
# Do not bring in longjmp.c, which can call RtlUnwind for an SEH frame.
# FreeType embeds jump buffers, so use XMM moves that allow unaligned storage.
for unit in _setjmp __longjmp_noframe; do
    obj=$scratch/$unit.obj
    clang --target=x86_64-w64-windows-gnu -x assembler-with-cpp \
        -I "$cache/src/sdk/include/asm" -I "$cache/out/sdk/include/asm" \
        -D_setjmp=AppFtSetJump -D_setjmpex=AppFtSetJumpEx \
        -D__intrinsic_setjmp=AppFtIntrinsicSetJump -D__intrinsic_setjmpex=AppFtIntrinsicSetJumpEx \
        -D__longjmp_noframe=AppFtLongJump -Dmovdqa=movdqu \
        -c "$cache/src/sdk/lib/vcruntime/amd64/$unit.s" -o "$obj"
    objects+=("$obj")
done
llvm-ar rcsD "$scratch/app-ft.lib" "${objects[@]}" "$scratch/runtime.obj" "$scratch/qsort.obj"
mv -- "$scratch/app-ft.lib" "$work/app-ft.lib"
