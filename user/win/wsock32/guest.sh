#!/usr/bin/env bash
# guest.sh ABSOLUTE_OUT: build ABSOLUTE_OUT/wsockguest.exe and wsockdeny.exe from guest.c.
# Neither is run. Needs clang, lld-link, llvm-dlltool, llvm-readobj, zig and python3 on PATH.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: guest.sh ABSOLUTE_OUT' >&2; exit 2; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.wsockguest.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global

# Use Zig's MinGW headers only; neither Zig's compiler nor its CRT is linked.
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include

import_library() {
    local dll=$1
    shift
    { printf 'LIBRARY %s.dll\nEXPORTS\n' "$dll"; printf '    %s\n' "$@"; } > "$work/$dll.def"
    llvm-dlltool -m i386:x86-64 -D "$dll.dll" -d "$work/$dll.def" -l "$work/$dll.lib"
}
# NONAME imports by ordinal alone. These are the ordinals of the Winsock 1.1 ABI. #10 and #12
# are ioctlsocket and inet_ntoa in ws2_32.dll, so they only work with a real wsock32.dll.
import_library wsock32 'closesocket @3 NONAME' 'connect @4 NONAME' 'htons @9 NONAME' 'inet_addr @10 NONAME' \
    'ioctlsocket @12 NONAME' 'socket @23 NONAME' 'WSAGetLastError @111 NONAME' 'WSAStartup @115 NONAME' \
    WSACleanup WSAIsBlocking WSAUnhookBlockingHook __WSAFDIsSet getpeername recv select send
import_library kernel32 ExitProcess GetTickCount

# imports EXE: one line per import, as DLL!NAME or DLL!#ORDINAL.
imports() {
    llvm-readobj --coff-imports "$1" | awk '
        $1 == "Name:" { dll = $2 }
        $1 == "Symbol:" && NF == 3 { print dll "!" $2 }
        $1 == "Symbol:" && NF == 2 { gsub(/[()]/, "", $2); print dll "!#" $2 }' | LC_ALL=C sort
}

# build NAME WSOCK_DENY IMPORT...: the imports must be exactly these.
build() {
    local name=$1 deny=$2 actual expected
    shift 2
    # -fno-builtin: do not let the optimizer turn loops into CRT calls.
    clang --target=x86_64-w64-windows-gnu -std=c17 -O2 -ffreestanding -fno-builtin -fno-stack-protector \
        -fno-unwind-tables -fno-asynchronous-unwind-tables -D_WIN32_WINNT=0x0400 -DWINVER=0x0400 \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
        -Wall -Wextra -Werror "-DWSOCK_DENY=$deny" -c "$here/guest.c" -o "$work/$name.obj"
    lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
        /base:0x140000000 /entry:GuestMain /out:"$work/$name.exe" \
        "$work/$name.obj" "$work/wsock32.lib" "$work/kernel32.lib"
    actual=$(imports "$work/$name.exe")
    expected=$(printf '%s\n' "$@" | LC_ALL=C sort)
    if [[ $actual != "$expected" ]]; then
        echo "$name.exe: unexpected imports:" >&2
        diff <(echo "$expected") <(echo "$actual") >&2 || true
        exit 1
    fi
}
common=('kernel32.dll!ExitProcess' 'wsock32.dll!#3' 'wsock32.dll!#4' 'wsock32.dll!#9' 'wsock32.dll!#10'
    'wsock32.dll!#23' 'wsock32.dll!#111' 'wsock32.dll!#115' 'wsock32.dll!WSACleanup' 'wsock32.dll!WSAIsBlocking'
    'wsock32.dll!WSAUnhookBlockingHook' 'wsock32.dll!send')
build wsockguest 0 "${common[@]}" 'kernel32.dll!GetTickCount' 'wsock32.dll!#12' 'wsock32.dll!__WSAFDIsSet' \
    'wsock32.dll!getpeername' 'wsock32.dll!recv' 'wsock32.dll!select'
build wsockdeny 1 "${common[@]}"
for name in wsockguest wsockdeny; do
    mv "$work/$name.exe" "$out/$name.exe"
    printf '%s\n' "$out/$name.exe"
done
