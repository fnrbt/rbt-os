#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 && $1 == /* && $2 == /* ]] || {
    echo 'usage: crt.sh ABSOLUTE_REACTOS_CACHE ABSOLUTE_OUT' >&2
    exit 2
}
cache=$1
out=$2
mkdir -p "$out"
scratch=$(mktemp -d "$out/.calc-crt.XXXXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
export TMPDIR=$scratch

# libcntpr supplies the wide formatter and scanner with floating point, the
# AMD64 math functions, and the string functions (except allocating _strdup).
# Take _strdup verbatim from ReactOS MSVCRT; its allocator is supplied by the
# consuming projection's process heap implementation.
{
    printf '%s\n' '#include <stddef.h>' '#define CDECL __cdecl' \
        'void *malloc(size_t);' 'size_t strlen(const char *);' \
        'char *strcpy(char *, const char *);'
    sed -n '/^char\* CDECL _strdup(/,/^}/p' "$cache/src/dll/win32/msvcrt/string.c"
} > "$scratch/strdup.c"
cc=(clang --target=x86_64-pc-windows-msvc -ffreestanding -fno-stack-protector -O2)
"${cc[@]}" -c "$scratch/strdup.c" -o "$scratch/strdup.obj"

# The pin's AMD64 fmod assembly uses a misassembled x87 status mask; it rejects
# finite remainders such as fmod(-5.5, 2). Use the pin's portable implementation.
sdk=$cache/src/sdk
"${cc[@]}" -D_CRTBLD -Wno-ignored-pragma-intrinsic \
    -isystem "$sdk/include/crt" -isystem "$sdk/include/vcruntime" \
    -isystem "$sdk/include/psdk" -isystem "$cache/out/sdk/include/psdk" \
    -c "$sdk/lib/crt/math/fmod.c" -o "$scratch/fmod.obj"

# The stock archive is thin. Bundle its original members into a regular COFF
# archive so the final link has no dependency on temporary object paths.
ar=$cache/tools/usr/bin/x86_64-w64-mingw32-ar
members=$("$ar" t "$cache/out/sdk/lib/crt/liblibcntpr.a")
objects=()
while IFS= read -r object; do
    if [[ $object != */fmod.asm.s.obj ]]; then objects+=("$object"); fi
done <<< "$members"
"$ar" rcsD "$scratch/crt.lib" "${objects[@]}" "$scratch/strdup.obj" "$scratch/fmod.obj"
mv -- "$scratch/crt.lib" "$out/crt.lib"
