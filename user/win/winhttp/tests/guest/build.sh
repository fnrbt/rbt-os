#!/usr/bin/env bash
# build.sh ABSOLUTE_OUT [tls]: build ABSOLUTE_OUT/probe.exe from probe.c.
# With tls, probe.exe is the https variant. It is not run.
# Needs clang, lld-link, llvm-dlltool, llvm-readobj and zig on PATH.
set -euo pipefail
[[ ($# == 1 || ($# == 2 && $2 == tls)) && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_OUT [tls]' >&2; exit 2; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
out=$1
variant=()
[[ $# == 1 ]] || variant=(-DPROBE_TLS)
mkdir -p "$out"
work=$(mktemp -d "$out/.probe.XXXXXXXX")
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
import_library ntdll DbgPrint
import_library kernel32 ExitProcess GetLastError
import_library winhttp WinHttpOpen WinHttpConnect WinHttpOpenRequest WinHttpSendRequest \
    WinHttpReceiveResponse WinHttpQueryHeaders WinHttpReadData WinHttpCloseHandle

# -fno-builtin: do not let the optimizer turn loops into CRT calls.
clang --target=x86_64-w64-windows-gnu -std=c17 -O2 -ffreestanding -fno-builtin -fno-stack-protector \
    -fno-unwind-tables -fno-asynchronous-unwind-tables -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
    -Wall -Wextra -Werror "${variant[@]}" -c "$here/probe.c" -o "$work/probe.obj"
lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /base:0x140000000 /entry:ProbeMain /out:"$work/probe.exe" \
    "$work/probe.obj" "$work/ntdll.lib" "$work/kernel32.lib" "$work/winhttp.lib"
imports=$(llvm-readobj --coff-imports "$work/probe.exe" | sed -n 's/^ *Name: //p' | sort | xargs)
[[ $imports == 'kernel32.dll ntdll.dll winhttp.dll' ]] || { echo "probe.exe: unexpected imports: $imports" >&2; exit 1; }
mv "$work/probe.exe" "$out/probe.exe"
printf '%s\n' "$out/probe.exe"
