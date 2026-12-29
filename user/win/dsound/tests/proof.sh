#!/usr/bin/env bash
# proof.sh ABSOLUTE_OUT: build ABSOLUTE_OUT/waveproof.exe from proof.c.
# The name is the one ../../wave/tests/capture.py looks for.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: proof.sh ABSOLUTE_OUT' >&2; exit 2; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.waveproof.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global

# Use Zig's MinGW headers only; neither Zig's compiler nor its CRT is linked.
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include

# Import by the public names alone, never from our own DLL's export list.
import_library() {
    local dll=$1
    shift
    { printf 'LIBRARY %s.dll\nEXPORTS\n' "$dll"; printf '    %s\n' "$@"; } > "$work/$dll.def"
    llvm-dlltool -m i386:x86-64 -D "$dll.dll" -d "$work/$dll.def" -l "$work/$dll.lib"
}
import_library dsound DirectSoundCreate DirectSoundCreate8 DirectSoundEnumerateA DirectSoundEnumerateW
import_library kernel32 ExitProcess Sleep GetTickCount GetLastError CreateEventW WaitForSingleObject \
    CloseHandle
import_library user32 GetDesktopWindow

# -fno-builtin: do not let the optimizer turn loops into CRT calls.
clang --target=x86_64-w64-windows-gnu -std=c17 -O2 -ffreestanding -fno-builtin -fno-stack-protector \
    -fno-unwind-tables -fno-asynchronous-unwind-tables -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
    -Wall -Wextra -Werror -c "$here/proof.c" -o "$work/proof.obj"
lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /base:0x140000000 /entry:ProofMain /out:"$work/waveproof.exe" \
    "$work/proof.obj" "$work/dsound.lib" "$work/kernel32.lib" "$work/user32.lib"
mv "$work/waveproof.exe" "$out/waveproof.exe"
printf '%s\n' "$out/waveproof.exe"
