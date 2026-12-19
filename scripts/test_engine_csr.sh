#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
base=${WORKDIR:-$PWD/.cache/engine-csr-$$}
bash harness/nt-host/engine/build.sh "$cache" "$base/image" --csr
export OS_EFI=${OS_EFI:-${B_PIN_EFI:?run under tools/build/b run}}
export OS_KVM_WHERE=local OS_KVM_ENGINE=1 OS_KVM_PAGER=$base/image/engine.pages
export OS_KVM_ALIVE='^\[PAGER\].*(PASS|FAIL)'
for n in 1 4; do
    export WORKDIR=$base/smp$n SMP=$n
    log=$WORKDIR/serial.log
    bash scripts/os_kvm.sh || { tail -45 "$log"; exit 1; }
    # The first process builds the 12 MiB heap before rejecting the server
    # index; the second rejects a malformed heap size in its own namespace.
    awk '/^\[PAGER\] report mode=10 word=0x000000000ce0000a\r?$/{a++}
         /^\[PAGER\] report mode=11 word=0x000000000ce0000b\r?$/{b++}
         /^\[PAGER\] report mode=10 word=0x000000000ce1000a\r?$/{based++}
         /^\[PAGER\] report mode=10 word=0x000000000ce2000a\r?$/{baseSrv++}
         /^\[PAGER\] concurrent executive namespaces PASS/{ok++}
         /^\[PAGER\].*(denied|FAIL)/{bad++}
         END {exit !(!bad && a==1 && b==1 && based==1 && baseSrv==1 && ok==1)}' "$log" || { tail -45 "$log"; exit 1; }
    echo "Paired native CSRSS loader and server argument rejection PASS (SMP=$n)"
done
