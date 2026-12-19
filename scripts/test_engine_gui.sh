#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
base=${WORKDIR:-$PWD/.cache/engine-gui-$$}
bash harness/nt-host/engine/build.sh "$cache" "$base/image" --gui
export OS_EFI=${OS_EFI:-${B_PIN_EFI:?run under tools/build/b run}}
export OS_KVM_WHERE=local OS_KVM_ENGINE=1 OS_KVM_PAGER=$base/image/engine.pages
export OS_KVM_ALIVE='^\[PAGER\].*(PASS|FAIL)'
for n in 1 4; do
    export WORKDIR=$base/smp$n SMP=$n
    log=$WORKDIR/serial.log
    bash scripts/os_kvm.sh || { tail -45 "$log"; exit 1; }
    # Readiness is the stock server's final NtSetDefaultHardErrorPort,
    # a converted GUI process and its own WindowStations directory.
    awk '/^\[PAGER\] report mode=10 word=0x000000000ce3000a\r?$/{a++}
         /^\[PAGER\] report mode=11 word=0x000000000ce3000b\r?$/{b++}
         /^\[PAGER\] concurrent executive namespaces PASS/{ok++}
         /^\[PAGER\].*(denied|FAIL)/{bad++}
         END {exit !(!bad && a==1 && b==1 && ok==1)}' "$log" || { tail -45 "$log"; exit 1; }
    echo "Paired stock CSR graphical servers PASS (SMP=$n)"
done
