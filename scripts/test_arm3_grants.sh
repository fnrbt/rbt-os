#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
base=${WORKDIR:-$PWD/.cache/arm3-grants-$$}
here=harness/nt-host/paging
work=$base/guest
bash "$here/build.sh" "$cache" "$work" rbt
ld -T "$here/guest.ld" -o "$work/guest.elf" "$work/paging.o"
clang -target x86_64-linux-gnu -DWIN64 -c user/components/bridge.S -o "$work/bridge.o"
llvm-objcopy -O binary -j .text "$work/bridge.o" "$work/bridge.bin"
python3 -B "$here/image.py" "$work"
export OS_EFI=${OS_EFI:-${B_PIN_EFI:?run under tools/build/b run}}
export OS_KVM_WHERE=local OS_KVM_PAGER=$work/guest.pages OS_KVM_ALIVE='^\[PAGER\].*(PASS|FAIL)'
for n in 1 4; do
    export WORKDIR=$base/smp$n SMP=$n
    log=$WORKDIR/serial.log
    bash scripts/os_kvm.sh || { tail -45 "$log"; exit 1; }
    awk '/^\[PAGER\]/{print}
         /^\[PAGER\] denied error=4 vector=14 /{revoked++; next}
         /^\[PAGER\] denied error=7 vector=14 /{readonly++; next}
         /^\[PAGER\] denied error=21 vector=14 /{nx++; next}
         /^\[PAGER\]/{if (/PASS/) ok++; else bad=1}
         END{exit !(ok==1 && !bad && revoked==1 && readonly==1 && nx==1)}' "$log"
done

work=$base/combined
bash harness/nt-host/combined/build.sh "$cache" "$work"
export OS_KVM_LOCAL_PAGER=1 OS_KVM_PAGER=$work/guest.pages
for n in 1 4; do
    export WORKDIR=$base/local$n SMP=$n
    log=$WORKDIR/serial.log
    bash scripts/os_kvm.sh || { tail -45 "$log"; exit 1; }
    awk '/^\[PAGER\]/{print}
         /^\[PAGER\] local mode=4 callbacks=4[^0-9]/{clean++; next}
         /^\[PAGER\] local mode=5 callbacks=5[^0-9]/{empty++; next}
         /^\[PAGER\] local mode=6 callbacks=5[^0-9]/{denied++; next}
         /^\[PAGER\] local mode=7 callbacks=4[^0-9]/{protect++; next}
         /^\[PAGER\] resolver denied status=0x00000000[cC]0000017/{oom++; next}
         /^\[PAGER\] resolver denied status=0x00000000[cC]0000005/{ro++; next}
         /^\[PAGER\] denied error=7 vector=14 /{hw++; next}
         /^\[PAGER\] local resolution and retry PASS/{ok++; next}
         /^\[PAGER\]/{bad=1}
         END{exit !(ok==1 && !bad && clean==2 && empty==1 && denied==1 &&
                    protect==1 && oom==1 && ro==1 && hw==1)}' "$log"
done
