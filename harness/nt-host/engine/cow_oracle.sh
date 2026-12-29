#!/usr/bin/env bash
# Build the CowFs file oracle:
#   REACTOS_MODULE_CACHE=CACHE cow_oracle.sh ABSOLUTE_OUT
# Leaves coworacle.exe in ABSOLUTE_OUT. Run the same file in the engine and on
# genuine Windows with NTFS, then compare the COWDIFF lines. cow_oracle.c describes
# them. In the engine it takes no arguments, and W:\CowOracle must not exist yet.
# On Windows, use only --local, never W:. On a machine that you are authorized to
# use, put coworacle.exe and cow_reference.ps1 in a new private temporary directory
# and run this there. It runs coworacle.exe --local and writes reference.txt:
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File cow_reference.ps1 -AttestGenuineWindows
# Needs the pinned x86_64-w64-mingw32-gcc on PATH. The cache is only read.
set -euo pipefail
if [[ $# != 1 || $1 != /* ]]; then
    echo 'usage: REACTOS_MODULE_CACHE=CACHE cow_oracle.sh ABSOLUTE_OUT' >&2
    exit 2
fi
if [[ -z ${REACTOS_MODULE_CACHE:-} ]]; then
    echo 'cow_oracle.sh: REACTOS_MODULE_CACHE must name the pinned module cache' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$REACTOS_MODULE_CACHE")
lib=$cache/tools/usr/x86_64-w64-mingw32/lib
mkdir -p "$1"
out=$(realpath "$1")
stage=$(mktemp -d "$out/.coworacle-XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

die() {
    echo "cow_oracle.sh: $1" >&2
    exit 1
}

# Each key is one literal, used once, so a repeated literal is a repeated key.
repeated=$(grep -oE '"[a-z0-9]+\.[a-z0-9_.]+"' "$here/cow_oracle.c" | grep -vE '\.(bin|dll)"$' | sort | uniq -d)
[[ -z $repeated ]] || die "repeated keys: $repeated"

# No CRT, so loops must not become memset or memcpy calls. The image keeps the
# default base, so the guest has to relocate it.
x86_64-w64-mingw32-gcc -std=gnu11 -ffreestanding -fno-stack-protector -fno-tree-loop-distribute-patterns \
    -O2 -Wall -Wextra -Werror -c "$here/cow_oracle.c" -o "$stage/coworacle.o"
x86_64-w64-mingw32-gcc -nostdlib -s -Wl,--entry,CowOracleEntry -Wl,--subsystem,windows:5.2 \
    -Wl,--dynamicbase,--enable-reloc-section,--nxcompat,--disable-auto-import,--no-insert-timestamp \
    -o "$stage/coworacle.exe" "$stage/coworacle.o" "$lib/libntdll.a" "$lib/libkernel32.a"

headers=$stage/headers
x86_64-w64-mingw32-objdump -p "$stage/coworacle.exe" > "$headers"
# At least the key and function of each of the 12 categories.
fixups=$(grep -c 'DIR64' "$headers" || true)
if ((fixups < 24)) || grep -q 'relocations stripped' "$headers"; then
    die "$fixups DIR64 relocations, need at least 24 in a relocatable image"
fi
grep -q 'DYNAMIC_BASE' "$headers" || die 'not marked relocatable'
grep -Eq '^Subsystem[[:space:]].*\(Windows GUI\)' "$headers" || die 'not a Windows GUI image'
dlls=$(awk '/DLL Name:/ { print tolower($3) }' "$headers" | sort | tr '\n' ' ')
[[ $dlls == 'kernel32.dll ntdll.dll ' ]] || die "unexpected imports: $dlls"
for symbol in CreateFileW ReadFile WriteFile GetStdHandle GetLastError SetLastError GetModuleHandleW \
              GetProcAddress ExitProcess NtCreateFile NtReadFile NtWriteFile NtClose NtQueryInformationFile \
              NtSetInformationFile NtQueryVolumeInformationFile NtWaitForSingleObject DbgPrint; do
    grep -Eq "[[:space:]]$symbol\$" "$headers" || die "does not import $symbol"
done
# These must be found at run time, or an engine without one could not load it.
for symbol in NtCreateEvent NtCreateSection NtMapViewOfSection NtUnmapViewOfSection NtFlushVirtualMemory \
              NtFlushBuffersFile NtLockFile NtUnlockFile NtNotifyChangeDirectoryFile NtCancelIoFile \
              NtFsControlFile; do
    if grep -Eq "[[:space:]]$symbol\$" "$headers"; then die "imports $symbol statically"; fi
done
mv "$stage/coworacle.exe" "$out/"
