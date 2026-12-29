#!/usr/bin/env bash
# guest.sh ABSOLUTE_OUT: build ABSOLUTE_OUT/shellguest.exe and shelldeny.exe from guest/guest.c.
# Neither is run.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: guest.sh ABSOLUTE_OUT' >&2; exit 2; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
out=$1
mkdir -p "$out"
work=$(mktemp -d /var/tmp/shellguest.XXXXXXXX)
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
import_library rbtshell ShellExecuteW ShellExecuteExW
# The stock library offers both ShellExecute functions too, as the real one does.
import_library shell32 CommandLineToArgvW ShellExecuteW ShellExecuteExW
import_library kernel32 ExitProcess GetLastError LocalFree

# link OUTPUT OBJECT LIBRARY...: the first library to define a symbol supplies it.
link() {
    local output=$1
    shift
    lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
        /base:0x140000000 /entry:GuestMain /out:"$output" "$@"
}

# expect_imports PE EXPECTED: compare every import, as sorted DLL!Symbol words.
expect_imports() {
    local imports
    imports=$(llvm-readobj --coff-imports "$1" |
        awk '$1 == "Name:" { dll = $2 } $1 == "Symbol:" { print dll "!" $2 }' | LC_ALL=C sort | xargs)
    [[ $imports == "$2" ]] || { printf '%s: unexpected imports: %s\n' "${1##*/}" "$imports" >&2; exit 1; }
}
kernel='kernel32.dll!ExitProcess kernel32.dll!GetLastError kernel32.dll!LocalFree'

# build NAME SHELL_DENY
build() {
    local name=$1
    # -fno-builtin: do not let the optimizer turn loops into CRT calls.
    clang --target=x86_64-w64-windows-gnu -std=c17 -O2 -ffreestanding -fno-builtin -fno-stack-protector \
        -fno-unwind-tables -fno-asynchronous-unwind-tables -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
        -Wall -Wextra -Werror "-DSHELL_DENY=$2" -c "$here/guest/guest.c" -o "$work/$name.obj"
    link "$work/$name.exe" "$work/$name.obj" "$work"/{rbtshell,shell32,kernel32}.lib
    expect_imports "$work/$name.exe" "$kernel rbtshell.dll!ShellExecuteExW rbtshell.dll!ShellExecuteW \
shell32.dll!CommandLineToArgvW"
}
build shellguest 0
build shelldeny 1

# Control: with the stock library first, the same object takes everything from shell32.dll.
# So the split above comes from the link order, not from a name missing in shell32.lib.
link "$work/control.exe" "$work/shellguest.obj" "$work"/{shell32,rbtshell,kernel32}.lib
expect_imports "$work/control.exe" "$kernel shell32.dll!CommandLineToArgvW shell32.dll!ShellExecuteExW \
shell32.dll!ShellExecuteW"

for name in shellguest shelldeny; do
    mv "$work/$name.exe" "$out/$name.exe"
    printf '%s\n' "$out/$name.exe"
done
