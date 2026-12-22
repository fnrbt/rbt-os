#!/usr/bin/env bash
# Use a new absolute WORKDIR for each headless run.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../../.." && pwd)
cd "$ROOT"
: "${B_PIN_DIR:?run under tools/build/b run}" "${VMLINUZ:?missing pinned Linux kernel}"
: "${WORKDIR:?set WORKDIR to a fresh absolute path}"
[[ $WORKDIR == /* ]] || { echo 'WORKDIR must be absolute' >&2; exit 2; }
mode=${1:-nested}
[[ $mode == oracle || $mode == nested ]] || { echo 'usage: run.sh [oracle|nested]' >&2; exit 2; }
source scripts/hostfiles.sh
W=$WORKDIR
mkdir -p "$W/modules"
export HV_MODULE_DIR=$W/modules HV_INIT_SCRIPT=$ROOT/harness/hv/focus/init.sh HV_TEST_SCRIPT=$W/guest
cc -static -O2 -Wall -Wextra -Werror harness/hv/focus/guest.c -o "$HV_TEST_SCRIPT"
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
bash harness/hv/mkinitrd.sh "$W/initrd.gz"
rm -r "$HV_MODULE_DIR"
rm "$HV_TEST_SCRIPT"
qemu=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
budget=${TIMEOUT:-80}
cmd=(python3 -I "$ROOT/harness/hv/focus/drive.py" "$mode" "$W" "$budget")
if [[ $mode == oracle ]]; then
    # The system QEMU is the independent stock device model. VNC listens
    # only on a private Unix socket; the script drives its real UI resize.
    B_VM_MEM=512 tools/build/b vm --kvm --weight 1 --max "$budget" --tag hv-focus-oracle -- \
        "${cmd[@]}" /usr/bin/qemu-system-x86_64 -machine q35,accel=kvm,i8042=off -cpu host \
        -nodefaults -m 512 -kernel "$VMLINUZ" -initrd "$W/initrd.gz" -net none \
        -device virtio-gpu-pci,xres=400,yres=300 -device virtio-keyboard-pci -device virtio-tablet-pci \
        -vnc unix:rfb.sock
else
    : "${B_PIN_EFI:?missing pinned EFI}"
    [[ ${MANAGERS:-2} == 1 || ${MANAGERS:-2} == 2 ]] || { echo 'MANAGERS must be 1 or 2' >&2; exit 2; }
    mkdir -p "$W/esp/EFI/BOOT"
    install -m 0644 "$B_PIN_EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
    disks=()
    for id in 0 1; do
        img=$W/disk$id.img
        truncate -s 16M "$img"
        sgdisk -o -n 1:2048:+8M -t 1:8300 -c 1:FSCVM-focus$id "$img" >/dev/null
        disks+=(-drive "file=$img,if=none,id=disk$id,format=raw" -device "nvme,serial=focus$id,drive=disk$id")
    done
    B_VM_MEM=2048 tools/build/b vm --kvm --weight 4 --max "$budget" --tag hv-focus-nested -- \
        "${cmd[@]}" "$qemu" -machine q35,accel=kvm -cpu host -m 2048 -smp 4 \
        -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
        -drive "format=raw,file=fat:rw:$W/esp" "${disks[@]}" \
        -vga none -device virtio-gpu-pci,xres=1600,yres=900 -net none \
        -fw_cfg name=opt/fsc/hv,string=linux -fw_cfg name=opt/fsc/hv/gpu,string=400x300 \
        -fw_cfg "name=opt/fsc/hv/managed,string=${MANAGERS:-2}" \
        -fw_cfg name=opt/fsc/hv/boots,string=2 \
        -fw_cfg name=opt/fsc/hv/disk,string=FSCVM-focus0 -fw_cfg name=opt/fsc/hv/disk2,string=FSCVM-focus1 \
        -fw_cfg name=opt/fsc/hv/ram-mib,string=256 -fw_cfg name=opt/fsc/hv/smp,string=2 \
        -fw_cfg "name=opt/fsc/hv/kernel,file=$VMLINUZ" -fw_cfg "name=opt/fsc/hv/initrd,file=$W/initrd.gz" \
        -fw_cfg 'name=opt/fsc/hv/cmdline,string=printk.time=0 loglevel=5 fbcon=map:9'
    rm "$W/disk0.img" "$W/disk1.img"
    rm -r "$W/esp"
fi
rm "$W/initrd.gz"
