#!/usr/bin/env bash
# guest.sh ABSOLUTE_OUT: build ABSOLUTE_OUT/tcpguest.exe and tcpdeny.exe from guest.c.
# Neither is run.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: guest.sh ABSOLUTE_OUT' >&2; exit 2; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.tcpguest.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global

# Use Zig's MinGW headers only; neither Zig's compiler nor its CRT is linked.
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include

# Import by the public names alone.
import_library() {
    local dll=$1
    shift
    { printf 'LIBRARY %s.dll\nEXPORTS\n' "$dll"; printf '    %s\n' "$@"; } > "$work/$dll.def"
    llvm-dlltool -m i386:x86-64 -D "$dll.dll" -d "$work/$dll.def" -l "$work/$dll.lib"
}
import_library ws2_32 WSAStartup WSACleanup WSAGetLastError socket connect send recv select closesocket htons htonl
import_library kernel32 ExitProcess GetTickCount

# build NAME TCP_DENY
build() {
    local name=$1 imports
    # -fno-builtin: do not let the optimizer turn loops into CRT calls.
    clang --target=x86_64-w64-windows-gnu -std=c17 -O2 -ffreestanding -fno-builtin -fno-stack-protector \
        -fno-unwind-tables -fno-asynchronous-unwind-tables -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
        -Wall -Wextra -Werror "-DTCP_DENY=$2" -c "$here/guest.c" -o "$work/$name.obj"
    lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
        /base:0x140000000 /entry:GuestMain /out:"$work/$name.exe" \
        "$work/$name.obj" "$work/ws2_32.lib" "$work/kernel32.lib"
    imports=$(llvm-readobj --coff-imports "$work/$name.exe" | sed -n 's/^ *Name: //p' | sort | xargs)
    [[ $imports == 'kernel32.dll ws2_32.dll' ]] || { echo "$name.exe: unexpected imports: $imports" >&2; exit 1; }
}
build tcpguest 0
build tcpdeny 1
for name in tcpguest tcpdeny; do
    mv "$work/$name.exe" "$out/$name.exe"
    printf '%s\n' "$out/$name.exe"
done
