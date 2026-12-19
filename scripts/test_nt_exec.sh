#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
export OS_EFI=${OS_EFI:-${B_PIN_EFI:?use tools/build/b run}}
export OS_KVM_WHERE=local OS_KVM_NT=1 OS_KVM_ALIVE='^\[NT\] executive (PASS|FAIL)'
base=${WORKDIR:-$PWD/.cache/nt-exec-$$}
for n in 1 4; do
    export WORKDIR=$base/smp$n SMP=$n
    log=$WORKDIR/serial.log
    bash scripts/os_kvm.sh || { tail -60 "$log"; exit 1; }
    grep -aF '[NT]' "$log"
    awk '/\[NT\].*FAIL|KERNEL PANIC|\[PANIC\]/{bad=1}
         /^\[NT\] killed vector=14 pid=/{faults++}
         /^\[NT\] record bounds and waiting peer disconnect PASS/{bounds++}
         /^\[NT\] denial fault isolated-wait PASS/{denied++}
         /^\[NT\] shared RX private data native Go section Done PASS/{pair++}
         /^\[NT\] isolated roots grants and rundown PASS/{roots++}
         /^\[NT\] executive PASS/{ok++}
         /^\[NT\] private pages protect release PASS/{memory++}
         /^\[NT\] native handles dispatcher RTL PASS/{dispatch++}
         END{exit !(!bad && bounds==1 && faults==3 && memory==1 && dispatch==1 && denied==1 && roots==1 && pair==1 && ok==1)}' "$log"
done
