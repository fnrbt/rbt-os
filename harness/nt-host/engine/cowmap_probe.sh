#!/usr/bin/env bash
# Build the desktop split's CowFs mapping and DLL proof:
#   REACTOS_MODULE_CACHE=CACHE cowmap_probe.sh ABSOLUTE_OUT [bootscan]
# Leaves only cowmap.exe in ABSOLUTE_OUT. Run it in the guest with one argument:
# deny, or allow if the launcher grants execute on W:. cowmap_probe.c says what
# each one proves. Its DLL and EXE are embedded as bytes and never left as files here,
# so a package cannot pick them up. Uses the cache's pinned MinGW. The cache, such as
# .cache/ntapps.MzM2qSqN, is only read.
#
# With bootscan it also makes three data files in ABSOLUTE_OUT/bootscan, for the
# program's third mode. Grant exactly the first two when packaging it, with the
# settings printed at the end. The third must stay on the host. Then run the package
# with scripts/test_nt_cowmap.sh bootscan.
set -euo pipefail
if [[ $# != [12] || $1 != /* || ${2-bootscan} != bootscan ]]; then
    echo 'usage: REACTOS_MODULE_CACHE=CACHE cowmap_probe.sh ABSOLUTE_OUT [bootscan]' >&2
    exit 2
fi
if [[ -z ${REACTOS_MODULE_CACHE:-} ]]; then
    echo 'cowmap_probe.sh: REACTOS_MODULE_CACHE must name the pinned module cache' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$REACTOS_MODULE_CACHE")
tools=$cache/tools/usr/bin
lib=$cache/tools/usr/x86_64-w64-mingw32/lib

die() {
    echo "cowmap_probe.sh: $1" >&2
    exit 1
}

for tool in gcc objdump; do
    [[ -x $tools/x86_64-w64-mingw32-$tool ]] || die "no pinned x86_64-w64-mingw32-$tool in $tools"
done
export PATH="$tools:$PATH"
mkdir -p "$1"
out=$(realpath "$1")
rm -f -- "$out/cowmap.exe"
stage=$(mktemp -d "$out/.cowmap-XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

# No CRT, so loops must not become memset or memcpy calls. All images keep the
# default base, so the guest has to relocate them. The DLL and the program share
# the key that its export mixes in.
compile=(x86_64-w64-mingw32-gcc -std=gnu11 -ffreestanding -fno-stack-protector -fno-tree-loop-distribute-patterns
    -O2 -Wall -Wextra -Werror -DCOWMAP_KEY=0x9d3c51e7a842f06bULL)
link=(x86_64-w64-mingw32-gcc -nostdlib -s -Wl,--subsystem,windows:5.2
    -Wl,--dynamicbase,--enable-reloc-section,--nxcompat,--disable-auto-import,--no-insert-timestamp)

# check_image FILE FIXUPS: a relocatable image with at least that many fixups.
check_image() {
    local headers=$1.headers fixups
    x86_64-w64-mingw32-objdump -p "$1" > "$headers"
    fixups=$(grep -c 'DIR64' "$headers" || true)
    if ((fixups < $2)) || grep -q 'relocations stripped' "$headers"; then
        die "${1##*/}: $fixups DIR64 relocations, need at least $2 in a relocatable image"
    fi
    grep -q 'DYNAMIC_BASE' "$headers" || die "${1##*/}: not marked relocatable"
}

"${compile[@]}" -c "$here/cowmap_dll.c" -o "$stage/dll.o"
"${link[@]}" -shared -Wl,--entry,DllMain -o "$stage/cowmap.dll" "$stage/dll.o"
check_image "$stage/cowmap.dll" 1
if grep -q 'DLL Name:' "$stage/cowmap.dll.headers"; then die 'cowmap.dll must not import anything'; fi
grep -Eq '[[:space:]]CowMapExport$' "$stage/cowmap.dll.headers" || die 'cowmap.dll does not export CowMapExport'
od -An -v -tx1 "$stage/cowmap.dll" | sed 's/[0-9a-f][0-9a-f]/0x&,/g' > "$stage/cowmap_dll.inc"

# An EXE with code, constants, a relocated pointer and private data. It is only ever
# mapped as an image, so its entry point must never run.
cat > "$stage/exe.c" <<'C'
typedef unsigned long long U64;
static const U64 key = COWMAP_KEY;
static const U64 *volatile relocated = &key;
static volatile U64 zeroed[600];
void FixtureEntry(void)
{
    zeroed[599] = *relocated;
    __builtin_trap();
}
C
"${compile[@]}" -c "$stage/exe.c" -o "$stage/exe.o"
"${link[@]}" -Wl,--entry,FixtureEntry -o "$stage/fixture.exe" "$stage/exe.o"
check_image "$stage/fixture.exe" 1
if grep -q 'DLL Name:' "$stage/fixture.exe.headers"; then die 'fixture.exe must not import anything'; fi
if grep -Eq '^[[:space:]]+DLL$' "$stage/fixture.exe.headers"; then die 'fixture.exe must not be a DLL'; fi
od -An -v -tx1 "$stage/fixture.exe" | sed 's/[0-9a-f][0-9a-f]/0x&,/g' > "$stage/cowmap_exe.inc"

"${compile[@]}" -I "$stage" -c "$here/cowmap_probe.c" -o "$stage/cowmap.o"
"${link[@]}" -Wl,--entry,CowMapEntry -o "$stage/cowmap.exe" "$stage/cowmap.o" "$lib/libntdll.a" "$lib/libkernel32.a"
# At least the two probes' five pointers each.
check_image "$stage/cowmap.exe" 10
headers=$stage/cowmap.exe.headers
grep -Eq '^Subsystem[[:space:]].*\(Windows GUI\)' "$headers" || die 'not a Windows GUI image'
dlls=$(awk '/DLL Name:/ { print tolower($3) }' "$headers" | sort | tr '\n' ' ')
[[ $dlls == 'kernel32.dll ntdll.dll ' ]] || die "unexpected imports: $dlls"
for symbol in CreateFileW ReadFile WriteFile CloseHandle FlushFileBuffers GetFileSizeEx CreateFileMappingW \
              MapViewOfFile FlushViewOfFile UnmapViewOfFile VirtualProtect VirtualQuery LoadLibraryW \
              GetProcAddress GetModuleFileNameW FreeLibrary NtCreateSection NtSetInformationFile DbgPrint \
              DuplicateHandle NtCreateFile NtMapViewOfSection FindFirstFileW FindNextFileW FindClose \
              NtQueryDirectoryFile; do
    grep -Eq "[[:space:]]$symbol\$" "$headers" || die "does not import $symbol"
done
if [[ $# == 2 ]]; then
    # The names, sizes and contents that cowmap_probe.c expects. test_nt_cowmap.sh
    # refuses a package that holds the third file's text.
    data=$out/bootscan
    mkdir -p "$data"
    head -c 5000 /dev/zero | tr '\0' A > "$data/BootScan-Alpha.dat"
    head -c 123 /dev/zero | tr '\0' B > "$data/BootScan-Beta.dat"
    echo 'cowmap bootscan: this file was never granted' > "$data/BootScan-Hidden.dat"
fi
mv "$stage/cowmap.exe" "$out/"
if [[ $# == 2 ]]; then
    printf '%s=%q\n' RBT_NT_APP "$out/cowmap.exe" RBT_NT_ARGS bootscan \
        RBT_NT_DATA "$data/BootScan-Alpha.dat:$data/BootScan-Beta.dat"
fi
