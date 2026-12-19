#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
export OS_EFI=${OS_EFI:-${B_PIN_EFI:?run under tools/build/b run}}
export OS_KVM_WHERE=local OS_KVM_COMPONENTS=1 OS_KVM_ALIVE='^\[COMP\] isolation (PASS|FAIL)'
base=${WORKDIR:-$PWD/.cache/components-$$}
for n in 1 4; do
    export WORKDIR=$base/smp$n SMP=$n
    log=$WORKDIR/serial.log
    bash scripts/os_kvm.sh || { tail -45 "$log"; exit 1; }
    grep -aF '[COMP]' "$log"
    awk '/\[COMP\].*FAIL|KERNEL PANIC|\[PANIC\]/{bad=1}
         /^\[RING3\] killed vector=14 pid=/{faults++}
         /^\[COMP\] ELF SysV PASS/{elf++; before=faults}
         /^\[COMP\] PE Win64 PASS/{pe++; after=faults}
         /^\[COMP\] isolation PASS/{ok++}
         END{exit !(!bad && elf==1 && pe==1 && ok==1 && before>=2 && after>=before+2)}' "$log"
done
