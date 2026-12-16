#!/usr/bin/env bash
# Track H: boot our OS in QEMU with fw_cfg opt/fsc/hv and check the guest
# that our VMM runs (the OS relays guest console lines as "[G0] ...").
#   MODE=test   built-in test guest (default)
#   MODE=linux  Linux bzImage (KERNEL, default the cached host kernel) +
#               busybox initramfs (built here by mkinitrd.sh)
#   ACCEL=kvm|tcg  (kvm: -cpu host, needs nested SVM/VMX; tcg: -cpu max)
#   EFI=path    OS image (default: tools/build/b path efi)
#   WORKDIR     run dir (default fakegpu/runs/hv-<mode>-<pid>)
# Exit 0 = every expected marker seen and no failure marker.
set -u
if [[ -z ${ROOT:-} && -x $PWD/tools/build/b ]]; then ROOT=$PWD; fi
ROOT=${ROOT:-$(cd "$(dirname "$0")/../.." && pwd)}
MODE=${MODE:-test}
ACCEL=${ACCEL:-kvm}
TIMEOUT=${TIMEOUT:-180}
MEMORY=${MEMORY:-2048}
W=${WORKDIR:-$ROOT/fakegpu/runs/hv-$MODE-$$}
rm -rf "$W"; mkdir -p "$W/esp/EFI/BOOT"
EFI=${EFI:-${B_PIN_EFI:-}}
[[ -n $EFI ]] || EFI=$("$ROOT/tools/build/b" path efi)
[[ -s "$EFI" ]] || { echo "FAIL: no EFI"; exit 1; }
cp "$EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
QEMU=${QEMU_BIN:-qemu-system-x86_64}
[[ -z ${QEMU_BIN:-} && -x $ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64 ]] && QEMU=$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64
OVMF=${OVMF:-${OVMF_CODE:-/usr/share/OVMF/OVMF_CODE_4M.fd}}
if [[ $ACCEL == kvm ]]; then ACC=(-enable-kvm -cpu host); else ACC=(-accel tcg -cpu max); fi
FW=(-fw_cfg "name=opt/fsc/hv,string=$MODE")
GSMP=${GUEST_SMP:-1}           # guest vCPUs (fw_cfg opt/fsc/hv/smp)
[[ $GSMP != 1 ]] && FW+=(-fw_cfg "name=opt/fsc/hv/smp,string=$GSMP")
EXPECT=()
if [[ $MODE == test ]]; then
    EXPECT=("[G0] HVTEST guest alive" "[G0] HVTEST timer irq OK" "[G0] HVTEST ioapic mmio OK" "guest halted with interrupts off" "[HV] teardown: free pages")
else
    KVER=${KVER:-$(uname -r)}
    KERNEL=${KERNEL:-$ROOT/fakegpu/runs/.kernel/vmlinuz-$KVER}
    [[ -r $KERNEL ]] || { echo "FAIL: no readable kernel $KERNEL"; exit 1; }
    if [[ -n ${INITRD:-} ]]; then cp "$INITRD" "$W/initrd.cpio.gz"
    else HV_TEST_SCRIPT=$ROOT/harness/hv/hvtest_virtio.sh bash "$ROOT/harness/hv/mkinitrd.sh" "$W/initrd.cpio.gz" || { echo "FAIL: initrd"; exit 1; }; fi
    FW+=(-fw_cfg "name=opt/fsc/hv/kernel,file=$KERNEL" -fw_cfg "name=opt/fsc/hv/initrd,file=$W/initrd.cpio.gz")
    # default: boot, reboot once from /init (hvboot=1), then the shell on boot 2
    # SOAK_BOOTS=N: reboot until boot N; SOAK_SECS=S: S s of guest I/O on the last
    LASTBOOT=2; [[ -n ${SOAK_BOOTS:-} ]] && LASTBOOT=$SOAK_BOOTS
    if [[ -z ${NOREBOOT:-} ]]; then
        CMDLINE="${CMDLINE:-} hvreboot=$LASTBOOT"
        FW+=(-fw_cfg "name=opt/fsc/hv/boots,string=$LASTBOOT")
    fi
    [[ -n ${SOAK_SECS:-} ]] && CMDLINE="${CMDLINE:-} hvsoak=$SOAK_SECS"
    [[ -n ${CMDLINE:-} ]] && FW+=(-fw_cfg "name=opt/fsc/hv/cmdline,string=$CMDLINE")
    printf '%s' "${INPUT:-echo HVSHELL-\$((6*7))\nexit\n}" > "$W/input.txt"
    printf '%b' "$(cat "$W/input.txt")" > "$W/input.bin"
    FW+=(-fw_cfg "name=opt/fsc/hv/input,file=$W/input.bin")
    [[ -z ${NOREBOOT:-} ]] && EXPECT+=("[G0] HV-REBOOTING" "[HV] guest reboot" "boot $LASTBOOT free")
    [[ -n ${SOAK_SECS:-} ]] && EXPECT+=("[G0] HV-SOAK-OK")
    EXPECT+=("cpus=$GSMP" "[G0] HVLINUX-INIT-OK" "[G0] HV-BLK-RW-OK" "[H0] HVC-HELLO-FROM-GUEST" "[G0] HV-PING-OK" "[G0] HVSHELL-42" "guest halted with interrupts off" "[HV] teardown: free pages" )
fi
# DISK=1: the guest's virtio-blk is a real disk: an NVMe drive whose GPT
# partition "FSCVM-hvtest" our storage stack finds (fw_cfg opt/fsc/hv/disk);
# afterwards the host checks the guest's write landed in the image
DRIVE=()
if [[ -n ${DISK:-} ]]; then
    IMG=$W/vmdisk.img
    truncate -s 16M "$IMG"
    sgdisk -o -n 1:2048:+8M -t 1:8300 -c 1:FSCVM-hvtest "$IMG" > /dev/null 2>&1 || { echo "FAIL: sgdisk"; exit 1; }
    # (sgdisk -q silently writes nothing)
    DRIVE=(-drive "file=$IMG,if=none,id=vmd,format=raw,cache=writeback" -device nvme,serial=fscvm0,drive=vmd)
    FW+=(-fw_cfg "name=opt/fsc/hv/disk,string=FSCVM-hvtest")
    EXPECT+=("[HV] virtio-blk: disk partition")
fi
LOG=$W/serial.log
export B_VM_MEM=$MEMORY
VMKVM=(); if [[ $ACCEL == kvm ]] && grep -q -- "--kvm" "$ROOT/tools/build/b"; then VMKVM=(--kvm); fi
LAUNCH=("$ROOT/tools/build/b" vm "${VMKVM[@]}" --)
[[ -n ${HV_DIRECT:-} ]] && LAUNCH=()     # already inside a b run / pool job
setsid "${LAUNCH[@]}" timeout "$TIMEOUT" "$QEMU" -machine q35 "${ACC[@]}" -m "$MEMORY" -smp "${HOST_SMP:-1}" \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
    -drive format=raw,file=fat:rw:"$W/esp" \
    -display none -vga none -serial file:"$LOG" -monitor none -no-reboot "${DRIVE[@]}" \
    "${FW[@]}" > "$W/qemu.out" 2>&1 &
QP=$!
# the OS keeps running after the VM is torn down: stop at the last marker
# (teardown accounting) or a host panic instead of waiting out TIMEOUT
while kill -0 $QP 2>/dev/null; do
    if grep -aqE "\[HV\] teardown: free pages|KERNEL PANIC" "$LOG" 2>/dev/null; then
        sleep 2; kill -TERM -- -$QP 2>/dev/null; break
    fi
    sleep 2
done
wait $QP 2>/dev/null
rc=0
tr -d '\r' < "$LOG" > "$W/serial.txt" 2>/dev/null
grep -a "\[HV\]\|\[G0\]" "$W/serial.txt" | tail -${SHOW:-40}
for m in "${EXPECT[@]}"; do
    grep -aqF "$m" "$W/serial.txt" || { echo "MISSING: $m"; rc=1; }
done
if [[ -n ${DISK:-} ]]; then
    # partition starts at LBA 2048: the guest's sector 0 is image byte 1 MiB
    if dd if="$IMG" bs=512 skip=2048 count=1 2>/dev/null | grep -aq "hv-blk-roundtrip-"; then echo "host: guest write found in the disk image"
    else echo "MISSING: guest write in the disk image (LBA 2048)"; rc=1; fi
fi
# leaks: the VMM gives back every page at teardown, and a reboot costs none
grep -aq "\[HV\] teardown: .* LEAK" "$W/serial.txt" && { grep -a "\[HV\] teardown" "$W/serial.txt"; echo "LEAK at teardown"; rc=1; }
FP=$(grep -a "\[HV\] guest start" "$W/serial.txt" | sed -n 's/.*boot \([0-9]*\) free pages=\([0-9]*\).*/\1 \2/p')
if [[ $(echo "$FP" | wc -l) -ge 3 ]]; then
    F2=$(echo "$FP" | sed -n 2p | cut -d' ' -f2); FL=$(echo "$FP" | tail -1 | cut -d' ' -f2)
    echo "free pages at boot 2: $F2, at the last boot: $FL"
    [[ $FL -lt $F2 ]] && { echo "LEAK across reboots: $((F2 - FL)) pages"; rc=1; }
fi
grep -a "\[HV\] teardown" "$W/serial.txt"
if grep -aqE "KERNEL PANIC|\[HV\] stop:|\[G0\].*(WARNING: CPU|WARNING: [^ ]+:[0-9]+|cut here|BUG:|Oops|Call Trace|Kernel panic)" "$W/serial.txt"; then
    grep -aE "KERNEL PANIC|\[HV\] stop:|\[G0\].*(WARNING: CPU|WARNING: [^ ]+:[0-9]+|cut here|BUG:|Oops|Call Trace|Kernel panic)" "$W/serial.txt" | head -5
    rc=1
fi
echo "rc=$rc" > "$W/result.txt"
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) mode=$MODE accel=$ACCEL dir=$W"
[[ $rc -eq 0 && -z ${KEEP:-} ]] && rm -rf "$W/esp" "$W/initrd.cpio.gz"
exit $rc
