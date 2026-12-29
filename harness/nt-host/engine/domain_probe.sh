#!/usr/bin/env bash
# Build the two programs of the launch isolation proof:
#   bash harness/nt-host/engine/domain_probe.sh ABSOLUTE_OUT
# Leaves ABSOLUTE_OUT/A/{domaina.exe,manifest.json} and
# ABSOLUTE_OUT/B/{domainb.exe,manifest.json}, two packages as app.py describes
# them. domain_probe.c says how the launcher must run them. Needs the pinned
# x86_64-w64-mingw32-gcc on PATH. REACTOS_MODULE_CACHE overrides the pinned
# module cache. The cache is only read.
set -euo pipefail
if [[ $# != 1 || $1 != /* ]]; then
    echo 'usage: [REACTOS_MODULE_CACHE=CACHE] bash harness/nt-host/engine/domain_probe.sh ABSOLUTE_OUT' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
transport=$(realpath "$here/../../../user/win/resources/transport.S")
cache=$(realpath "${REACTOS_MODULE_CACHE:-$here/../../../.cache/ntapps.MzM2qSqN}")
lib=$cache/tools/usr/x86_64-w64-mingw32/lib
mkdir -p "$1"
out=$(realpath "$1")
stage=$(mktemp -d "$out/.domain-XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

# build LETTER DOMAIN_B: compile, link and check one package in the stage.
build() {
    local letter=$1 name=domain${1,,} package=$stage/$1
    local exe=$package/$name.exe headers=$stage/$name.headers import dlls
    mkdir "$package"

    x86_64-w64-mingw32-gcc -std=gnu11 -ffreestanding -fno-stack-protector -O2 -Wall -Wextra -Werror \
        -DDOMAIN_B="$2" -c "$here/domain_probe.c" -o "$stage/$name.o"
    x86_64-w64-mingw32-gcc -c "$transport" -o "$stage/$name-transport.o"
    # No CRT. The image keeps the default base, so the guest has to relocate it.
    x86_64-w64-mingw32-gcc -nostdlib -s -Wl,--entry,DomainProofEntry -Wl,--subsystem,windows:5.2 \
        -Wl,--dynamicbase,--enable-reloc-section,--nxcompat,--disable-auto-import,--no-insert-timestamp \
        -o "$exe" "$stage/$name.o" "$stage/$name-transport.o" "$lib/libntdll.a" "$lib/libkernel32.a"

    x86_64-w64-mingw32-objdump -p "$exe" > "$headers"
    # The guest checks the relocated stage table itself.
    if ! grep -q 'DIR64' "$headers" || grep -q 'relocations stripped' "$headers"; then
        echo "domain_probe.sh: $name.exe: no DIR64 relocations, or relocations stripped" >&2
        exit 1
    fi
    if ! grep -q 'DYNAMIC_BASE' "$headers"; then
        echo "domain_probe.sh: $name.exe: not marked relocatable" >&2
        exit 1
    fi
    for import in DbgPrint NtOpenDirectoryObject Nt{Create,Open}{Event,Mutant,Semaphore} \
            {Create,Open}{Event,Mutex,Semaphore}W CreateThread GetStdHandle WaitForSingleObject ExitProcess; do
        if ! grep -Eq "[[:space:]]$import\$" "$headers"; then
            echo "domain_probe.sh: $name.exe: does not import $import" >&2
            exit 1
        fi
    done
    dlls=$(awk '/DLL Name:/ { print tolower($3) }' "$headers" | sort | tr '\n' ' ')
    if [[ $dlls != 'kernel32.dll ntdll.dll ' ]]; then
        echo "domain_probe.sh: $name.exe: unexpected imports: $dlls" >&2
        exit 1
    fi

    printf '{"id": "org.rbt.%s", "label": "Domain %s", "exe": "%s.exe"}\n' "$name" "$letter" "$name" \
        > "$package/manifest.json"
}

build A 0
build B 1
for letter in A B; do
    mkdir -p "$out/$letter"
    mv "$stage/$letter/domain${letter,,}.exe" "$stage/$letter/manifest.json" "$out/$letter/"
done
