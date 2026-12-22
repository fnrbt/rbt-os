#!/usr/bin/env bash
# Boot the OS and check its nested guest: MODE=test (built-in) or linux.
# ACCEL=kvm|tcg, EFI=path, WORKDIR=dir, GUEST_SMP=N, HOST_SMP=N,
# HV_INSTANCES=N runs independent built-in test VMs in a single host boot.
# KERNEL/INITRD (optional Linux inputs), GUEST_RAM_MIB, NOREBOOT, SOAK_BOOTS=N, SOAK_SECS=S.
# DISK=1 attaches a fresh persistent disk for the Linux reboot test.
# DISK_IOMMU=vtd|amdvi adds host-side NVMe DMA translation, not passthrough.
# ASSIGN_EDU=vtd|amdvi checks delegated DMA, fault recovery and retirement per Linux boot.
# Its first boot measures L1 idle CPU and Linux wake lateness. HV_IDLE=0 selects polling.
# DISK_REJECT=missing|malformed|ambiguous|overlap verifies rejection before guest execution.
# QUEUE_RETIRE=1 (MODE=test) checks virtio-mmio per-queue retirement and reconfiguration.
# DISK_BOUNDS=1 (MODE=test) sends raw virtio-blk requests across the partition end.
# DEBUG_CONTEXT=1 (MODE=test, GUEST_SMP=2, HOST_SMP=1) checks debug register isolation and AP INIT.
# CPU_HOTPLUG=1 (MODE=linux, GUEST_SMP>=2) offlines and restarts an AP with direct block I/O.
# With DISK=1, verify a new sector across each AP restart and the following guest reboot.
# HV_PCI=1 (MODE=linux) checks virtio-PCI binding, interrupts, and bus mastering.
# PCI_TEST=flat|bridge (MODE=linux) checks the PCI root and xHCI BAR routing.
# PCI_RESET=N (HV_PCI=1) repeats live net queue resets and disk FLR/remove/rescan
# under I/O, including the AP restart each round when CPU_HOTPLUG=1.
# MSI_TEST=1 (MODE=linux) checks virtio-blk MSI-X masking and delivery.
# PAUSE=1 (MODE=linux) checks guest quiescence and I/O after thaw.
# RING_AUTH=1 checks scope, message transfer, and worker retirement.
set -eu
if [[ -z ${ROOT:-} && -x $PWD/tools/build/b ]]; then ROOT=$PWD; fi
ROOT=${ROOT:-$(cd "$(dirname "$0")/../.." && pwd)}
source "$ROOT/scripts/hostfiles.sh"
MODE=${MODE:-test}
ACCEL=${ACCEL:-kvm}
TIMEOUT=${TIMEOUT:-180}
MEMORY=${MEMORY:-2048}
GSMP=${GUEST_SMP:-1}
HOST_SMP=${HOST_SMP:-1}
fail() { echo "FAIL: $*" >&2; exit 1; }
[[ $MODE == test || $MODE == linux ]] || fail "unknown mode $MODE"
QUEUE_RETIRE=${QUEUE_RETIRE:-0}
DISK_BOUNDS=${DISK_BOUNDS:-0}
DEBUG_CONTEXT=${DEBUG_CONTEXT:-0}
CPU_HOTPLUG=${CPU_HOTPLUG:-0}
HV_PCI=${HV_PCI:-0}
PCI_TEST=${PCI_TEST:-}
PCI_RESET=${PCI_RESET:-0}
MSI_TEST=${MSI_TEST:-0}
PAUSE=${PAUSE:-0}
RING_AUTH=${RING_AUTH:-0}
[[ $QUEUE_RETIRE == 0 || ( $QUEUE_RETIRE == 1 && $MODE == test && $GSMP == 1 ) ]] ||
    fail 'QUEUE_RETIRE=1 requires MODE=test and one guest CPU'
[[ $DISK_BOUNDS == 0 || ( $DISK_BOUNDS == 1 && $MODE == test && $GSMP == 1 &&
                          $QUEUE_RETIRE == 0 && ${HV_INSTANCES:-1} == 1 && ${DISK:-0} == 0 ) ]] ||
    fail 'DISK_BOUNDS=1 requires one test guest, one CPU, and no DISK or QUEUE_RETIRE'
[[ $DEBUG_CONTEXT == 0 || ( $DEBUG_CONTEXT == 1 && $MODE == test && $GSMP == 2 && $HOST_SMP == 1 ) ]] ||
    fail 'DEBUG_CONTEXT=1 requires MODE=test, GUEST_SMP=2 and HOST_SMP=1'
[[ $HV_PCI == 0 || ( $HV_PCI == 1 && $MODE == linux ) ]] || fail 'HV_PCI=1 requires MODE=linux'
case $PCI_TEST in
    '') ;;
    flat|bridge)
        [[ $MODE == linux && -z ${INITRD:-}${HV_INIT_SCRIPT:-} ]] ||
            fail 'PCI_TEST requires Linux and the default generated initrd' ;;
    *) fail 'PCI_TEST must be flat or bridge' ;;
esac
[[ $PCI_RESET == 0 || ( $PCI_RESET =~ ^[1-9][0-9]?$ && $HV_PCI == 1 && -z ${INITRD:-}${HV_INIT_SCRIPT:-} ) ]] ||
    fail 'PCI_RESET=1..99 requires HV_PCI=1 and the default generated initrd'
[[ $MSI_TEST == 0 || $MSI_TEST == 1 ]] || fail 'MSI_TEST must be 0 or 1'
if [[ -n ${HV_MSI_PROBE:-} ]]; then MSI_TEST=1; fi
if [[ $MSI_TEST == 1 ]]; then
    [[ $MODE == linux && -z ${INITRD:-}${HV_INIT_SCRIPT:-} && ! ${CMDLINE:-} =~ (^|[[:space:]])pci=nomsi($|[[:space:]]) ]] ||
        fail 'MSI_TEST requires Linux, the default generated initrd, and MSI enabled'
fi
if [[ -n ${ASSIGN_EDU:-} ]]; then
    # The L1 assignment profile grants a register window, not a virtual
    # PCI function. A PCI transport would fail the boot composer's gate.
    [[ $MODE == linux && ${DISK:-0} == 0 && $HV_PCI == 0 && $MSI_TEST == 0 &&
       -z $PCI_TEST${INITRD:-}${HV_INIT_SCRIPT:-} ]] ||
        fail 'EDU requires isolated non-PCI Linux with the default generated initrd'
fi
[[ $PAUSE == 0 || ( $PAUSE == 1 && $MODE == linux ) ]] || fail 'PAUSE=1 requires MODE=linux'
[[ $RING_AUTH == 0 || $RING_AUTH == 1 ]] || fail 'RING_AUTH must be 0 or 1'
[[ $GSMP =~ ^[1-8]$ ]] || fail 'GUEST_SMP must be 1..8'
[[ $CPU_HOTPLUG == 0 || ( $CPU_HOTPLUG == 1 && $MODE == linux && $GSMP -ge 2 &&
                          -z ${INITRD:-}${HV_INIT_SCRIPT:-} ) ]] ||
    fail 'CPU_HOTPLUG=1 requires Linux, at least two guest CPUs and the default generated initrd'
[[ $HOST_SMP =~ ^[1-9][0-9]*$ ]] || fail 'HOST_SMP must be a positive CPU count'
INSTANCES=${HV_INSTANCES:-1}
[[ $INSTANCES =~ ^[1-9][0-9]?$ ]] || fail 'HV_INSTANCES must be 1..99'
[[ $INSTANCES == 1 || $MODE == test ]] || fail 'HV_INSTANCES requires MODE=test'
GRAM=${GUEST_RAM_MIB:-512}
[[ $GRAM =~ ^[0-9]{1,4}$ ]] && (( 10#$GRAM >= 64 && 10#$GRAM <= 4096 && 10#$GRAM % 2 == 0 )) ||
    fail 'GUEST_RAM_MIB must be an even number from 64 to 4096'
[[ -z ${GUEST_RAM_MIB:-} || $MODE == linux ]] || fail 'GUEST_RAM_MIB requires MODE=linux'
KV=()
case $ACCEL in
    kvm) ACC=(-enable-kvm -cpu host); KV=(--kvm) ;;
    tcg) ACC=(-accel tcg -cpu max) ;;
    *) fail "unknown accelerator $ACCEL" ;;
esac
W=${WORKDIR:-$ROOT/models/gpu/runs/hv-$MODE-$$}
EFI=${EFI:-${B_PIN_EFI:-}}
[[ -n $EFI ]] || EFI=$("$ROOT/tools/build/b" path efi)
[[ -s $EFI ]] || fail 'no EFI'
QEMU=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
if [[ ! -x $QEMU && -z ${QEMU_BIN:-}${B_PIN_DIR:-} ]]; then QEMU=qemu-system-x86_64; fi
OVMF=${OVMF:-$OVMF_CODE}
[[ -s $OVMF && -r $OVMF ]] || fail "no readable firmware $OVMF"
mkdir -p "$W/esp/EFI/BOOT"
install -m 0644 "$EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
rm -f "$W/result.txt" "$W/serial.txt"
DRIVES=()
if [[ -n ${DISK_IOMMU:-}${DISK_REJECT:-} && ( $MODE != linux || ${DISK:-0} != 1 ) ]]; then
    fail 'disk options require Linux and DISK=1'
fi
reject=
IMG= GENERATED_INITRD= bounds_img=
FW=(-fw_cfg "name=opt/fsc/hv,string=$MODE")
if [[ $HV_PCI == 1 || -n $PCI_TEST || $MSI_TEST == 1 ]]; then
    FW+=(-fw_cfg name=opt/fsc/hv/pci,string=1)
fi
if [[ $HV_PCI == 1 ]]; then CMDLINE="${CMDLINE:-} hvpci=1"; fi
if [[ -n $PCI_TEST ]]; then
    [[ $PCI_TEST != bridge ]] || FW+=(-fw_cfg name=opt/fsc/hv/pci-bridge,string=1)
    CMDLINE="iomem=relaxed ${CMDLINE:-}"
    export HV_PCI_PROBE=$W/pci-probe
    TMPDIR=$W cc -static -O2 -Wall -Wextra -Werror "$ROOT/harness/hv/pci_probe.c" -o "$HV_PCI_PROBE"
fi
if [[ $PCI_RESET != 0 ]]; then
    CMDLINE+=" hvpcireset=$PCI_RESET"
    export HV_RESET_PROBE=$W/pci-reset
    TMPDIR=$W cc -static -O2 -Wall -Wextra -Werror "$ROOT/harness/hv/pci_reset.c" -o "$HV_RESET_PROBE"
fi
if [[ $MSI_TEST == 1 ]]; then
    if [[ -z ${HV_MSI_PROBE:-} ]]; then
        HV_MSI_PROBE=$W/hv-msix
        TMPDIR=$W cc -static -O2 -Wall -Wextra -Werror "$ROOT/harness/hv/msix_guest.c" -o "$HV_MSI_PROBE"
    fi
    export HV_MSI_PROBE
fi
[[ $PAUSE == 0 ]] || FW+=(-fw_cfg name=opt/fsc/hv/pause-test,string=1)
[[ $RING_AUTH == 0 ]] || FW+=(-fw_cfg name=opt/fsc/hv/ring-test,string=1)
[[ $GSMP == 1 ]] || FW+=(-fw_cfg "name=opt/fsc/hv/smp,string=$GSMP")
[[ $INSTANCES == 1 ]] || FW+=(-fw_cfg "name=opt/fsc/hv/instances,string=$INSTANCES")
if [[ $QUEUE_RETIRE == 1 || $DISK_BOUNDS == 1 ]]; then
    probe=queue_retire
    [[ $DISK_BOUNDS == 0 ]] || probe=disk_bounds
    payload=$W/${probe//_/-}
    cat >"$payload.ld" <<'EOF'
ENTRY(_start)
SECTIONS {
    . = 0x100000;
    .payload : { *(.text.entry) *(.text*) *(.rodata*) }
}
EOF
    TMPDIR=$W cc -O2 -Wall -Wextra -Werror -ffreestanding -fno-pie -fno-stack-protector \
        -fcf-protection=none -mno-red-zone -mgeneral-regs-only -nostdlib -static \
        -Wl,--oformat=binary,-T,"$payload.ld" \
        "$ROOT/harness/hv/$probe.c" -o "$payload.bin"
    FW+=(-fw_cfg "name=opt/fsc/hv/test-payload,file=$payload.bin")
elif [[ $DEBUG_CONTEXT == 1 ]]; then
    as --64 -o "$W/debug-context.o" "$ROOT/harness/hv/debug_context.S"
    ld --oformat=binary -Ttext=0x100000 -o "$W/debug-context.bin" "$W/debug-context.o"
    FW+=(-fw_cfg "name=opt/fsc/hv/test-payload,file=$W/debug-context.bin")
fi
if [[ $DISK_BOUNDS == 1 ]]; then
    bounds_img=$W/bounds.img
    truncate -s 0 "$bounds_img"
    truncate -s 16M "$bounds_img"
    sgdisk -o -n 1:2048:+9M -t 1:8300 -c 1:FSCVM-bounds \
        -n 2:20480:+1M -t 2:8300 -c 2:FSCVM-neighbor "$bounds_img" >/dev/null
    python3 -I -c 'import sys; f=open(sys.argv[1], "r+b"); f.seek(20480*512); f.write(b"\x42"*512)' "$bounds_img"
    DRIVES+=(-drive "file=$bounds_img,if=none,id=vmd,format=raw,cache=writeback" -device nvme,serial=fscvm0,drive=vmd)
    FW+=(-fw_cfg "name=opt/fsc/hv/disk,string=FSCVM-bounds")
fi
if [[ -n ${ASSIGN_EDU:-} ]]; then
    case $ASSIGN_EDU in
        vtd) unit=intel-iommu,caching-mode=on,intremap=off
             events='vtd_dmar_translate vtd_dmar_fault vtd_iotlb_page_update vtd_reg_write vtd_reg_read' ;;
        amdvi) unit=amd-iommu,dma-remap=on,intremap=off
               events='amdvi_translation_result amdvi_page_fault amdvi_pages_inval amdvi_completion_wait' ;;
        *) fail 'ASSIGN_EDU must be vtd or amdvi' ;;
    esac
    printf '%s\n' pci_cfg_write pci_cfg_read $events > "$W/events"
    DRIVES+=(-net none -device "$unit" -device edu,bus=pcie.0,addr=06.0,dma_mask=0x400ffffff
             -trace "events=$W/events,file=$W/edu.trace")
    FW+=(-fw_cfg name=opt/fsc/hv/edu,string=1 -fw_cfg name=opt/fsc/hv/edu-test,string=1 -pidfile "$W/qemu.pid")
    case ${HV_IDLE:-} in
        '') ;;
        0|1) FW+=(-fw_cfg "name=opt/fsc/hv/idle,string=$HV_IDLE") ;;
        *) fail 'HV_IDLE must be 0 or 1' ;;
    esac
    export HV_EDU_PROBE=$W/edu HV_WAKE_PROBE=$W/wake
    TMPDIR=$W cc -static -O2 -Wall -Werror "$ROOT/harness/hv/edu.c" -o "$HV_EDU_PROBE"
    TMPDIR=$W cc -static -O2 -Wall -Wextra -Werror "$ROOT/harness/hv/wake.c" -o "$HV_WAKE_PROBE"
fi
LASTBOOT=1 SOAK=0
if [[ $MODE == linux ]]; then
    [[ -z ${GUEST_RAM_MIB:-} ]] || FW+=(-fw_cfg "name=opt/fsc/hv/ram-mib,string=$GRAM")
    if [[ -z ${KERNEL:-} ]]; then
        _hf VMLINUZ "$ROOT/models/gpu/runs/.kernel/vmlinuz-$KVER"
        KERNEL=$VMLINUZ
    fi
    [[ -s $KERNEL && -r $KERNEL ]] || fail "no readable kernel $KERNEL"
    if [[ -z ${NOREBOOT:-} ]]; then
        LASTBOOT=${SOAK_BOOTS:-2}
        # The guest loader encodes a two-digit hvboot number.
        [[ $LASTBOOT =~ ^[1-9][0-9]?$ ]] || fail 'SOAK_BOOTS must be 1..99'
        CMDLINE="${CMDLINE:-} hvreboot=$LASTBOOT"
        FW+=(-fw_cfg "name=opt/fsc/hv/boots,string=$LASTBOOT")
    fi
    if [[ -n ${SOAK_SECS:-} ]]; then
        SOAK=$SOAK_SECS
        [[ $SOAK =~ ^[1-9][0-9]*$ ]] || fail 'SOAK_SECS must be a positive integer'
        CMDLINE="${CMDLINE:-} hvsoak=$SOAK"
    fi
    DISK_TEST_SCRIPT=
    if [[ ${DISK:-0} == 1 ]]; then
        (( LASTBOOT >= 2 )) || fail 'DISK=1 requires at least two Linux boots'
        IMG=$W/vmdisk.img
        truncate -s 0 "$IMG"
        truncate -s 16M "$IMG"
        sgdisk -o -n 1:2048:+8M -t 1:8300 -c 1:FSCVM-hvtest "$IMG" >/dev/null
        DRIVES=(-drive "file=$IMG,if=none,id=vmd,format=raw,cache=writeback" -device nvme,serial=fscvm0,drive=vmd)
        case ${DISK_REJECT:-} in
            '') volume=FSCVM-hvtest ;;
            missing) volume=FSCVM-missing; reject='requested guest disk not found' ;;
            malformed) volume='FSCVM-hvtest extra'; reject='invalid guest disk label' ;;
            ambiguous)
                volume=FSCVM-hvtest; reject='ambiguous guest disk label'
                sgdisk -n 2:20480:+1M -t 2:8300 -c 2:"$volume" "$IMG" >/dev/null ;;
            overlap)
                volume=FSCVM-hvtest; reject='guest disk partitions overlap'
                FW+=(-fw_cfg name=opt/fsc/hv/managed,string=2 -fw_cfg "name=opt/fsc/hv/disk2,string=$volume") ;;
            *) fail 'DISK_REJECT must be missing, malformed, ambiguous or overlap' ;;
        esac
        if [[ -n $reject ]]; then sha256sum "$IMG" >"$W/rejected-image.sha256"; fi
        FW+=(-fw_cfg "name=opt/fsc/hv/disk,string=$volume")
        if [[ -n ${DISK_IOMMU:-} ]]; then
            case $DISK_IOMMU in
                vtd) unit=intel-iommu,caching-mode=on,intremap=off; label=VT-d ;;
                amdvi) unit=amd-iommu,dma-remap=on,intremap=off; label=AMD-Vi ;;
                *) fail 'DISK_IOMMU must be vtd or amdvi' ;;
            esac
            DRIVES+=(-device "$unit" -net none)
            FW+=(-fw_cfg "name=opt/fsc/iommu,string=$DISK_IOMMU")
        fi
        DISK_TEST_SCRIPT=$ROOT/harness/hv/hvtest_disk.sh
    fi
    if [[ -z ${INITRD:-} ]]; then
        INITRD=$W/initrd.cpio.gz
        GENERATED_INITRD=$INITRD
        # A serial printk consumer cannot keep up with an initcall burst
        # plus the initramfs's dmesg replay. Retain both without dropping
        # records while the wire catches up.
        CMDLINE="log_buf_len=1M hvserial=ack ${CMDLINE:-}"
        if (( 10#$GRAM == 4096 )); then CMDLINE+=" hvramhigh=1"; fi
        if [[ $CPU_HOTPLUG == 1 ]]; then CMDLINE+=" hvhotplug=$((GSMP - 1))"; fi
        FW+=(-fw_cfg "name=opt/fsc/hv/input/sync,string=1")
        HV_TEST_SCRIPT=$ROOT/harness/hv/hvtest_virtio.sh HV_DISK_TEST_SCRIPT=$DISK_TEST_SCRIPT \
            bash "$ROOT/harness/hv/mkinitrd.sh" "$INITRD"
    fi
    [[ -s $INITRD && -r $INITRD ]] || fail "no readable initrd $INITRD"
    FW+=(-fw_cfg "name=opt/fsc/hv/kernel,file=$KERNEL" -fw_cfg "name=opt/fsc/hv/initrd,file=$INITRD")
    [[ -z ${CMDLINE:-} ]] || FW+=(-fw_cfg "name=opt/fsc/hv/cmdline,string=$CMDLINE")
    printf '%b' "${INPUT:-echo HVSHELL-\$((6*7))\nexit\n}" >"$W/input.bin"
    FW+=(-fw_cfg "name=opt/fsc/hv/input,file=$W/input.bin")
fi

# b run pins the inputs, but does not acquire a local VM slot. b vm also
# recognizes an enclosing holder (including the remote pool). Its queue time
# is not part of the guest's timeout.
LOG=$W/serial.log
: >"$LOG"
export B_VM_MEM=$MEMORY
B_KVM=0 setsid "$ROOT/tools/build/b" vm "${KV[@]}" --weight "$HOST_SMP" --tag "hv $MODE host-smp=$HOST_SMP guest-smp=$GSMP" -- \
    timeout --kill-after=2 "$TIMEOUT" "$QEMU" -machine q35 "${ACC[@]}" -m "$MEMORY" -smp "$HOST_SMP" \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF" \
    -drive "format=raw,file=fat:rw:$W/esp" \
    -display none -vga none -serial "file:$LOG" -monitor none -no-reboot \
    "${DRIVES[@]}" "${FW[@]}" >"$W/qemu.out" 2>&1 &
QP=$!
stop_vm() { kill -TERM -- "-$QP" 2>/dev/null; }
trap 'stop_vm || true; wait "$QP" || true; exit 130' INT
trap 'stop_vm || true; wait "$QP" || true; exit 143' TERM HUP
if [[ -n ${ASSIGN_EDU:-} ]]; then
    # Keep the normal failure monitor running throughout boot and recovery.
    # The VM wrapper owns the deadline, excluding time in the slot queue.
    QMP_PID=$QP python3 -IB "$ROOT/harness/hv/managed_cost.py" "$W" edu &
    cost_pid=$!
fi
# BUG is a standalone diagnostic, not the suffix of Linux's "printk: debug:".
bad='KERNEL PANIC|\[PANIC\]|\*\*\* system halted|#(GP|PF|UD|DF|TS|NP|SS|MC)[^+]*vector=|^\[HV\] (stop:|teardown: procs not gone|teardown: .* LEAK|VM create failed|vCPU procs failed to start)|^\[G0\].*(WARNING: CPU|WARNING: [^ ]+:[0-9]+|cut here|\bBUG:|Oops:|Call Trace:|PANIC: early exception|rcu[^: ]*:.*(stall|starved)|stalls on CPUs/tasks|soft lockup|hard LOCKUP|INFO: task .* blocked for more than|[0-9]+ printk messages dropped|HV-[-A-Z]+-(FAIL|MISSING)( |$))'
completed=0
while kill -0 "$QP" 2>/dev/null; do
    if grep -aiqE "$bad" "$LOG"; then
        stop_vm || true
        break
    fi
    if grep -aqE 'X64 Exception Type|^\[HV\] (ring authority FAIL|GuestMem FAIL)' "$LOG"; then
        stop_vm || true
        break
    fi
    if { [[ -n $reject ]] && grep -aqE '^\[HV\] guest disk selection rejected[[:space:]]*$' "$LOG"; } ||
       { [[ $(grep -acE '^\[HV\] teardown: free pages .* OK' "$LOG") -ge $INSTANCES ]] &&
         { [[ $DISK_BOUNDS == 0 && -z $IMG ]] || grep -aqE '^\[HV\] scoped disk provider retired[[:space:]]*$' "$LOG"; }; }; then
        # Keep capturing serial briefly for a late host fault or guest warning.
        sleep 2
        if stop_vm; then completed=1; fi
        break
    fi
    sleep 1
done
status=0
wait "$QP" || status=$?
trap - INT TERM HUP
tr -d '\r' <"$LOG" >"$W/serial.txt"
grep -aE '^\[(HV|G0|H0)\]' "$W/serial.txt" | tail -n "${SHOW:-40}"
rc=0
if grep -aiEm5 "$bad" "$W/serial.txt"; then rc=1; fi
if [[ $RING_AUTH == 1 && $(grep -acFx '[HV] ring authority OK' "$W/serial.txt") -ne $INSTANCES ]]; then
    echo 'FAIL: missing or duplicate ring authority proof'
    rc=1
fi
if [[ -n ${ASSIGN_EDU:-} ]]; then
    wait "$cost_pid" || rc=1
    if [[ ${HV_IDLE:-1} == 1 ]]; then
        grep -aF '[HV] bounded LAPIC idle enabled' "$LOG" || rc=1
    elif grep -aF '[HV] bounded LAPIC idle enabled' "$LOG"; then
        echo 'FAIL: HV_IDLE=0 did not disable bounded idle'; rc=1
    fi
    python3 -I "$ROOT/harness/hv/edu_check.py" "$W" "$LASTBOOT" "$ASSIGN_EDU" || rc=1
fi
if [[ -n ${DISK_IOMMU:-} ]]; then
    for marker in "$label translated NVMe" 'payload unmapped'; do
        grep -aFx "[IOMMU] $marker" "$W/serial.txt" || { echo "FAIL: missing $marker"; rc=1; }
    done
fi
# GNU timeout also returns 124 on external TERM; accept that status only if
# we sent TERM ourselves after seeing teardown.
if [[ $status != 0 && ( $completed == 0 || ( $status != 124 && $status != 143 ) ) ]]; then
    echo "FAIL: VM exited with status $status (see $W/qemu.out)"
    tail -10 "$W/qemu.out"
    rc=1
fi

if [[ -n $reject ]]; then
    grep -aFx "[HV] $reject" "$W/serial.txt" || rc=1
    grep -aFx '[HV] guest disk selection rejected' "$W/serial.txt" || rc=1
    if grep -aE '^\[HV\] (VMM proc|vcpu |guest start)|^\[G[0-9]+\]|^\[MANAGER\] domains=' "$W/serial.txt"; then rc=1; fi
    sha256sum -c "$W/rejected-image.sha256" || rc=1
else
python3 -I - "$W/serial.txt" "$MODE" "$GSMP" "$LASTBOOT" "$SOAK" "$IMG" "$HOST_SMP" "$GENERATED_INITRD" \
    "${CMDLINE:-}" "$GRAM" "$INSTANCES" "$QUEUE_RETIRE" "$bounds_img" "$DEBUG_CONTEXT" "$HV_PCI" \
    "$PCI_TEST" "$PCI_RESET" "$MSI_TEST" "$PAUSE" "$CPU_HOTPLUG" <<'PY' || rc=1
import hashlib
import re
import sys
from pathlib import Path

(path, mode, cpus, boots, soak, image, hosts, generated_initrd, cmdline, ram, instances,
 queue_retire, bounds, debug_context, pci, pci_test, pci_reset, msi, pause, hotplug) = sys.argv[1:]
cpus, boots, soak, hosts, ram, instances = map(int, (cpus, boots, soak, hosts, ram, instances))
log = Path(path).read_text(errors="replace")

def require(ok, message):
    if not ok:
        sys.exit(f"FAIL: {message}")

def matches(pattern, text):
    return list(re.finditer(f"^{pattern}$", text, re.M))

def ordered(text, boot, markers):
    pos = 0
    for pattern in markers:
        m = re.compile(f"^{pattern}$", re.M).search(text, pos)
        require(m, f"boot {boot}: missing or out of order: {pattern}")
        pos = m.end()

hv, g, h = r"\[HV\] ", r"\[G0\] ", r"\[H0\] "
if generated_initrd:
    # Each complete userspace line is a tagged printk record; the record may
    # lack a timestamp when a caller requests printk.time=0.
    g += r"(?:\[ *\d+\.\d{6}\] )?HV-INIT: "
start = matches(hv + r"guest start, RAM .* boot ([0-9]+) free pages=([0-9]+)", log)
sequence = [int(m[1]) for m in start]
require(sequence == list(range(1, boots + 1)) * instances,
        f"expected {instances} instance(s) with {boots} sequential boots each, saw {sequence}")
require(len(matches(hv + rf"VMM proc pid=[0-9]+ (AMD SVM|Intel VMX) vcpus={cpus}", log)) == instances,
        f"expected {instances} VMM instance(s) with {cpus} vCPU(s) each")
workers = matches(hv + r"vcpu (\d+) pid=([1-9]\d*) host-cpu=(\d+)", log)
placed = [(int(m[1]), int(m[3])) for m in workers]
expect = [(i, i + 1 if hosts > cpus else i % hosts) for i in range(cpus)]
require(placed == expect * instances, f"vCPU placement: expected {expect} per instance, observed {placed}")
print(f"vCPU to host CPU: {expect}")
require(len(matches(hv + "RAM-cross OK", log)) == instances,
        "RAM boundary copy and virtqueue checks did not pass for each instance")
require(len(matches(hv + "GuestMem OK", log)) == instances,
        "concurrent DMA, foreign/stale ticket, permissions, MMIO, IOMMU, or retirement check failed")
if instances > 1:
    pids = {int(m[2]) for m in workers}
    require(len(pids) < len(workers), "no vCPU reused a former worker's scheduler slot")
if boots >= 2:
    pages = [int(m[2]) for m in start]
    # Other host procs are still starting during the first guest boot.
    require(all(after >= before for before, after in zip(pages[1:], pages[2:])),
            f"free pages fell after boot 2: {pages}")
    print(f"Free pages at each guest start: {pages}")

reboot = hv + "guest reboot"
halt = hv + r"(?:guest halted with interrupts off \(power off\)|guest entered ACPI S5 \(power off\))"
stopped = hv + r"VM stopped state=([0-9]+) exits=0x(?:0x)?([0-9a-fA-F]+) free pages=[0-9]+"
teardown = hv + r"teardown: free pages before=([0-9]+) after=([0-9]+) guard-tables=([0-9]+) host-cpu-pages=([0-9]+) (OK|LEAK)"
for index, entry in enumerate(start):
    boot = int(entry[1])
    text = log[entry.end():start[index + 1].start() if index + 1 < len(start) else len(log)]
    final = boot == boots
    stop = matches(stopped, text)
    state = "1" if final else "2"
    require(len(stop) == 1 and stop[0][1] == state and int(stop[0][2], 16) > 0,
            f"boot {boot}: expected one VM stop in state {state} after guest execution")
    require(len(matches(reboot, text)) == int(not final) and len(matches(halt, text)) == int(final),
            f"boot {boot}: unexpected reboot or power-off sequence")
    if mode == "test":
        if queue_retire == "1":
            markers = [g + "HV-QUEUE-RETIRE-OK"]
        elif bounds:
            markers = [g + "HV-DISK-BOUNDS-OK"]
        elif debug_context == "1":
            markers = [g + "HV-DEBUG-CONTEXT-OK"]
        else:
            markers = [g + m for m in ("HVTEST guest alive", "HVTEST ioapic mmio OK", "HVTEST timer irq OK")]
    else:
        if "initcall_debug" in cmdline.split():
            require(re.search(r"^\[G0\] (?:\[ *\d+\.\d{6}\] )?calling  \S+ @ \d+$", text, re.M) and
                    re.search(r"^\[G0\] (?:\[ *\d+\.\d{6}\] )?initcall \S+ returned -?\d+ after \d+ usecs$", text, re.M),
                    f"boot {boot}: missing live initcall_debug output")
        size = ram * 1048576
        low_end = min(size, 0xc0000000)
        expected = [(0, 0x9fbff), (0x100000, low_end - 1)]
        if size > low_end:
            expected.append((0x100000000, 0x100000000 + size - low_end - 1))
        e820 = matches(r"\[G0\] (?:\[ *[0-9.]+\] )?BIOS-e820: \[mem 0x([0-9a-f]+)-0x([0-9a-f]+)\]  System RAM", text)
        require([(int(m[1], 16), int(m[2], 16)) for m in e820] == expected,
                f"boot {boot}: Linux did not report the expected {ram} MiB RAM layout")
        if ram == 4096 and generated_initrd:
            require(matches(g + "HV-HIGH-RAM-OK", text),
                    f"boot {boot}: Linux did not allocate pages in RAM above 4 GiB")
        online = matches(g + rf"HV-ONLINE boot={boot} cpulist=([0-9,-]+)", text)
        require(len(online) == 1, f"boot {boot}: missing or duplicate Linux online CPU list")
        ranges = [r.split("-", 1) for r in online[0][1].split(",")]
        require(all(all(v.isdecimal() for v in r) and int(r[-1]) >= int(r[0]) for r in ranges),
                f"boot {boot}: invalid Linux online CPU list {online[0][1]}")
        require(sum(int(r[-1]) - int(r[0]) + 1 for r in ranges) == cpus,
                f"boot {boot}: expected {cpus} Linux online CPU(s), saw {online[0][1]}")
        for dev, driver in ((1, "net"), (2, "blk"), (3, "console")):
            require(matches(g + rf"HV-VIRTIO virtio[0-9]+ id=(?:0x0*)?{dev} drv=virtio_{driver}", text),
                    f"boot {boot}: missing bound virtio_{driver}")
        if pci == "1":
            irq = "intx" if "pci=nomsi" in cmdline.split() else "msix"
            for slot, device in ((1, "1043"), (2, "1042"), (3, "1041")):
                require(matches(g + rf"HV-VIRTIO-PCI 0000:00:0{slot}\.0 device=0x{device} irq={irq}", text),
                        f"boot {boot}: virtio at PCI slot {slot} did not bind with {irq}")
        require(len(matches(h + f"HVC-HELLO-FROM-GUEST boot={boot}", text[:stop[0].start()])) == 1,
                f"boot {boot}: expected one message through the virtio-console backend before VM stop")
        markers = [g + "HVLINUX-INIT-OK", g + rf"HV-UNAME \S+ cpus={cpus}", re.escape(online[0][0])]
        if pci_test:
            markers.append(g + f"HV-PCI-OK {pci_test} BAR32 BAR64 bridge-config ECAM CF8 MEM-decode")
        markers += [g + m for m in (r"HV-BLK size=[1-9][0-9]*", "HV-BLK-RW-OK", "HV-HVC-WRITE-OK", "HV-PING-OK")]
        if pci == "1":
            markers.append(g + "HV-PCI-DMA-FENCE-OK")
        if pause == "1":
            frozen = matches(hv + "pause-test frozen", text)
            released = matches(hv + "pause-test releasing", text)
            thawed = matches(hv + "pause-test thawed", text)
            require(len(frozen) == len(released) == len(thawed) == 1,
                    f"boot {boot}: missing freeze/thaw barrier")
            ordered(text, boot, [hv + "pause-test frozen", hv + "pause-test releasing",
                                 hv + "pause-test thawed", g + "HV-BLK-RW-OK"])
            require(not re.search(r"^\[(G0|H0)\]", text[frozen[0].end():released[0].start()], re.M),
                    f"boot {boot}: guest output while frozen")
        rounds = int(pci_reset)
        ap_checks = []
        if hotplug == "1":
            for state in ("OFFLINE", "ONLINE"):
                marker = g + f"HV-HOTPLUG-{state} cpu={cpus - 1} direct-read=ok"
                if image:
                    marker += f" disk-boot={boot}"
                require(len(matches(marker, text)) == max(1, rounds),
                        f"boot {boot}: wrong number of AP {state} I/O checks")
                ap_checks.append(marker)
        if not rounds:
            markers += ap_checks
        else:
            resets = matches(g + r"HV-PCI-RESET-OK round=(\d+) .*", text)
            require([int(m[1]) for m in resets] == list(range(1, rounds + 1)),
                    f"boot {boot}: expected exactly {rounds} sequential PCI resets")
        for cycle in range(1, rounds + 1):
            markers += ap_checks
            for stage in ("rx", "tx", "restore"):
                markers.append(g + rf"HV-PCI-RING {stage} cpu={cpus - 1} rx=[1-9]\d* tx=[1-9]\d*")
            markers += [g + rf"HV-PCI-LOAD round={cycle} passes=([2-9]|[1-9]\d+) bytes=131072",
                        g + rf"HV-PCI-FLR cpu={cpus - 1} status=0 queue=[1-9]\d* rx=[1-9]\d*",
                        g + rf"HV-PCI-RESET-OK round={cycle} cpu={cpus - 1} rescan=0000:00:02\.0 direct-read=ok ping=ok"]
        if rounds and image:
            marker = g + r"HV-PCI-DATA sha256=([a-f0-9]{64})"
            markers.append(marker)
            if final:
                payload = matches(marker, text)
                require(len(payload) == 1, "expected the final PCI reset payload digest")
                with open(image, "rb") as f:
                    f.seek((2048 + 128) * 512)
                    require(hashlib.sha256(f.read(131072)).hexdigest() == payload[0][1],
                            "PCI reset payload missing or corrupt in host image")
                print("host: final 128 KiB PCI reset payload intact in image")
        if final and soak:
            begin = matches(g + f"HV-SOAK-BEGIN secs={soak}", text)
            done = matches(g + r"HV-SOAK-OK n=([1-9][0-9]*) elapsed_cs=([0-9]+)", text)
            require(len(begin) == 1 and len(done) == 1 and int(done[0][2]) >= 100 * soak,
                    f"boot {boot}: did not complete {soak}s of soak I/O")
            rounds = int(done[0][1])
            window = text[begin[0].end():stop[0].start()]
            console = [int(m[1]) for m in matches(h + r"soak ([0-9]+)", window)]
            require(console == list(range(1, rounds + 1)),
                    f"boot {boot}: virtio-console did not deliver all {rounds} soak messages in order")
            markers += [re.escape(begin[0][0]), g + f"HV-SOAK-TIMERS cpus={cpus}", re.escape(done[0][0])]
            counters = matches(hv + r"exit reasons vm=0 vcpu=(\d+)((?: \d+=(?:0x)?[0-9a-fA-F]+)+)", text)
            require([int(row[1]) for row in counters] == list(range(cpus)),
                    f"boot {boot}: missing or invalid vCPU exit histograms")
            hist = [{int(k): int(v, 16) for k, v in (pair.split("=") for pair in row[2].split())}
                    for row in counters]
            require(all(row.get(3, 0) + row.get(4, 0) > 0 and row.get(7, 0) + row.get(12, 0) > 0
                        for row in hist),
                    f"boot {boot}: a Linux vCPU did not report both MSR and host preemption exits")
            require(sum(sum(row.values()) for row in hist) == int(stop[0][2], 16),
                    f"boot {boot}: VM total differs from its vCPU exit counts")
        if msi == "1":
            markers.append(g + r"HV-MSIX-OK entry=\d+ apic=\d+ vector=\d+")
        if image:
            markers += [g + ("HV-DISK-WRITTEN" if boot == 1 else "HV-DISK-PERSIST-OK")]
        if boot == 1:
            markers += [g + "HV-DMESG-BEGIN", g + "HV-DMESG-END"]
        drain = g + r"HV-CONSOLE-DRAIN \[hv-sync\]"
        if not final:
            markers += [g + f"HV-REBOOTING from boot {boot}"]
        if generated_initrd:
            require(len(matches(drain, text)) == (3 if final else 2),
                    f"boot {boot}: missing or duplicate serial drain prompt")
            markers = [drain] + markers + [drain]
        if final:
            markers += [g + "HV-SHELL-START", g + "HVSHELL-42", g + "HV-SHELL-DONE"]
            if generated_initrd:
                markers += [drain]
    ordered(text, boot, markers + ([halt, stopped, teardown] if final else [stopped, reboot]))

accounting = matches(teardown, log)
require(len(accounting) == instances and all(m[5] == "OK" and int(m[2]) + int(m[3]) + int(m[4]) >= int(m[1]) for m in accounting),
        "teardown did not return all free pages for each instance")
high = matches(hv + r"teardown: high chunks before=([0-9]+) after=([0-9]+)", log)
require(len(high) == instances and all(m[1] == m[2] for m in high),
        "teardown did not return all high RAM chunks for each instance")
backing = matches(hv + r"RAM high host chunks=([0-9]+)", log)
require(len(backing) == instances and (ram < 4096 or all(int(m[1]) > 0 for m in backing)),
        "missing RAM accounting or 4 GiB guest did not use high host memory")
for entries in zip(backing, high, accounting):
    for entry in entries:
        print(entry[0])
if bounds:
    with open(bounds, "rb") as f:
        f.seek(20479 * 512)
        require(f.read(512) == b"\x69" * 512, "valid prefix of rejected write modified the disk")
        require(f.read(512) == b"\x42" * 512, "out-of-bounds I/O modified the adjacent partition")
    print("host: final in-range sector and adjacent partition canary intact")
if image:
    require(matches(hv + "virtio-blk: scoped disk", log), "scoped persistent backend was not selected")
    with open(image, "rb") as f:
        f.seek((2048 + 8) * 512)  # GPT partition start + guest marker sector
        require(f.read(512) == b"fsc-persistent-disk-regression\n".ljust(512, b"\0"),
                "persistent marker missing or corrupt in host image")
        if hotplug == "1":
            for boot in range(1, boots + 1):
                require(f.read(512) == f"fsc-hotplug boot={boot}\n".encode().ljust(512, b"\0"),
                        f"boot {boot}: AP restart record missing or corrupt in host image")
            print(f"host: all {boots} AP restart records intact in image")
    print("host: persistent marker present in image")
PY
fi
printf 'rc=%s\n' "$rc" >"$W/result.txt"
echo "RESULT: $([[ $rc == 0 ]] && echo PASS || echo FAIL) mode=$MODE accel=$ACCEL dir=$W"
if [[ $rc == 0 && -z ${KEEP:-} ]]; then
    rm -f "$W/esp/EFI/BOOT/BOOTX64.EFI"
    rmdir "$W/esp/EFI/BOOT" "$W/esp/EFI" "$W/esp" 2>/dev/null || true
    [[ -z $GENERATED_INITRD ]] || rm -f "$GENERATED_INITRD"
fi
exit "$rc"
