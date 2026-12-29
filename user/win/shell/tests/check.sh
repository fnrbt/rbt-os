#!/usr/bin/env bash
# Run an SDK consumer natively against the objects of build.sh, linked with transport.S here in place
# of the real one. rbtshell.dll itself is only inspected: its system call means something else to
# Linux, so it must never run here. A synthetic KERNEL32 and broker replace the rest of the system,
# so this proves neither the desktop's loader, the system call nor a broker. ActivationTests.fsx and
# HomeActivationTests.fsx test the provider.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: check.sh ABSOLUTE_BUILD_OUTPUT' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: ShellExecute consumer test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
built=$1
for name in rbtshell.dll rbtshell.lib obj/rbtshell.obj obj/rbtshell-fs.obj; do
    [[ -f $built/$name ]] || { echo "missing $built/$name: run build.sh first" >&2; exit 2; }
done
work=$(mktemp -d "$built/.check.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"

python3 -I vectors.py targets.txt > "$work/vectors.inc"
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
# compile SOURCE NAME: without a CRT, Clang must not turn loops into memset calls.
compile() {
    clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -fms-extensions -std=c23 \
        -Wall -Wextra -Werror -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 -I "$work" \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c "$1" -o "$work/$2.obj"
}
compile endpoint.c endpoint
compile consumer.c consumer
clang --target=x86_64-w64-windows-gnu -c transport.S -o "$work/transport.obj"
clang --target=x86_64-w64-windows-gnu -c abi.S -o "$work/abi.obj"
clang -O2 -Wall -Wextra -Werror ../../d3d11/tests/run.c -o "$work/run"

link=(lld-link /machine:x64 /subsystem:windows /nodefaultlib /nxcompat /timestamp:0)
"${link[@]}" /dll /noentry /base:0x8020000000 /out:"$work/kernel32.dll" /implib:"$work/kernel32.lib" \
    /export:SetLastError /export:GetLastError /export:EndpointState /export:EndpointCall "$work/endpoint.obj"
"${link[@]}" /dll /entry:DllMain /def:../rbtshell.def /out:"$work/rbtshell.dll" /implib:"$work/unused.lib" \
    "$built/obj/rbtshell.obj" "$built/obj/rbtshell-fs.obj" "$work/transport.obj" "$work/kernel32.lib"

# inspect DLL IMPORTS SYSCALLS: its whole import and export lists, and its number of system calls.
inspect() {
    local imports exports syscalls
    imports=$(llvm-readobj --coff-imports "$1" | sed -n 's/^ *\(Name\|Symbol\): //p' | sed 's/ (.*//' | xargs)
    exports=$(llvm-readobj --coff-exports "$1" | sed -n 's/^ *Name: //p' | sort | xargs)
    syscalls=$(llvm-objdump -d --no-show-raw-insn "$1" | awk '/[[:space:]](syscall|sysenter|int)([[:space:]]|$)/ { ++n } END { print n + 0 }')
    [[ $imports == "$2" && $exports == 'ShellExecuteExW ShellExecuteW' && $syscalls == "$3" ]] || {
        echo "$1: imports: $imports; exports: $exports; system calls: $syscalls" >&2
        exit 1
    }
}
inspect "$built/rbtshell.dll" 'kernel32.dll SetLastError' 1
# Nothing below may run unless this one has no system call.
inspect "$work/rbtshell.dll" 'kernel32.dll EndpointCall SetLastError' 0
echo 'rbtshell.dll: inspected, not run'

guard=$(sed -n 's/^#define GUARD_PAGE \(0x[0-9a-f]*\)ull$/\1/p' endpoint.h)
"${link[@]}" /fixed /entry:TestMain /base:0x8000000000 /out:"$work/consumer.exe" \
    "$work/consumer.obj" "$work/abi.obj" "$built/rbtshell.lib" "$work/kernel32.lib"
python3 -I bind.py "$work/consumer.image" "$guard" "$work/consumer.exe" \
    "rbtshell.dll=$work/rbtshell.dll" "kernel32.dll=$work/kernel32.dll"
status=0
timeout -s KILL 60 "$work/run" "$work/consumer.image" consumer.c || status=$?
case $status in
    0) ;;
    1|2) exit 1 ;; # run already explained these.
    *) echo "consumer.c: exited with status $status (159 is a system call, 139 a memory fault)" >&2; exit 1 ;;
esac
