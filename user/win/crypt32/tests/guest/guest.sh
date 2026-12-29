#!/usr/bin/env bash
# guest.sh ABSOLUTE_OUT: build ABSOLUTE_OUT/trustguest.exe and trustdeny.exe from guest.c, with the
# certificates in ABSOLUTE_OUT/fixtures. If there are none, ../dll/fixtures.sh issues them.
# The launch of trustguest.exe must grant fixtures/a/root.der (DER) and no other root. Neither
# program is run. OUT/obj keeps their objects, for ../dll/check.sh.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: guest.sh ABSOLUTE_OUT' >&2; exit 2; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
out=$1
mkdir -p "$out/obj"
[[ -d $out/fixtures ]] || bash "$here/../dll/fixtures.sh" "$out/fixtures"
work=$(mktemp -d "$out/.trustguest.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include

llvm-dlltool -m i386:x86-64 -D crypt32.dll -d "$here/../../crypt32.def" -l "$work/crypt32.lib"
printf 'LIBRARY kernel32.dll\nEXPORTS\n    ExitProcess\n    GetLastError\n' > "$work/kernel32.def"
llvm-dlltool -m i386:x86-64 -D kernel32.dll -d "$work/kernel32.def" -l "$work/kernel32.lib"

# build NAME TRUST_DENY
build() {
    local name=$1 imports
    clang --target=x86_64-w64-windows-gnu -std=c23 -O2 -ffreestanding -fno-builtin -fno-stack-protector \
        -fno-unwind-tables -fno-asynchronous-unwind-tables -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" --embed-dir="$out/fixtures" \
        -Wall -Wextra -Werror -Wno-unused-const-variable "-DTRUST_DENY=$2" -c "$here/guest.c" -o "$work/$name.obj"
    lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
        /base:0x140000000 /entry:GuestMain /out:"$work/$name.exe" \
        "$work/$name.obj" "$work/crypt32.lib" "$work/kernel32.lib"
    imports=$(llvm-readobj --coff-imports "$work/$name.exe" | sed -n 's/^ *Name: //p' | sort | xargs)
    [[ $imports == 'crypt32.dll kernel32.dll' ]] || { echo "$name.exe: unexpected imports: $imports" >&2; exit 1; }
}
build trustguest 0
build trustdeny 1
for name in trustguest trustdeny; do
    mv "$work/$name.obj" "$out/obj/"
    mv "$work/$name.exe" "$out/$name.exe"
    printf '%s\n' "$out/$name.exe"
done
