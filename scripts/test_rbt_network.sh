#!/usr/bin/env bash
set -eu
root=$(cd "$(dirname "$0")/.." && pwd)
work=${WORKDIR:-$root/models/gpu/runs/rbt-net-$(date +%m%d-%H%M%S)-$$}
if [[ $# = 0 ]]; then
    bash "$root/scripts/build_rbt_kernel.sh" "$work/image" net
    OS_EFI=$work/image/esp/EFI/BOOT/BOOTX64.EFI
else
    OS_EFI=$(realpath -e "$1")
fi
export OS_EFI
# b run pins the device models independently of the source tree, including
# when this script is run from a composed checkout.
if [[ -n ${B_PIN_DIR:-} ]]; then
    : "${FAKENIC_SO:=$B_PIN_DIR/root/models/nic/Native/out/libfakenic_igc.so}"
    : "${FAKENIC_RTL_SO:=$B_PIN_DIR/root/models/nic/NativeRtl8125/out/libfakenic_rtl8125.so}"
    export FAKENIC_SO FAKENIC_RTL_SO
fi
export OS_READY_RE='\[RBT\] dispatch'
export EXTRA_QEMU_ARGS="${EXTRA_QEMU_ARGS:-} -fw_cfg name=opt/fsc/boot-tests,string=1"
export STOP_NOW_RE='KERNEL PANIC|\[PANIC\]|\[ND\] FAIL'
run_network() {
    local dir=$1 mode=$2
    if ! WORKDIR="$dir" "$root/harness/multi/multi.sh" --mode "$mode" --require-all --machine q35 nic nic2 vnet; then
        tail -50 "$dir/os/serial.log"
        return 1
    fi
    cmp "$OS_EFI" "$dir/os/esp/EFI/BOOT/BOOTX64.EFI" || return 1
    grep -aFx '[ND] foreign network endpoint denied' "$dir/os/serial.log" || return 1
    grep -aFx '[ND] buffer ownership PASS' "$dir/os/serial.log" || return 1
    grep -aFx '[ND] ALL PASS' "$dir/os/serial.log" || return 1
    if grep -aE 'KERNEL PANIC|\[PANIC\]|\[ND\] FAIL|\[BUFCAP\] STRICT denied' "$dir/os/serial.log"; then return 1; fi
}
NIC_FAULT=0 NIC2_FAULT=0 run_network "$work/guest" both
log=$work/guest/os/serial.log
grep -aF '[RBT] dispatch' "$log"
grep -aF '[P32] 170 187 204' "$log"
grep -aF '[CML] 42 -1 99 100 200 77 77 30 1007 55' "$log"
grep -aF '[MSG] 1234 5678 1 4242 999 999 1 1 7777' "$log"
grep -aF '[RT] proc block ok' "$log"
grep -aF '[CRYPTO] self-test PASS' "$log"
grep -aE '\[SLEEP\] sync Never .*PASS' "$log"
grep -aE '\[SLEEP\] sync Recv\(empty\) .*PASS' "$log"
grep -aF '[I226] irq msix vectors=5 rxq=4' "$log"

# Keep the clean run above: only this second OS boot expects the two injected
# losses. Each device hook still verifies the real peer's upload digest.
NIC_FAULT=1 NIC2_FAULT=1 NIC_IRQMAX=2 NIC2_IRQMAX=2 run_network "$work/recovery" os
log=$work/recovery/os/serial.log
awk '
    /\[ND\] concurrent fault probes start$/ { start = NR }
    /\[I226\] fault: dropping one unmask/ { igcFault = NR }
    /\[RTL8125\.[0-9]+\] fault: IMR re-enable dropped$/ { rtlFault = NR }
    /\[I226\] warn: lost interrupt .* lost=1$/ { igcWatchdog = NR }
    /\[RTL8125\.[0-9]+\] warn: lost interrupt .* lost=1$/ { rtlWatchdog = NR }
    /\[ND\] concurrent fault recovery ready$/ { recovered = NR }
    /\[ND[0-9]+:igc\] tcp connect / && !igcConnect { igcConnect = NR }
    /\[ND[0-9]+:rtl8125\] tcp connect / && !rtlConnect { rtlConnect = NR }
    /\[ND[0-9]+:igc\] tcp bulk sent=262144 recv=262144 errors=0 / { igcBulk = NR }
    /\[ND[0-9]+:rtl8125\] tcp bulk sent=262144 recv=262144 errors=0 / { rtlBulk = NR }
    /\[ND\] buffer ownership PASS$/ { caps = NR }
    /\[ND\] ALL PASS$/ { done = NR }
    END {
        if (!(start && start < igcFault && igcFault < igcWatchdog && igcWatchdog < recovered &&
              start < rtlFault && rtlFault < rtlWatchdog && rtlWatchdog < recovered &&
              recovered < igcConnect && igcConnect < igcBulk &&
              recovered < rtlConnect && rtlConnect < rtlBulk &&
              igcBulk < caps && rtlBulk < caps && caps < done)) {
            print "FAIL: expected both fault recoveries before verified traffic and ownership audit" > "/dev/stderr"
            exit 1
        }
    }
' "$log"
echo 'PASS: both NIC watchdogs recovered, followed by verified traffic and strict buffer ownership'
