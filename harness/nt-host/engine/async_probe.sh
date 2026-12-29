#!/usr/bin/env bash
# Build the desktop split's service, preemption and cancellation proofs:
#   REACTOS_MODULE_CACHE=CACHE async_probe.sh ABSOLUTE_OUT
# Leaves asyncproof and asynccancel in ABSOLUTE_OUT, each as an .exe and its .json
# package manifest. Run each in its own instance, with --desktop and
#   RBT_NT_SPLIT=1 RBT_NT_PACKAGE=ABSOLUTE_OUT/NAME.json
# asyncproof does not need RBT_NT_ASYNC: it must pass with the flag and without.
# asynccancel is for RBT_NT_ASYNC=1 only.
# A package's desktop exits with its program, so the host worker retires and
# prints its [SUPERVISION] park/wake stats; RBT_NT_APP would leave it running.
# async_probe.c says what the log must show; the executive has to end
# asynccancel.exe. Needs the pinned x86_64-w64-mingw32-gcc on PATH. The cache is
# only read.
set -euo pipefail
if [[ $# != 1 || $1 != /* ]]; then
    echo 'usage: REACTOS_MODULE_CACHE=CACHE async_probe.sh ABSOLUTE_OUT' >&2
    exit 2
fi
if [[ -z ${REACTOS_MODULE_CACHE:-} ]]; then
    echo 'async_probe.sh: REACTOS_MODULE_CACHE must name the pinned module cache' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$REACTOS_MODULE_CACHE")
lib=$cache/tools/usr/x86_64-w64-mingw32/lib
mkdir -p "$1"
out=$(realpath "$1")
stage=$(mktemp -d "$out/.async-XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

# Service numbers are positions in this table, as in probe.sh. pack.py checks
# the table against the mapped NTDLL's veneers.
table=$cache/src/ntoskrnl/include/sysfuncs.h
echo "7a45c179cac766baaa98f6ca0f76abe07632a1ce2e8d747ca5d6b35e7e4fa5cb  $table" | sha256sum -c --quiet
awk '/^[[:space:]]*SVC_\(/ {
         if ($0 ~ /\(QuerySystemTime,/) { printf "#define SERVICE_QUERY_SYSTEM_TIME %d\n", n; ++found }
         ++n
     }
     END { exit found != 1 }' "$table" > "$stage/async_services.h"

die() {
    echo "async_probe.sh: $1" >&2
    exit 1
}

# build NAME [CFLAG...]: compile, link and check $stage/NAME.exe, and write its
# manifest, $stage/NAME.json.
build() {
    local name=$1 headers=$stage/$1.headers fixups symbol dlls
    local symbols=(NtQuerySystemTime DbgPrint ExitProcess Sleep)
    if [[ $name == asyncproof ]]; then symbols+=(CreateThread WaitForSingleObject CloseHandle); fi
    shift
    x86_64-w64-mingw32-gcc -std=gnu11 -ffreestanding -fno-stack-protector -O2 -Wall -Wextra -Werror "$@" \
        -I "$stage" -c "$here/async_probe.c" -o "$stage/$name.o"
    # No CRT. The image keeps the default base, so the guest has to relocate it.
    x86_64-w64-mingw32-gcc -nostdlib -s -Wl,--entry,AsyncProofEntry -Wl,--subsystem,windows:5.2 \
        -Wl,--dynamicbase,--enable-reloc-section,--nxcompat,--disable-auto-import,--no-insert-timestamp \
        -o "$stage/$name.exe" "$stage/$name.o" "$lib/libntdll.a" "$lib/libkernel32.a"

    x86_64-w64-mingw32-objdump -p "$stage/$name.exe" > "$headers"
    # Each stage table has at least four pointers; the linker may add its own. The
    # guest checks the relocated table itself.
    fixups=$(grep -c 'DIR64' "$headers" || true)
    if ((fixups < 4)) || grep -q 'relocations stripped' "$headers"; then
        die "$name.exe: $fixups DIR64 relocations, need at least 4 in a relocatable image"
    fi
    grep -q 'DYNAMIC_BASE' "$headers" || die "$name.exe: not marked relocatable"
    for symbol in "${symbols[@]}"; do
        grep -Eq "[[:space:]]$symbol\$" "$headers" || die "$name.exe: does not import $symbol"
    done
    dlls=$(awk '/DLL Name:/ { print tolower($3) }' "$headers" | sort | tr '\n' ' ')
    [[ $dlls == 'kernel32.dll ntdll.dll ' ]] || die "$name.exe: unexpected imports: $dlls"

    # app.py describes the manifest; exe is relative to its directory.
    printf '{"id": "org.rbt.%s", "label": "%s", "exe": "%s.exe"}\n' "$name" "$name" "$name" > "$stage/$name.json"
}

build asyncproof
build asynccancel -DASYNC_CANCEL
mv "$stage"/{asyncproof,asynccancel}.{exe,json} "$out/"
