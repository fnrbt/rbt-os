#!/usr/bin/env bash
# proof.sh ABSOLUTE_OUT: build ABSOLUTE_OUT/xaudioproof.exe from proof.c.
# In the guest it needs xaudio2_7.dll and winmm.dll in System32 and the class registered by the guest
# itself (RBT_NT_XAUDIO2_7=1). Otherwise it exits with status 0x20154: CREATE, REGDB_E_CLASSNOTREG.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: proof.sh ABSOLUTE_OUT' >&2; exit 2; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.xaudioproof.XXXXXXXX")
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
# These lists are complete. xaudio2_7.dll is not in them, as COM finds it, nor is anything that could
# load or register it instead: no registry, LoadLibrary or GetProcAddress.
import_library kernel32 CloseHandle CreateEventW ExitProcess GetLastError GetTickCount SetEvent Sleep \
    WaitForSingleObject
import_library ole32 CoCreateInstance CoInitializeEx CoUninitialize

# -fno-builtin: do not let the optimizer turn loops into CRT calls.
clang --target=x86_64-w64-windows-gnu -std=c17 -O2 -ffreestanding -fno-builtin -fno-stack-protector \
    -fno-unwind-tables -fno-asynchronous-unwind-tables -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
    -Wall -Wextra -Werror -c "$here/proof.c" -o "$work/proof.obj"
lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /base:0x140000000 /entry:ProofMain /out:"$work/xaudioproof.exe" \
    "$work/proof.obj" "$work/kernel32.lib" "$work/ole32.lib"
mv "$work/xaudioproof.exe" "$out/xaudioproof.exe"
printf '%s\n' "$out/xaudioproof.exe"
