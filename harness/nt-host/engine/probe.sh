#!/usr/bin/env bash
# Build the split executive's native client: probe.sh CACHE WORK
# Leaves WORK/autochk.exe for pack.py. The cache is only read.
set -euo pipefail
if [[ $# != 2 ]]; then
    echo 'usage: probe.sh CACHE WORK' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$1")
mkdir -p "$2"
work=$(realpath "$2")
stage=$(mktemp -d "$work/.probe-XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

# Service numbers are positions in this table, as in the stock NTDLL stubs.
# pack.py separately checks the table against the mapped NTDLL's veneers.
table=$cache/src/ntoskrnl/include/sysfuncs.h
echo "7a45c179cac766baaa98f6ca0f76abe07632a1ce2e8d747ca5d6b35e7e4fa5cb  $table" | sha256sum -c --quiet
awk '/^[[:space:]]*SVC_\(/ {
         sub(/^[^(]*\(/, ""); sub(/,.*/, "")
         printf "#define SERVICE_%s %du\n", $0, n++
     }' "$table" > "$stage/probe_services.h"

cat > "$stage/ntdll.def" <<'EOF'
LIBRARY ntdll.dll
EXPORTS
    NtClose
    NtCreateEvent
    NtOpenProcess
    NtQuerySystemTime
    NtSetEvent
    NtTerminateProcess
    NtWaitForSingleObject
EOF
llvm-dlltool -m i386:x86-64 -D ntdll.dll -d "$stage/ntdll.def" -l "$stage/ntdll.lib"

cc=(clang --target=x86_64-pc-windows-msvc)
"${cc[@]}" -std=c11 -ffreestanding -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables \
    -O2 -Wall -Wextra -Werror -I "$stage" -c "$here/probe.c" -o "$stage/probe.obj"
"${cc[@]}" -c "$here/probe_syscall.S" -o "$stage/syscall.obj"
# Fixed at AUTOCHK_BASE. The executive checks that the initial stack has
# exactly the reserve and commit sizes given here.
lld-link /machine:x64 /subsystem:native,5.2 /nodefaultlib /fixed /nxcompat /timestamp:0 \
    /base:0x8001800000 /entry:ProbeStart /stack:0x100000,0x1000 /out:"$stage/autochk.exe" \
    "$stage/probe.obj" "$stage/syscall.obj" "$stage/ntdll.lib"
mv "$stage/autochk.exe" "$work/autochk.exe"
