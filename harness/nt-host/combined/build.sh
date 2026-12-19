#!/usr/bin/env bash
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
cache=$(realpath -- "$1")
mkdir -p -- "$2"
work=$(realpath -- "$2")
export TMPDIR=$work
ulimit -c 0

src=$cache/src/ntoskrnl
(cd "$src" && sha256sum --check --quiet - <<'EOF'
f51195d731a135ab1632d9958ae8ac15b00732f6de9af88094afa55672659819  mm/amd64/procsup.c
977edcf670f4608f93b32d0ce28cbfe9fc31eee139032fd9206cc6bf20da8f13  mm/ARM3/pagfault.c
96b0d4e40d5addab5884e59c65a17002d123461691443d84a38c3aba8ac383cb  mm/ARM3/pfnlist.c
2eda2ba1ee2d04d9e414dc27e3ccd3d99c965f780664370667e7b7016779c03e  mm/ARM3/syspte.c
93e0ba3bef06fb15dc24b032e976a402108a2e0f2617f3871ee51279d9517b19  mm/ARM3/hypermap.c
EOF
)
cat "$src/mm/ARM3/pagfault.c" "$here/../demand/entry.inc" > "$work/pagfault.c"
for unit in syspte hypermap; do
    cp "$src/mm/ARM3/$unit.c" "$work/$unit.c"
    patch --batch --fuzz=0 -s "$work/$unit.c" < "$here/../paging/$unit.patch"
done
platform=$here/platform.h
extra=()
retain=(-u run -u resolve)
if [[ ${3:-} = process ]]; then
    process=$here/../process
    platform=$process/platform.h
    extra=(ex/sysinfo.c ob/devicemap.c ke/gate.c executive.c startup.c)
    (cd "$src" && sha256sum --check --quiet - <<'EOF'
f2758689c9f4cd7a8f46ef883962adc8578c6d91647f71fda0aa893281712409  ex/sysinfo.c
404a15952ef56975849345b0581b1063fc0c66e0ce0110b641fe94a95a86b799  ob/devicemap.c
83951b2b445ad6245acb686176ae8b26bc55b54962218c5ef92a6346cbc8835a  ke/gate.c
EOF
    )
    # One per-process map; the hosted instance has no per-logon overrides.
    # Compile the complete query without the token namespace machinery.
    { echo '#define ObpLUIDDeviceMapsEnabled 0'; sed -n '537,657p' "$src/ob/devicemap.c"; } > "$work/devicemap.c"
    # Only KeInitializeGate; there is no wait queue in the UP fixture.
    head -n 27 "$src/ke/gate.c" > "$work/gate.c"
    cp "$src/ex/sysinfo.c" "$work/sysinfo.c"
    cat "$process/system.inc" >> "$work/sysinfo.c"
    cp "$process/startup.c" "$work/startup.c"
    for api in QueryInformationProcess QuerySystemInformation OpenKey OpenFile TerminateProcess Unsupported; do
        retain+=(-u "HostNt$api")
    done
fi
objects=()
for unit in mm/amd64/procsup.c mm/ARM3/pagfault.c mm/ARM3/pfnlist.c mm/ARM3/syspte.c \
            mm/ARM3/hypermap.c mm/amd64/init.c mm/i386/page.c ke/amd64/spinlock.c \
            ke/amd64/zeropage.S io/iomgr/util.c native.c transport.c "${extra[@]}"; do
    source=()
    case "$unit" in
        mm/ARM3/pagfault.c|mm/ARM3/syspte.c|mm/ARM3/hypermap.c) source=("$work/${unit##*/}") ;;
        native.c|transport.c) source=("$here/$unit") ;;
        ex/sysinfo.c|ob/devicemap.c|ke/gate.c|startup.c) source=("$work/${unit##*/}") ;;
        executive.c) source=("$process/$unit") ;;
    esac
    bash "$here/../unit.sh" "$cache" "$work" "$platform" "$unit" "${source[@]}"
    objects+=("$work/$unit.o")
done
ld -r --gc-sections "${retain[@]}" "${objects[@]}" -o "$work/paging.o"
ld -T "$here/../paging/guest.ld" -o "$work/guest.elf" "$work/paging.o"

resolve=$(nm --defined-only "$work/guest.elf" | awk '$2 == "T" && $3 == "resolve" { print $1 }')
: "${resolve:?resolve is missing from guest.elf}"
cat "$here/../../../user/components/bridge.S" > "$work/bridge.S"
cat >> "$work/bridge.S" <<EOF

/* Offset 128: RDI is the fault address, ESI is the write flag. */
.org 128, 0xcc
    sub \$40, %rsp
    mov %rdi, %rcx
    mov %esi, %edx
    movabs \$0x$resolve, %rax
    call *%rax
    mov %eax, %edi
    mov \$0x6e, %eax
    syscall
    ud2
.org 4096
EOF
clang -target x86_64-linux-gnu -DWIN64 -c "$work/bridge.S" -o "$work/bridge.o"
llvm-objcopy -O binary -j .text "$work/bridge.o" "$work/bridge.bin"
python3 -B "$here/../paging/image.py" "$work"
