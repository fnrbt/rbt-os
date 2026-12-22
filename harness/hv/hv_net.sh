#!/usr/bin/env bash
# Actual Linux guest <-> native OS TCP test; QEMU has no external NIC.
# Run from this tree: EFI=/path/to/BOOTX64.EFI KERNEL=/path/to/bzImage bash harness/hv/hv_net.sh
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
cd "$ROOT"
source scripts/hostfiles.sh
export HV_NET_GUESTS=${HV_NET_GUESTS:-1}
case $HV_NET_GUESTS in 1|2) ;; *) echo 'HV_NET_GUESTS must be 1 or 2' >&2; exit 2;; esac

if [[ ${1:-} != --vm && ${1:-} != --check ]]; then
    export EFI=${EFI:-${B_PIN_EFI:-}}
    [[ -n $EFI ]] || EFI=$(tools/build/b path efi)
    export KERNEL=${KERNEL:-${VMLINUZ:-$ROOT/models/gpu/runs/.kernel/vmlinuz-$KVER}}
    export WORKDIR=${WORKDIR:-$ROOT/models/gpu/runs/hv-net-$$}
    if [[ $HV_NET_GUESTS == 2 ]]; then
        # Use the production two-manager graph, not a second VMM launcher.
        PCI=0 GUEST_RAM_MIB=${HV_NET_RAM_MIB:-256} bash harness/hv/hv_managed.sh nested
        tr -d '\r' <"$WORKDIR/serial.log" >"$WORKDIR/serial.txt"
        exec bash "$0" --check
    fi
    export B_VM_MEM=2048
    exec tools/build/b vm --kvm -- bash harness/hv/hv_net.sh --vm
fi

if [[ ${1:-} == --vm ]]; then
[[ -r $KERNEL && -s $EFI ]]
mkdir -p "$WORKDIR/esp/EFI/BOOT"
cp "$EFI" "$WORKDIR/esp/EFI/BOOT/BOOTX64.EFI"
HV_TEST_SCRIPT=$ROOT/harness/hv/hvtest_net.sh bash harness/hv/mkinitrd.sh "$WORKDIR/initrd.cpio.gz"
printf 'exit\n' > "$WORKDIR/input"
log=$WORKDIR/serial.log
: > "$log"
qemu=${QEMU_BIN:-qemu-system-x86_64}
timeout "${TIMEOUT:-120}" "$qemu" -machine q35 -enable-kvm -cpu host -m 2048 -smp 1 \
    -drive "if=pflash,format=raw,readonly=on,file=${OVMF:-$OVMF_CODE}" \
    -drive "format=raw,file=fat:rw:$WORKDIR/esp" -display none -vga none -nic none \
    -serial "file:$log" -monitor none -no-reboot \
    -fw_cfg name=opt/fsc/hv,string=linux \
    -fw_cfg "name=opt/fsc/hv/ram-mib,string=${HV_NET_RAM_MIB:-256}" \
    -fw_cfg "name=opt/fsc/hv/nettest,string=$HV_NET_GUESTS" \
    -fw_cfg "name=opt/fsc/hv/kernel,file=$KERNEL" \
    -fw_cfg "name=opt/fsc/hv/initrd,file=$WORKDIR/initrd.cpio.gz" \
    -fw_cfg "name=opt/fsc/hv/input,file=$WORKDIR/input" > "$WORKDIR/qemu.out" 2>&1 &
vm=$!
stop_vm() {
    kill "$vm" 2>/dev/null || true
    wait "$vm" 2>/dev/null || true
}
trap stop_vm EXIT

awk -v guests="$HV_NET_GUESTS" '
    /KERNEL PANIC|\[HVNET\] FAIL|HVNET-GUEST-.*-FAIL/ { exit }
    /\[HV\] teardown: free pages/ && ++stopped == guests { exit }
' < <(tail --pid="$vm" -n +1 -Fs .1 "$log")
tr -d '\r' < "$log" > "$WORKDIR/serial.txt"
fi
serial=$WORKDIR/serial.txt
rc=0
for ((i=0; i<HV_NET_GUESTS; i++)); do
    for marker in 'HVNET-GUEST-PING-OK' 'HVNET-GUEST-TCP-OK' 'HVNET-GUEST-ISOLATED' \
                  '[HVNET] foreign peer denied' '[HVNET] tcp acked=65536 received=65536 corrupt=0' '[HVNET] PASS'; do
        grep -aFq "$marker vm=$i" "$serial" || { echo "MISSING: $marker vm=$i"; rc=1; }
    done
done
grep -aFq '[ND] foreign network endpoint denied' "$serial" || rc=1
if [[ $HV_NET_GUESTS == 1 ]]; then
    grep -aqE '\[HV\] teardown: free pages .* OK$' "$serial" || rc=1
else
    grep -aqFx '[MANAGER] PASS' "$serial" || rc=1
fi
if grep -aqE 'KERNEL PANIC|\[HV\] stop:|\[HVNET\] FAIL|\[ND\] FAIL|HVNET-GUEST-.*-FAIL' "$serial"; then rc=1; fi
grep -aE '\[HVNET\]|HVNET-GUEST-' "$serial" || true
echo "RESULT: $([[ $rc == 0 ]] && echo PASS || echo FAIL) isolated vmnet $WORKDIR"
exit "$rc"
