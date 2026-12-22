#!/usr/bin/env bash
# Linux oracle first, then the same root test nested under FSC:
# B_PINS='qemu efi nonative' tools/build/b run bash harness/hv/desktop_disk_run.sh oracle
# B_PINS='qemu efi nonative' tools/build/b run bash harness/hv/desktop_disk_run.sh nested
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
cd "$ROOT"
mode=${1:-nested}
case $mode in
    oracle) memory=512 ;;
    nested) memory=2048 ;;
    *) echo "usage: $0 [oracle|nested]" >&2; exit 2 ;;
esac
: "${B_PIN_DIR:?use tools/build/b run}"
if [[ ${2:-} != --vm ]]; then
    parent=${WORKDIR:-$ROOT/models/gpu/runs}
    mkdir -p "$parent"
    work=$(mktemp -d "$(realpath "$parent")/desktop-root-$mode.XXXXXXXX")
    echo "Desktop root $mode artifacts: $work"
    exec tools/build/b vm --kvm --mem "$memory" --tag "desktop-root-$mode" -- \
        bash harness/hv/desktop_disk_run.sh "$mode" --vm "$work"
fi
source scripts/hostfiles.sh
w=$3
qemu=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $qemu && -s ${VMLINUZ:?missing pinned Linux kernel} && -x ${BUSYBOX:?missing pinned BusyBox} ]]
stage=$w/root
image=$w/desktop.img
initrd=$w/initrd.cpio.gz
partition=$w/root.ext4
vm=
stop_vm() {
    kill "$vm" 2>/dev/null || true
    wait "$vm" 2>/dev/null || true
    vm=
}
cleanup() {
    if [[ -n $vm ]]; then stop_vm; fi
    rm -rf -- "$stage" "$w/esp"
    rm -f -- "$image" "$initrd" "$partition"
}
trap cleanup EXIT
mkdir -p "$stage"/{bin,sbin,dev,proc,sys,var/lib}
cp "$BUSYBOX" "$stage/bin/busybox"
install -m 0755 harness/hv/desktop_disk_proof.sh "$stage/sbin/init"
bash harness/hv/desktop_disk.sh "$image" "$stage"
bash harness/hv/desktop_disk_initrd.sh "$initrd"
rm -r "$stage"
geometry=$(sfdisk --json "$image" | python3 -I -c '
import json, sys
table = json.load(sys.stdin)["partitiontable"]
part, = table["partitions"]
assert table["label"] == "gpt" and table["sectorsize"] == 512
assert part["name"] == "FSCVM-desktop"
print(part["start"] * 512, part["size"] * 512)
')
read -r offset length <<< "$geometry"
nonce=$(< /proc/sys/kernel/random/uuid)
cmdline="root=/dev/vda hvroot_nonce=$nonce"
run=(timeout --kill-after=2 "${TIMEOUT:-75}" "$qemu" -machine q35,accel=kvm -cpu host
     -m "$memory" -smp 1 -display none -nodefaults -monitor none -no-reboot)

if [[ $mode == oracle ]]; then
    for boot in 1 2; do
        serial=$w/boot-$boot.log
        "${run[@]}" -serial "file:$serial" \
            -blockdev "driver=file,node-name=desktop_file,filename=$image" \
            -blockdev "driver=raw,file=desktop_file,offset=$offset,size=$length,node-name=desktop_root" \
            -device virtio-blk-pci,drive=desktop_root \
            -kernel "$VMLINUZ" -initrd "$initrd" \
            -append "console=ttyS0 rdinit=/init panic=-1 $cmdline hvboot=$boot hvroot_oracle=1" \
            >"$w/qemu-$boot.out" 2>&1
        if [[ $boot == 1 ]]; then marker='WRITTEN boot=1'; else marker='PERSISTED boot=2'; fi
        grep -aF "HV-DESKTOP-ROOT-$marker" "$serial"
        ! grep -aiE 'Kernel panic|EXT4-fs error|HV-DESKTOP-ROOT-FAIL' "$serial" || exit 1
    done
else
    : "${B_PIN_EFI:?missing pinned EFI}"
    mkdir -p "$w/esp/EFI/BOOT"
    cp "$B_PIN_EFI" "$w/esp/EFI/BOOT/BOOTX64.EFI"
    serial=$w/serial.log
    : >"$serial"
    "${run[@]}" -serial "file:$serial" \
        -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
        -drive "format=raw,file=fat:rw:$w/esp" \
        -drive "file=$image,if=none,id=desktop,format=raw,cache=writeback" \
        -device nvme,serial=desktop-root,drive=desktop \
        -fw_cfg name=opt/fsc/hv,string=linux \
        -fw_cfg name=opt/fsc/hv/boots,string=2 \
        -fw_cfg name=opt/fsc/hv/disk,string=FSCVM-desktop \
        -fw_cfg "name=opt/fsc/hv/kernel,file=$VMLINUZ" \
        -fw_cfg "name=opt/fsc/hv/initrd,file=$initrd" \
        -fw_cfg "name=opt/fsc/hv/cmdline,string=$cmdline" >"$w/qemu.out" 2>&1 &
    vm=$!
    bad='Kernel panic|EXT4-fs error|HV-DESKTOP-ROOT-FAIL|\[PANIC\]|\[HV\] stop:|\[HV\] teardown: .* LEAK'
    grep -aiE -m1 "^\[HV\] teardown: free pages .* OK|$bad" \
        < <(tail --pid="$vm" -n +1 -Fs .1 "$serial") || true
    stop_vm
    ! grep -aiE "$bad" "$serial" || exit 1
    python3 -I - "$serial" <<'PY'
import re
import sys
from pathlib import Path

hv = r"\[HV\] "
guest = r"\[G0\] (?:\[ *[0-9.]+\] )?HV-DESKTOP-ROOT-"
want = [hv + r"guest start, RAM .* boot 1 free pages=\d+",
        guest + "WRITTEN boot=1", hv + "guest reboot",
        hv + r"guest start, RAM .* boot 2 free pages=\d+",
        guest + "PERSISTED boot=2",
        hv + r"guest halted with interrupts off \(power off\)",
        hv + r"teardown: free pages .* OK"]
patterns = [re.compile(p) for p in want]
seen = []
for line in Path(sys.argv[1]).read_text(errors="replace").splitlines():
    for i, p in enumerate(patterns):
        if p.fullmatch(line):
            seen.append(i)
            print(line)
if seen != list(range(len(want))):
    sys.exit(f"FAIL: expected {want} once each in order; saw indexes {seen}")
PY
fi

# QEMU is stopped. Read the actual outer disk's selected partition offline,
# checking both ext4 integrity and the exact bytes written on guest boot two.
dd if="$image" of="$partition" bs=1M iflag=skip_bytes,count_bytes \
    skip="$offset" count="$length" conv=sparse status=none
e2fsck -fn "$partition"
printf '%s:2\n' "$nonce" | cmp - <(debugfs -R 'cat /var/lib/fsc-root-proof' "$partition")
echo "PASS: $mode ext4 root switch, reboot persistence, offline image check ($w)"
