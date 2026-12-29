#!/usr/bin/env bash
# Build the desktop split's CowFs proof:
#   REACTOS_MODULE_CACHE=CACHE cowfs_probe.sh ABSOLUTE_OUT
# Leaves cowproof.exe in ABSOLUTE_OUT. Run it in the guest with one argument:
# seed, verify or disposable. cowfs_probe.c says what each one proves. Needs the
# pinned x86_64-w64-mingw32-gcc on PATH. The cache is only read.
set -euo pipefail
if [[ $# != 1 || $1 != /* ]]; then
    echo 'usage: REACTOS_MODULE_CACHE=CACHE cowfs_probe.sh ABSOLUTE_OUT' >&2
    exit 2
fi
if [[ -z ${REACTOS_MODULE_CACHE:-} ]]; then
    echo 'cowfs_probe.sh: REACTOS_MODULE_CACHE must name the pinned module cache' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$REACTOS_MODULE_CACHE")
lib=$cache/tools/usr/x86_64-w64-mingw32/lib
mkdir -p "$1"
out=$(realpath "$1")
stage=$(mktemp -d "$out/.cowfs-XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

die() {
    echo "cowfs_probe.sh: $1" >&2
    exit 1
}

# No CRT, so loops must not become memset or memcpy calls. The image keeps the
# default base, so the guest has to relocate it.
x86_64-w64-mingw32-gcc -std=gnu11 -ffreestanding -fno-stack-protector -fno-tree-loop-distribute-patterns \
    -O2 -Wall -Wextra -Werror -c "$here/cowfs_probe.c" -o "$stage/cowproof.o"
x86_64-w64-mingw32-gcc -nostdlib -s -Wl,--entry,CowProofEntry -Wl,--subsystem,windows:5.2 \
    -Wl,--dynamicbase,--enable-reloc-section,--nxcompat,--disable-auto-import,--no-insert-timestamp \
    -o "$stage/cowproof.exe" "$stage/cowproof.o" "$lib/libntdll.a" "$lib/libkernel32.a"

headers=$stage/headers
x86_64-w64-mingw32-objdump -p "$stage/cowproof.exe" > "$headers"
# At least the two probes' mode, label and five name pointers each.
fixups=$(grep -c 'DIR64' "$headers" || true)
if ((fixups < 14)) || grep -q 'relocations stripped' "$headers"; then
    die "$fixups DIR64 relocations, need at least 14 in a relocatable image"
fi
grep -q 'DYNAMIC_BASE' "$headers" || die 'not marked relocatable'
grep -Eq '^Subsystem[[:space:]].*\(Windows GUI\)' "$headers" || die 'not a Windows GUI image'
dlls=$(awk '/DLL Name:/ { print tolower($3) }' "$headers" | sort | tr '\n' ' ')
[[ $dlls == 'kernel32.dll ntdll.dll ' ]] || die "unexpected imports: $dlls"
for symbol in CreateFileW ReadFile WriteFile CloseHandle FlushFileBuffers GetCommandLineW ExitProcess \
              NtCreateFile NtReadFile NtWriteFile NtClose NtQueryInformationFile NtSetInformationFile \
              NtQueryVolumeInformationFile NtQueryEaFile NtSetEaFile DbgPrint; do
    grep -Eq "[[:space:]]$symbol\$" "$headers" || die "does not import $symbol"
done
mv "$stage/cowproof.exe" "$out/"
