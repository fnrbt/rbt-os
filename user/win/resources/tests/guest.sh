#!/usr/bin/env bash
# guest.sh ABSOLUTE_OUT: build two programs in ABSOLUTE_OUT with the real ../transport.S. They are
# not run. Both expect a split desktop boot: resourcesdeny.exe (denied.c) without launch resources,
# crosspage.exe (crosspage.c) with print and trust.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: guest.sh ABSOLUTE_OUT' >&2; exit 2; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.resourcesguest.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global

# Use Zig's MinGW headers only; neither Zig's compiler nor its CRT is linked.
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include

printf 'LIBRARY kernel32.dll\nEXPORTS\n    ExitProcess\n' > "$work/kernel32.def"
llvm-dlltool -m i386:x86-64 -D kernel32.dll -d "$work/kernel32.def" -l "$work/kernel32.lib"
clang --target=x86_64-w64-windows-gnu -c "$here/../transport.S" -o "$work/transport.obj"

# build SOURCE PROGRAM
build() {
    # -fno-builtin: do not let the optimizer turn loops into CRT calls.
    clang --target=x86_64-w64-windows-gnu -std=c17 -O2 -ffreestanding -fno-builtin -fno-stack-protector \
        -fno-unwind-tables -fno-asynchronous-unwind-tables -fms-extensions \
        -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
        -Wall -Wextra -Werror -c "$here/$1.c" -o "$work/$1.obj"
    lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
        /base:0x140000000 /entry:GuestMain /out:"$work/$2.exe" \
        "$work/$1.obj" "$work/transport.obj" "$work/kernel32.lib"

    # The complete import list, by DLL and symbol.
    local imports
    imports=$(llvm-readobj --coff-imports "$work/$2.exe" |
        sed -nE 's/^ *(Name|Symbol): ([^ ]+).*/\2/p' | sort | xargs)
    [[ $imports == 'ExitProcess kernel32.dll' ]] || { echo "$2.exe: unexpected imports: $imports" >&2; exit 1; }
}

build denied resourcesdeny
build crosspage crosspage

for program in resourcesdeny crosspage; do
    mv "$work/$program.exe" "$out/$program.exe"
    printf '%s\n' "$out/$program.exe"
done
