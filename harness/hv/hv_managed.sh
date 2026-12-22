#!/usr/bin/env bash
# Two independently wired managed Linux guests. Run under b with pinned inputs:
# WORKDIR=/writable/scratch B_PINS='efi qemu nonative' tools/build/b run bash harness/hv/hv_managed.sh
# The plain headless pair also writes per-boot records under network load,
# first with CPU 1 offline, then from that CPU after hotplug.
# MANAGED_STRESS=1 measures two idle vs active Linux guests, then resets
# live net queues and the disk PCI function on each boot (oracle or nested).
# DISK_IOMMU=vtd|amdvi runs the nested headless pair on disjoint partitions
# of one translated NVMe, with an Identify revoke/fault/remap before boot.
# HV_IDLE=0 requests polling instead of the default bounded L1 idle.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
cd "$ROOT"
: "${B_PIN_DIR:?run under tools/build/b run}"
mode=${1:-nested}
case "$mode" in
    oracle) ;;
    nested) : "${B_PIN_EFI:?missing pinned EFI}" ;;
    *) echo 'usage: hv_managed.sh [oracle|nested]' >&2; exit 2 ;;
esac
source scripts/hostfiles.sh
: "${VMLINUZ:?missing pinned Linux kernel}"
[[ ${MANAGERS:-2} =~ ^[12]$ ]] || { echo 'MANAGERS must be 1 or 2' >&2; exit 1; }
[[ ${PCI:-1} == 0 || ${PCI:-1} == 1 ]] || { echo 'PCI must be 0 or 1' >&2; exit 1; }
operator=()
case ${RBT_OPERATOR:-0} in
    0) ;;
    1)
        [[ -z ${LIMIT:-} ]] || { echo 'RBT operator requires two live guests' >&2; exit 2; }
        operator=(-fw_cfg name=opt/fsc/hv/rbt-operator,string=1) ;;
    *) echo 'RBT_OPERATOR must be 0 or 1' >&2; exit 2 ;;
esac
budget=()
case ${LIMIT:-} in
    cpu) budget=(-fw_cfg name=opt/fsc/hv/manager-cpus,string=2) ;;
    memory) budget=(-fw_cfg "name=opt/fsc/hv/manager-mib,string=${GUEST_RAM_MIB:-512}") ;;
    '') ;;
    *) echo 'LIMIT must be cpu or memory' >&2; exit 1 ;;
esac
if ((${#budget[@]})); then
    MANAGERS=1
    GRAPHICS=0
fi
agent=()
case ${AGENT13:-0} in
    0) ;;
    1)
        [[ -z ${LIMIT:-} ]] || { echo 'AGENT13 requires two live guests' >&2; exit 2; }
        agent=(-fw_cfg name=opt/fsc/hv/agent,string=1) ;;
    *) echo 'AGENT13 must be 0 or 1' >&2; exit 2 ;;
esac
lifecycle=()
life_script=
case ${MANAGED_LIFECYCLE:-0} in
    0) ;;
    1)
        if [[ -n ${LIMIT:-} || ${RBT_OPERATOR:-0} != 0 || ${GRAPHICS:-0} != 0 || ${HV_NET_GUESTS:-0} != 0 ||
              ${AGENT13:-0} != 0 || ${HOST_SMP:-2} != 2 ]]; then
            echo 'MANAGED_LIFECYCLE requires the headless dual-guest topology on two host CPUs' >&2
            exit 2
        fi
        HOST_SMP=2
        life_script="$ROOT/harness/hv/lifecycle/guest.sh"
        lifecycle=(-fw_cfg name=opt/fsc/hv/managed-lifecycle,string=1)
        ;;
    *) echo 'MANAGED_LIFECYCLE must be 0 or 1' >&2; exit 2 ;;
esac
xorg=${MANAGED_XORG:-0}
case $xorg in
    0) ;;
    1)
        if [[ ( $mode == oracle && ${AGENT13:-0} != 1 ) || ${MANAGERS:-2} != 2 || ${PCI:-1} != 0 ||
              -n ${LIMIT:-} || ${HV_COW:-0} != 0 ||
              ${HV_NET_GUESTS:-0} != 0 || ${MANAGED_LIFECYCLE:-0} != 0 ||
              ${RBT_OPERATOR:-0} != 0 || -n ${HV_DESKTOP_ROOT:-} ]]; then
            echo 'MANAGED_XORG requires the dual desktop profile (MANAGERS=2 PCI=0; oracle requires AGENT13=1)' >&2
            exit 2
        fi
        GRAPHICS=1
        GUEST_RAM_MIB=${GUEST_RAM_MIB:-768}
        MEMORY=${MEMORY:-4096}
        if [[ $mode == oracle ]]; then TIMEOUT=${TIMEOUT:-90}; fi
        ;;
    *) echo 'MANAGED_XORG must be 0 or 1' >&2; exit 2 ;;
esac
: "${WORKDIR:?set WORKDIR to a writable scratch directory}"
cow=${HV_COW:-0}
case $cow in
    0) ;;
    fresh|rollback)
        [[ -z ${LIMIT:-} ]] || { echo 'COW requires two live guests' >&2; exit 2; } ;;
    *) echo 'HV_COW must be 0, fresh or rollback' >&2; exit 2 ;;
esac
if [[ -n ${HV_DESKTOP_ROOT:-} ]]; then
    [[ $mode == nested && $cow != 0 && ${GRAPHICS:-0} == 1 && ${AGENT13:-0} == 1 &&
       $(stat -c %s "$HV_DESKTOP_ROOT") == 134217728 ]] || { echo 'expected managed Alpine desktop profile' >&2; exit 2; }
elif [[ $cow != 0 && (${MANAGED_LIFECYCLE:-0} != 0 || ${AGENT13:-0} != 0) ]]; then
    echo "COW needs its disk fixture" >&2; exit 2
fi
if [[ $mode == oracle && $cow == rollback ]]; then echo "Use HV_COW=fresh for the full stock Linux COW oracle" >&2; exit 2; fi
boots=2
nested_seconds=180
if [[ ${GRAPHICS:-0} == 0 && ${HV_NET_GUESTS:-0} == 0 &&
      ${#agent[@]} == 0 && ${#budget[@]} == 0 && ${#lifecycle[@]} == 0 ]]; then
    # The plain persistent-disk profile adds a forced cycle after the
    # ordinary reset. Keep the clipboard, graphics and crash profiles intact.
    boots=3
    nested_seconds=240
fi
export MANAGED_STRESS=${MANAGED_STRESS:-0}
case $MANAGED_STRESS in
    0) ;;
    1)
        if [[ $boots != 3 || $cow != 0 || ${PCI:-1} != 1 || -n ${HV_TEST_SCRIPT:-} ]]; then
            echo 'MANAGED_STRESS requires the headless PCI disk pair' >&2
            exit 2
        fi ;;
    *) echo 'MANAGED_STRESS must be 0 or 1' >&2; exit 2 ;;
esac
idle=()
case ${HV_IDLE:-} in
    '') ;;
    0|1)
        [[ $mode == nested ]] || { echo 'HV_IDLE requires nested mode' >&2; exit 2; }
        idle=(-fw_cfg "name=opt/fsc/hv/idle,string=$HV_IDLE") ;;
    *) echo 'HV_IDLE must be 0 or 1' >&2; exit 2 ;;
esac
iommu=${DISK_IOMMU:-}
if [[ -n $iommu ]]; then
    if [[ $mode != nested || $boots != 3 || $cow != 0 || ${MEMORY:-2048} != 2048 ]]; then
        echo 'DISK_IOMMU requires the headless nested disk pair and 2048 MiB L1' >&2
        exit 2
    fi
    case $iommu in
        vtd) unit=intel-iommu,caching-mode=on,intremap=off; label=VT-d
             events=(vtd_dmar_translate vtd_dmar_fault vtd_fault_disabled) ;;
        amdvi) unit=amd-iommu,dma-remap=on,intremap=off; label=AMD-Vi
               events=(amdvi_translation_result amdvi_iotlb_hit amdvi_page_fault amdvi_invalid_dte
                       amdvi_mode_invalid amdvi_dte_get_fail) ;;
        *) echo 'DISK_IOMMU must be vtd or amdvi' >&2; exit 2 ;;
    esac
fi
mkdir -p "$WORKDIR"
W=$(cd "$WORKDIR" && pwd)
if [[ $mode == oracle && ${2:-} != --vm ]]; then
    oracle_vm=(--mem 1536 --max "${TIMEOUT:-120}")
    if ((xorg)); then oracle_vm=(--mem 2048 --weight 4 --max "$TIMEOUT")
    elif ((${#agent[@]})); then oracle_vm=(--mem 1024 --weight 4 --max "${TIMEOUT:-45}")
    fi
    if ((${#lifecycle[@]})); then oracle_vm=(--mem 1024 --max 90); fi
    exec "$ROOT/tools/build/b" vm --kvm "${oracle_vm[@]}" --tag hv-managed-oracle -- \
        env WORKDIR="$W" bash "$0" oracle --vm
fi
if [[ $mode == nested ]]; then
    mkdir -p "$W/esp/EFI/BOOT"
    install -m 0644 "$B_PIN_EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
fi
if [[ ${GRAPHICS:-0} == 1 && $xorg == 0 ]]; then
    export HV_MODULE_DIR="$W/video"
    mkdir -p "$HV_MODULE_DIR"
    for module in virtio_gpu virtio_input; do
        modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends "$module"
    done | awk '$1 == "insmod" && !seen[$2]++ {print $2}' >"$W/dependencies"
    while IFS= read -r path; do
        name=${path##*/}; name=${name%%.ko*}.ko
        case "$path" in
            *.zst) zstd -qdc "$path" >"$HV_MODULE_DIR/$name" ;;
            *.xz) xz -dc "$path" >"$HV_MODULE_DIR/$name" ;;
            *.ko) cp "$path" "$HV_MODULE_DIR/$name" ;;
            *) exit 1 ;;
        esac
        echo "$name"
    done <"$W/dependencies" >"$HV_MODULE_DIR/load"
fi
network=()
if [[ ${HV_NET_GUESTS:-0} == 2 ]]; then
    export HV_TEST_SCRIPT="$ROOT/harness/hv/hvtest_net.sh"
    network=(-fw_cfg name=opt/fsc/hv/nettest,string=2)
fi
if ((MANAGED_STRESS)); then
    export HV_RESET_PROBE=$W/pci-reset HV_TEST_SCRIPT=$ROOT/harness/hv/hvtest_virtio.sh
    TMPDIR=$W cc -static -O2 -Wall -Wextra -Werror harness/hv/pci_reset.c -o "$HV_RESET_PROBE"
    export HV_WAKE_PROBE=$W/wake
    TMPDIR=$W cc -static -O2 -Wall -Wextra -Werror harness/hv/wake.c -o "$HV_WAKE_PROBE"
fi
agent_bin= agent_app=
if ((${#agent[@]})) && ((!xorg)); then
    agent_bin=$W/agent13
    agent_app=$W/agent13-app
    cc -static -O2 -Wall -Wextra -Werror harness/hv/agent13/agent.c -o "$agent_bin"
    cc -static -O2 -Wall -Wextra -Werror harness/hv/agent13/app.c -o "$agent_app"
fi
if ((xorg)); then
    image=--managed
    if ((${#agent[@]})); then
        if [[ $mode == oracle ]]; then image=--managed-agent-oracle
        else image=--managed-agent
        fi
    fi
    TMPDIR="$W" bash harness/hv/mkdesktop.sh "$image" "$W/initrd.gz"
else
    HV_INIT_SCRIPT="$ROOT/harness/hv/managed_init.sh" HV_AGENT13_BIN="$agent_bin" HV_AGENT13_APP="$agent_app" \
        HV_LIFECYCLE_SCRIPT="$life_script" bash harness/hv/mkinitrd.sh "$W/initrd.gz"
fi
if [[ -n $agent_bin ]]; then rm -f -- "$agent_bin" "$agent_app"; fi
if ((MANAGED_STRESS)); then rm -f -- "$HV_RESET_PROBE" "$HV_WAKE_PROBE"; fi
cow_flags=() cow_drive=() cow_check=()
disks=(-drive "file=$W/disk0.img,if=none,id=disk0,format=raw,cache=writeback" -device nvme,serial=managed0,drive=disk0
       -drive "file=$W/disk1.img,if=none,id=disk1,format=raw,cache=writeback" -device nvme,serial=managed1,drive=disk1)
if [[ $cow == 0 ]]; then
    if [[ -n $iommu ]]; then
        # The storage composer admits one NVMe requester. Keep a 1 MiB
        # gap between the two grants and verify it offline after shutdown.
        img=$W/managed.img
        truncate -s 0 "$img"
        truncate -s 20M "$img"
        sgdisk -o -n 1:2048:+8M -t 1:8300 -c 1:FSCVM-managed0 \
            -n 2:20480:+8M -t 2:8300 -c 2:FSCVM-managed1 "$img" >/dev/null
        dd if=/dev/urandom of="$img" bs=1M count=1 seek=9 conv=notrunc status=none
        dd if="$img" bs=1M skip=9 count=1 status=none | sha256sum >"$W/gap.sha256"
        printf '%s\n' "${events[@]}" pci_nvme_map_prp >"$W/events"
        disks=(-drive "file=$img,if=none,id=disk0,format=raw,cache=writeback"
               -device nvme,serial=managed,drive=disk0,bus=pcie.0,addr=06.0 -device "$unit"
               -fw_cfg "name=opt/fsc/iommu,string=$iommu" -fw_cfg name=opt/fsc/iommu-test,string=1
               -trace "events=$W/events,file=$W/dma.trace")
    fi
    for id in 0 1; do
        start=2048
        if [[ -n $iommu ]]; then
            if [[ $id == 1 ]]; then start=20480; fi
        else
            img=$W/disk$id.img
            truncate -s 16M "$img"
            sgdisk -o -n 1:2048:+8M -t 1:8300 -c 1:FSCVM-managed$id "$img" >/dev/null
        fi
        printf 'FSC-MANAGED %s 0\n' "$id" | dd of="$img" bs=512 seek=$((start+8)) count=1 conv=sync,notrunc status=none
    done
else
    if [[ $cow == fresh ]]; then
        (set -o noclobber; : >"$W/cow.raw")
        if [[ -n ${HV_DESKTOP_ROOT:-} ]]; then
            # Leave sector 8 outside the Linux filesystem for monotonic
            # progress. A DOS partition table occupies only sector zero.
            truncate -s 129M "$W/cow.raw"
            printf 'label: dos\nstart=2048, size=262144, type=83\n' | sfdisk --quiet "$W/cow.raw"
            dd if="$HV_DESKTOP_ROOT" of="$W/cow.raw" bs=1M seek=1 conv=sparse,notrunc status=none
        else
            truncate -s 8M "$W/cow.raw"
        fi
        printf 'FSC-MANAGED base 0\n' | dd of="$W/cow.raw" bs=512 seek=8 count=1 conv=sync,notrunc status=none
        sha256sum "$W/cow.raw" >"$W/cow.raw.sha256"
        if [[ $mode == nested ]]; then
            python3 -I scripts/hv_cow_image.py create "$W/cow.raw" "$W"
            sha256sum "$W/cow-base.img" >"$W/cow-base.sha256"
        fi
    else
        sha256sum --check "$W/cow-base.sha256"
        for id in 0 1; do
            python3 -I scripts/hv_cow_image.py sector "$W/cow-base.img" "$W/disk$id.img" 8 >"$W/cow-before$id"
        done
        cow_flags+=(-fw_cfg name=opt/fsc/hv/cow-rollback,string=1)
    fi
    cow_flags+=(-fw_cfg name=opt/fsc/hv/cow-base,string=FSCVM-cow-base)
    cow_drive=(-drive "file=$W/cow-base.img,if=none,id=cowbase,format=raw,readonly=on"
               -device nvme,serial=cowbase,drive=cowbase)
fi
qemu=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
if [[ $mode == oracle ]]; then
    if ((${#lifecycle[@]})); then
        python3 -I harness/hv/lifecycle/measure.py oracle "$W" "$qemu" "$(sock_dir "$W")"
        [[ ${KEEP:-0} == 1 ]] || rm -f "$W/disk0.img" "$W/disk1.img" "$W/initrd.gz"
        exit 0
    fi
    if ((${#agent[@]})); then
        agent_oracle=()
        if ((xorg)); then agent_oracle=(desktop); fi
        python3 -I harness/hv/agent13/oracle.py "$qemu" "$VMLINUZ" "$W" "$(sock_dir "$W")" "${TIMEOUT:-45}" "${agent_oracle[@]}"
        [[ ${KEEP:-0} == 1 ]] || rm -f "$W/disk0.img" "$W/disk1.img" "$W/initrd.gz"
        echo "PASS: stock Linux agent13 on both managed guests ($W)"
        exit 0
    fi
    python3 -IB harness/hv/managed_oracle.py "$qemu" "$VMLINUZ" "$W" "$cow" "${TIMEOUT:-120}" "$boots"
    if [[ $cow == fresh ]]; then sha256sum --check "$W/cow.raw.sha256"; fi
    if [[ ${KEEP:-0} != 1 ]]; then
        rm -f "$W/disk0.img" "$W/disk1.img" "$W/initrd.gz" "$W/cow.raw" "$W/oracle0.qcow2" "$W/oracle1.qcow2"
    fi
    echo "PASS: stock Linux managed payload ($W)"
    exit 0
fi
log=$W/serial.log
if [[ $cow != 0 ]]; then log=$W/serial.cow-$cow.log; fi
pci=() graphics=() display=(-vga none) cmdline='printk.time=0 loglevel=5 hvnetprobe=1'
if [[ $boots == 3 && $cow == 0 ]]; then cmdline+=' hvmanagedio=1'; fi
if ((${#agent[@]})); then cmdline+=' hvagent13=1'; fi
if ((${#lifecycle[@]})); then cmdline+=' panic=1 reboot=triple'; fi
if [[ $cow != 0 ]]; then cmdline+=' hvcow=1'; fi
if [[ -n ${HV_DESKTOP_ROOT:-} ]]; then cmdline+=' hvalpine=1'; fi
if [[ ${PCI:-1} == 1 ]]; then
    pci=(-fw_cfg name=opt/fsc/hv/pci,string=1)
    cmdline+=' hvpower=1'
fi
memory=${MEMORY:-2048}
if [[ ${GRAPHICS:-0} == 1 ]]; then
    memory=${MEMORY:-3072}
    graphics=(-fw_cfg name=opt/fsc/hv/gpu,string=400x300)
    display=(-vga none -device virtio-gpu-pci,xres=1600,yres=900)
    if ((xorg)); then
        cmdline+=' hvmanagedx=1 fbcon=map:9'
    else
        cmdline+=' hvgraphics=1 fbcon=nodefer'
    fi
elif [[ ${GRAPHICS:-0} != 0 ]]; then
    echo 'GRAPHICS must be 0 or 1' >&2; exit 1
fi
runner=("$ROOT/tools/build/b" vm --kvm --max "${TIMEOUT:-$nested_seconds}" --tag hv-managed --)
command=("$qemu" -machine q35,accel=kvm -cpu host -m "$memory" -smp "${HOST_SMP:-4}" \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" \
    "${disks[@]}" "${cow_drive[@]}" "${cow_flags[@]}" "${idle[@]}" \
    -display none "${display[@]}" -net none -monitor none -no-reboot \
    -fw_cfg name=opt/fsc/hv,string=linux \
    -fw_cfg "name=opt/fsc/hv/managed,string=${MANAGERS:-2}" \
    -fw_cfg name=opt/fsc/hv/smp,string=2 \
    -fw_cfg "name=opt/fsc/hv/boots,string=$boots" \
    -fw_cfg "name=opt/fsc/hv/ram-mib,string=${GUEST_RAM_MIB:-512}" \
    "${pci[@]}" "${graphics[@]}" "${budget[@]}" "${network[@]}" "${operator[@]}" "${agent[@]}" "${lifecycle[@]}" \
    -fw_cfg name=opt/fsc/hv/disk,string=FSCVM-managed0 \
    -fw_cfg name=opt/fsc/hv/disk2,string=FSCVM-managed1 \
    -fw_cfg "name=opt/fsc/hv/kernel,file=$VMLINUZ" \
    -fw_cfg "name=opt/fsc/hv/initrd,file=$W/initrd.gz" \
    -fw_cfg "name=opt/fsc/hv/cmdline,string=$cmdline")
if ((xorg)); then
    B_VM_MEM=$memory "${runner[@]}" python3 -I "$ROOT/harness/hv/focus/xorg.py" \
        "$W" "${TIMEOUT:-$nested_seconds}" "${command[@]}"
else
    sock="$(sock_dir "$W")/qmp.sock"
    if ((MANAGED_STRESS)); then command+=(-pidfile "$W/qemu.pid"); fi
    : >"$log"
    B_VM_MEM=$memory "${runner[@]}" "${command[@]}" -serial "file:$log" \
        -qmp "unix:$sock,server=on,wait=off" >"$W/qemu.out" 2>&1 &
    qpid=$!
    trap 'kill "$qpid" 2>/dev/null || true; wait "$qpid" 2>/dev/null || true' EXIT
    export QMP_PID=$qpid
    if ((MANAGED_STRESS)); then
        python3 -IB harness/hv/managed_cost.py "$W" "${TIMEOUT:-$nested_seconds}"
    fi
    steps=()
    if [[ ${GRAPHICS:-0} == 1 ]]; then
        steps+=("wait:(?m)^\\[MANAGER\\] (ready both|FAIL)|HV-MANAGED-FAIL:${TIMEOUT:-$nested_seconds}" sleep:2 shot:both
                "wait:(?m)^\\[MANAGER\\] (destroyed 0|FAIL)|HV-MANAGED-FAIL:${TIMEOUT:-$nested_seconds}" sleep:2 shot:survivor)
    fi
    steps+=("wait:(?m)^\\[MANAGER\\] (PASS|FAIL)|HV-MANAGED-FAIL:${TIMEOUT:-$nested_seconds}" quit)
    if ! python3 -I scripts/qmp_drive.py "$sock" "$log" "$W" "${steps[@]}"; then
        tail -n 80 "$log"
        tail -n 20 "$W/qemu.out"
        exit 1
    fi
    wait "$qpid"
    trap - EXIT
fi
if ((${#budget[@]})); then
    grep -aF '[MANAGER] overcommit denied, budget recovered' "$log"
    grep -aF '[MANAGER] PASS' "$log"
    if grep -aF '[HV] guest start' "$log"; then exit 1; fi
else
    disk0=$W/disk0.img disk1=$W/disk1.img
    if [[ ${HV_IDLE:-1} == 1 ]]; then
        grep -aF '[HV] bounded LAPIC idle enabled' "$log"
    elif grep -aF '[HV] bounded LAPIC idle enabled' "$log"; then
        echo 'HV_IDLE=0 did not disable bounded idle' >&2; exit 1
    fi
    if [[ -n $iommu ]]; then
        for marker in "$label translated NVMe" 'revoked write blocked' 'remap verified' 'payload unmapped'; do
            grep -aF "[IOMMU] $marker" "$log"
        done
        python3 -I scripts/storage/verify_dma.py "$iommu" "$W/dma.trace" "$memory"
        disk0=$W/managed.img disk1=$W/managed.img
        dd if="$disk0" bs=1M skip=9 count=1 status=none | sha256sum -c "$W/gap.sha256"
        cow_check=(shared-nvme)
    fi
    if [[ $cow != 0 ]]; then
        sha256sum --check "$W/cow-base.sha256"
        for id in 0 1; do
            python3 -I scripts/hv_cow_image.py sector "$W/cow-base.img" "$W/disk$id.img" 8 >"$W/cow-after$id"
        done
        disk0=$W/cow-after0 disk1=$W/cow-after1
        cow_check=("$cow")
        if [[ $cow == rollback ]]; then cow_check+=("$W/cow-before0" "$W/cow-before1"); fi
    fi
    if ((${#lifecycle[@]})); then cow_check=(lifecycle); fi
    python3 -I harness/hv/managed_check.py "$log" "$disk0" "$disk1" "${MANAGERS:-2}" "${PCI:-1}" "$boots" "${cow_check[@]}"
    if ((${#lifecycle[@]})); then
        python3 -I harness/hv/lifecycle/measure.py nested "$log"
    fi
    if [[ ${RBT_OPERATOR:-0} == 1 ]]; then
        grep -aF '[MANAGER] RBT ring3 operator: pause/resume, denied peer, destroy and enumeration PASS' "$log"
    fi
fi
if ((${#agent[@]})); then
    if grep -aE '^\[HV-AGENT\] guest=[01] FAIL' "$log"; then exit 1; fi
    for id in 0 1; do
        passes=$(tr -d '\r' < "$log" | grep -acxF "[HV-AGENT] guest=$id PASS" || true)
        if ((passes != 2 - id)); then
            echo "FAIL: missing agent13 proof for guest $id ($passes passes)" >&2
            exit 1
        fi
    done
    if [[ ${RBT_OPERATOR:-0} == 1 ]]; then
        grep -aF '[MANAGER] RBT ring3 operator: app start/status/stop, denied peer PASS' "$log"
    fi
fi
if [[ ${GRAPHICS:-0} == 1 && $xorg == 0 ]]; then
    python3 -I harness/hv/managed_display_check.py "$W/both.ppm" "$W/survivor.ppm"
    if [[ -n ${HV_DESKTOP_ROOT:-} ]]; then
        grep -aF 'HV-ALPINE guest=0 previous=0' "$log"
        grep -aF 'HV-ALPINE guest=0 previous=1' "$log"
        if [[ $cow == fresh ]]; then prior=0; else prior=1; fi
        grep -aF "HV-ALPINE guest=1 previous=$prior" "$log"
    fi
fi
if [[ ${KEEP:-0} != 1 ]]; then
    if [[ -n $iommu ]]; then rm -f "$W/managed.img"
    elif [[ $cow == 0 ]]; then rm -f "$W/disk0.img" "$W/disk1.img"; fi
    rm -f "$W/initrd.gz"
    rm -rf "$W/esp"
fi
echo "PASS: managed guest scenario ${LIMIT:-dual Linux} ($W)"
