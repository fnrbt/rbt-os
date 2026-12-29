#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
base=${WORKDIR:-$PWD/.cache/engine-$$}
bash harness/nt-host/engine/build.sh "$cache" "$base/image"
export OS_EFI=${OS_EFI:-${B_PIN_EFI:?run under tools/build/b run}}
export OS_KVM_WHERE=local OS_KVM_ENGINE=1 OS_KVM_PAGER=$base/image/engine.pages
export OS_KVM_ALIVE='^\[PAGER\].*(PASS|FAIL)'
for n in 1 4; do
    export WORKDIR=$base/smp$n SMP=$n
    log=$WORKDIR/serial.log
    bash scripts/os_kvm.sh || { tail -45 "$log"; exit 1; }
    awk -v isolated="${RBT_NT_SPLIT:-0}" '/^\[PAGER\]/{print}
         /^\[PAGER\] report mode=10 word=0x000000000c200102\r?$/{blocked++; next}
         /^\[PAGER\] report mode=11 word=0x000000000c200000\r?$/{signalled++; next}
         /^\[PAGER\] report mode=10 word=0x000000000c30000a\r?$/{hiveA++; next}
         /^\[PAGER\] report mode=11 word=0x000000000c30000b\r?$/{hiveB++; next}
         /^\[PAGER\] report mode=10 word=0x000000000c40000a\r?$/{viewA++; next}
         /^\[PAGER\] report mode=11 word=0x000000000c40000b\r?$/{viewB++; next}
         /^\[PAGER\] report mode=10 word=0x000000000c50000a\r?$/{guiA++; next}
         /^\[PAGER\] report mode=11 word=0x000000000c50000b\r?$/{guiB++; next}
         /^\[PAGER\] report mode=10 word=0x000000000c60000a\r?$/{clientA++; next}
         /^\[PAGER\] report mode=11 word=0x000000000c60000b\r?$/{clientB++; next}
         /^\[PAGER\] report mode=10 word=0x000000000c70000a\r?$/{ioA++; next}
         /^\[PAGER\] report mode=11 word=0x000000000c70000b\r?$/{ioB++; next}
         /^\[PAGER\] report mode=10 word=0x000000000c80000a\r?$/{workA++; next}
         /^\[PAGER\] report mode=11 word=0x000000000c80000b\r?$/{workB++; next}
         /^\[PAGER\] report mode=10 word=0x000000000c90000a\r?$/{childA++; next}
         /^\[PAGER\] report mode=11 word=0x000000000c90000b\r?$/{childB++; next}
         /^\[PAGER\] report mode=10 word=0x000000000ca0000a\r?$/{threadA++; next}
         /^\[PAGER\] report mode=11 word=0x000000000ca0000b\r?$/{threadB++; next}
         /^\[PAGER\] report mode=10 word=0x000000000cb00000\r?$/{clean++; next}
         /^\[PAGER\] report mode=11 word=0x000000000cb00001\r?$/{usage++; next}
         /^\[PAGER\] report mode=10 word=0x000000000ce4000a\r?$/{twinsA++; next}
         /^\[PAGER\] report mode=11 word=0x000000000ce4000b\r?$/{twinsB++; next}
         isolated==1 && /^\[PAGER\] report mode=10 word=0x000000000ce8000a\r?$/{isolatedA++; next}
         isolated==1 && /^\[PAGER\] report mode=11 word=0x000000000ce8000b\r?$/{isolatedB++; next}
         /^\[PAGER\] report mode=10 word=0x000000000cc00400\r?$/{videoA++; next}
         /^\[PAGER\] report mode=11 word=0x000000000cc00320\r?$/{videoB++; next}
         /^\[PAGER\] report mode=10 word=0x000000000c703512\r?$/{surfaceA++; next}
         /^\[PAGER\] report mode=11 word=0x000000000c3261c2\r?$/{surfaceB++; next}
         # reapEngine: page counts vary, but released must equal private+backing.
         /^\[PAGER\] reap mode=1[01] host=[0-9]+ forced=0 roots=1 private=[0-9]+ sections=[0-9]+ views=[0-9]+ backing=[0-9]+ released=[0-9]+ host-pages=[0-9]+\r?$/{
             for(i=3; i<=NF; i++){split($i, kv, "="); reap[kv[1]]=kv[2]+0}
             if(reap["host"]>0 && reap["released"]==reap["private"]+reap["backing"]){
                 reaps[reap["mode"]]++; reapHost[reap["mode"]]=reap["host"]; next
             }
         }
         /^\[PAGER\] concurrent executive namespaces PASS/{ok++; next}
         /^\[PAGER\]/{bad=1}
         END{exit !(ok==1 && !bad && blocked==1 && signalled==1 && hiveA==1 && hiveB==1 &&
                    viewA==1 && viewB==1 && guiA==1 && guiB==1 &&
                    clientA==1 && clientB==1 && ioA==1 && ioB==1 &&
                    workA==1 && workB==1 && childA==1 && childB==1 &&
                    threadA==1 && threadB==1 && clean==1 && usage==1 &&
                    twinsA==1 && twinsB==1 &&
                    reaps[10]==1 && reaps[11]==1 && reapHost[10]!=reapHost[11] &&
                    (isolated!=1 || (isolatedA==1 && isolatedB==1)) &&
                    videoA==1 && videoB==1 && surfaceA==1 && surfaceB==1)}' "$log" || { tail -35 "$log"; exit 1; }
done
