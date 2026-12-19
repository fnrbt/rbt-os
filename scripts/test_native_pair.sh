#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
base=${WORKDIR:-$PWD/.cache/native-pair-$$}
bash harness/nt-host/process/build.sh "$cache" "$base/image"
export OS_EFI=${OS_EFI:-${B_PIN_EFI:?run under tools/build/b run}}
export OS_KVM_WHERE=local OS_KVM_PAGER_PAIR=1 OS_KVM_PAGER=$base/image/native.pages
export OS_KVM_ALIVE='^\[PAGER\].*(PASS|FAIL)'
for n in 1 4; do
    export WORKDIR=$base/smp$n SMP=$n
    log=$WORKDIR/serial.log
    bash scripts/os_kvm.sh || { tail -45 "$log"; exit 1; }
    awk '/^\[PAGER\]/{print}
         /^\[PAGER\] report mode=[89] word=0x000000000c10070[2-8]\r?$/{pages[substr($3,6)] = substr($4,length("word=0x000000000c10070")+1,1); reports++; next}
         /^\[PAGER\] local mode=[89] callbacks=[2-8]\r?$/{faults[substr($3,6)] = substr($4,11,1); owners++; next}
         /^\[PAGER\] concurrent private images PASS/{ok++; next}
         /^\[PAGER\]/{bad=1}
         END{exit !(ok==1 && !bad && reports==2 && owners==2 && pages[8] && pages[9] &&
                    pages[8]==faults[8] && pages[9]==faults[9])}' "$log"
done
