#!/usr/bin/env bash
# Boot the complete manifest, not a probe. os_kvm acquires a local KVM slot
# and waits for the ready line, real user-mode output and timer preemption.
set -eu
if (( $# > 1 )) || [[ ${1:-} != '' && $1 != --boot-only ]]; then
    echo "usage: $0 [--boot-only]" >&2
    exit 2
fi
root=$(cd "$(dirname "$0")/.." && pwd)
work=${WORKDIR:-$root/models/gpu/runs/rbt-usermode-$(date +%m%d-%H%M%S)-$$}
if [[ -n ${OS_EFI:-} ]]; then
    efi=$OS_EFI
elif [[ ${B_PIN_EFI_COMPILER:-} = rbt ]]; then
    efi=${B_PIN_EFI:?missing native EFI pin}
else
    bash "$root/scripts/build_rbt_kernel.sh" "$work/image" full
    efi=$work/image/esp/EFI/BOOT/BOOTX64.EFI
fi
export OS_EFI=$efi
export OS_KVM_WHERE=local OS_KVM_READY='[RBT] Ready.'
export OS_KVM_ALIVE='isolated proc preempted n=3([[:space:]]|$)'
for n in 1 4; do
    run=$work/smp$n
    log=$run/serial.log
    if ! OS_KVM_USER_DIVIDE=1 SMP=$n WORKDIR="$run" bash "$root/scripts/os_kvm.sh"; then
        if [[ -s $log ]]; then tail -60 "$log"; fi
        exit 1
    fi
    if grep -aE '\[PANIC\]|KERNEL PANIC|\*\*\* system halted|PAT MISMATCH|\[SLEEP\].*FAIL' "$log"; then exit 1; fi
    grep -aF '[CRYPTO] self-test PASS' "$log"
    grep -aF '[RT] proc block ok' "$log"
    awk '/\[RING3\] divide pid=/ { split($0,a,"pid="); pid=a[2]+0 }
         /\[RING3\] killed vector=0 pid=/ { split($0,a,"pid="); if (pid && a[2]+0==pid) killed++ }
         /Hello from C in ring 3!/ && killed==1 { survived=1 }
         END {exit !(killed==1 && survived)}' "$log" || { echo 'FAIL: expected #DE victim followed by healthy ring 3'; exit 1; }
    grep -aF 'Hello from C in ring 3!' "$log"
    if grep -aF '[user-exec] FAIL' "$log"; then exit 1; fi
    grep -axF '[user-exec] spawn, wait, isolated pages and fault status PASS' "$log"
    grep -aE '^\[RING3\] killed vector=14 pid=[1-9][0-9]*' "$log"
    grep -aF '[ipc] kernel sent: ipc!' "$log"
    grep -aF '[ipc] ring 3 sends: hi from ring 3 via shared page!' "$log"
    grep -aE '\[SLEEP\] sync Never .*PASS' "$log"
    grep -aE '\[SLEEP\] sync Recv\(empty\) .*PASS' "$log"
    grep -am1 -E "$OS_KVM_ALIVE" "$log"
    if [[ $n = 4 ]]; then
        grep -aF '[SMP] 4 CPUs online' "$log"
        [[ $(grep -acF 'online pat=bsp' "$log") = 3 ]]
    fi
done
echo 'PASS: RBT full OS boot, ring-3 process execution, syscalls, preemption and SMP'
if [[ ${1:-} = --boot-only ]]; then exit 0; fi
# The artifact exercised above, not the reduced network probe, must also
# move data through the three NICs with the other drivers running.
WORKDIR="$work/network" bash "$root/scripts/test_rbt_network.sh" "$OS_EFI"
