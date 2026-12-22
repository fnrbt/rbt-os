#!/usr/bin/env bash
# Run with tools/build/b run; IMAGE is a fresh image from build.sh.
set -euo pipefail
[[ $# == 2 || ( $# == 4 && $3 == --vm ) ]] || { echo "usage: $0 oracle|nested IMAGE" >&2; exit 2; }
mode=$1
case $mode in oracle) memory=512 ;; nested) memory=2048 ;; *) exit 2 ;; esac
root=$(cd "$(dirname "$0")/../../.." && pwd)
cd "$root"
: "${B_PIN_DIR:?run through tools/build/b run}" "${TMPDIR:?set absolute TMPDIR}"
image=$(realpath -e -- "$2")
[[ $(stat -c %s "$image") == 134217728 ]] || { echo 'expected 128 MiB raw ext4 image' >&2; exit 1; }
if [[ $# == 2 ]]; then
    w=$(mktemp -d "$TMPDIR/distro-$mode.XXXXXXXX")
    echo "distro $mode logs: $w"
    exec tools/build/b vm --kvm --mem "$memory" --tag "distro-$mode" -- bash harness/hv/distro/run.sh "$mode" "$image" --vm "$w"
fi
w=$4
source scripts/hostfiles.sh
: "${VMLINUZ:?missing pinned Linux kernel}" "${BUSYBOX:?missing pinned BusyBox}"
qemu=${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $qemu && -s $VMLINUZ && -x $BUSYBOX ]]
trap 'rm -f -- "$w/disk.img" "$w/initrd.cpio.gz" "$w/root.ext4"; rm -rf -- "$w/esp"' EXIT
bash harness/hv/desktop_disk_initrd.sh "$w/initrd.cpio.gz"
run=(timeout --kill-after=2 "${TIMEOUT:-120}" "$qemu" -machine q35,accel=kvm -cpu host -m "$memory" -smp 1 -display none -nodefaults -monitor none -no-reboot)
cmdline='root=/dev/vda'
if [[ $mode == oracle ]]; then
    cp --reflink=auto "$image" "$w/root.ext4"
    for boot in 1 2; do
        "${run[@]}" -serial "file:$w/boot-$boot.log" \
            -drive "file=$w/root.ext4,if=none,id=disk,format=raw" -device virtio-blk-pci,drive=disk \
            -kernel "$VMLINUZ" -initrd "$w/initrd.cpio.gz" \
            -append "console=ttyS0 rdinit=/init panic=-1 $cmdline hvboot=$boot" >"$w/qemu-$boot.log" 2>&1
        if [[ $boot == 1 ]]; then marker=INSTALLED; else marker=PERSISTED; fi
        grep -aF "HV-DISTRO-$marker boot=$boot" "$w/boot-$boot.log"
        ! grep -aiE 'Kernel panic|EXT4-fs error|HV-DISTRO-FAIL|HV-DESKTOP-ROOT-FAIL' "$w/boot-$boot.log"
    done
    e2fsck -fn "$w/root.ext4"
    printf 'alpine-tree-2.2.1\n' | cmp - <(debugfs -R 'cat /var/lib/fsc/installed' "$w/root.ext4" 2>/dev/null)
else
    : "${B_PIN_EFI:?missing pinned EFI}"
    truncate -s 130M "$w/disk.img"
    sgdisk -o -n 1:2048:+128M -t 1:8300 -c 1:FSCVM-distro "$w/disk.img" >/dev/null
    dd if="$image" of="$w/disk.img" bs=1M seek=1 conv=notrunc,sparse status=none
    mkdir -p "$w/esp/EFI/BOOT"
    cp "$B_PIN_EFI" "$w/esp/EFI/BOOT/BOOTX64.EFI"
    serial=$w/serial.log
    : > "$serial"
    "${run[@]}" -serial "file:$serial" -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
        -drive "format=raw,file=fat:rw:$w/esp" \
        -drive "file=$w/disk.img,if=none,id=distro,format=raw,cache=writeback" -device nvme,serial=distro,drive=distro \
        -fw_cfg name=opt/fsc/hv,string=linux -fw_cfg name=opt/fsc/hv/boots,string=2 \
        -fw_cfg name=opt/fsc/hv/disk,string=FSCVM-distro \
        -fw_cfg "name=opt/fsc/hv/kernel,file=$VMLINUZ" -fw_cfg "name=opt/fsc/hv/initrd,file=$w/initrd.cpio.gz" \
        -fw_cfg "name=opt/fsc/hv/cmdline,string=$cmdline" >"$w/qemu.log" 2>&1 &
    vm=$!
    trap 'kill "$vm" 2>/dev/null || :; wait "$vm" 2>/dev/null || :; rm -f -- "$w/disk.img" "$w/initrd.cpio.gz" "$w/root.ext4"; rm -rf -- "$w/esp"' EXIT
    grep -aiE -m1 '\[HV\] teardown: free pages .* OK|Kernel panic|EXT4-fs error|HV-DISTRO-FAIL|HV-DESKTOP-ROOT-FAIL|\[PANIC\]|\[HV\] stop:' < <(tail --pid="$vm" -n +1 -Fs .1 "$serial") || true
    kill "$vm" 2>/dev/null || :; wait "$vm" 2>/dev/null || :
    ! grep -aiE 'Kernel panic|EXT4-fs error|HV-DISTRO-FAIL|HV-DESKTOP-ROOT-FAIL|\[PANIC\]|\[HV\] stop:|\[HV\] teardown: .* LEAK' "$serial"
    grep -aF 'HV-DISTRO-INSTALLED boot=1' "$serial"
    grep -aF 'HV-DISTRO-PERSISTED boot=2' "$serial"
    grep -aE '\[HV\] teardown: free pages .* OK' "$serial"
    dd if="$w/disk.img" of="$w/root.ext4" bs=1M skip=1 count=128 conv=sparse status=none
    e2fsck -fn "$w/root.ext4"
    printf 'alpine-tree-2.2.1\n' | cmp - <(debugfs -R 'cat /var/lib/fsc/installed' "$w/root.ext4" 2>/dev/null)
fi
echo "PASS: $mode Alpine local package installation and reboot persistence"
