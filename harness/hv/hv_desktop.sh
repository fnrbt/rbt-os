#!/usr/bin/env bash
# Headless acceptance by default. INTERACTIVE=1 instead serves only a local
# Unix VNC socket. Never open a window on the build machine.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
cd "$ROOT"
if [[ -z ${B_PIN_DIR:-} ]]; then
    export B_PINS='qemu efi nonative'
    exec tools/build/b run bash harness/hv/hv_desktop.sh
fi
source scripts/hostfiles.sh
: "${B_PIN_EFI:?missing pinned EFI}" "${VMLINUZ:?missing Linux kernel}"
W=${WORKDIR:-$ROOT/models/gpu/runs/hv-desktop-$$}
mkdir -p "$W/esp/EFI/BOOT"
W=$(realpath "$W")
cp "$B_PIN_EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
MEMORY=${MEMORY:-2560}
HOST_SMP=${HOST_SMP:-3}
PERSIST=${PERSIST:-1}
RECORD=${RECORD:-0}
INTERACTIVE=${INTERACTIVE:-0}
TIMEOUT=${TIMEOUT:-600}
initrd=${INITRD:-$W/desktop.cpio.gz}
opt=()
cmdline='loglevel=4'
if [[ $PERSIST = 1 ]]; then
    disk=${DESKTOP_DISK:-$W/root.img}
    if [[ -z ${DESKTOP_DISK:-} ]]; then
        bash harness/hv/mkdesktop.sh --root "$W/rootfs"
        bash harness/hv/desktop_disk.sh "$disk" "$W/rootfs"
    fi
    if [[ -z ${INITRD:-} ]]; then bash harness/hv/desktop_disk_initrd.sh "$initrd"; fi
    opt+=(-drive "file=$(realpath "$disk"),if=none,id=distro,format=raw,cache=writeback" -device nvme,serial=desktop,drive=distro
          -fw_cfg name=opt/fsc/hv/disk,string=FSCVM-desktop)
    cmdline+=' root=/dev/vda rw'
elif [[ -z ${INITRD:-} ]]; then
    bash harness/hv/mkdesktop.sh "$initrd"
fi
if [[ $RECORD = 1 ]]; then
    bash scripts/storage/mkimg.sh "$W/record.img" 512 jfs >/dev/null
    opt+=(-drive "file=$W/record.img,if=none,id=recording,format=raw" -device nvme,serial=recording,drive=recording
          -fw_cfg name=opt/fsc/record,string=1:12 -fw_cfg name=opt/fsc/record-wait,string=1)
fi
if [[ $INTERACTIVE = 1 ]]; then
    chmod 700 "$W"
    opt+=(-vnc unix:desktop.sock)
    echo "VNC Unix socket: $W/desktop.sock (type finish in the guest terminal to halt)"
fi
export PERSIST RECORD INTERACTIVE B_VM_MEM=$MEMORY
printf 'Desktop run: %s\n' "$W"
QEMU=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
B_KVM=0 tools/build/b vm --kvm --weight "$HOST_SMP" --tag 'hv desktop' -- \
    python3 -I harness/hv/desktop_session.py "$W" "$TIMEOUT" "$QEMU" \
    -machine q35 -enable-kvm -cpu host -m "$MEMORY" -smp "$HOST_SMP" \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" -drive "format=raw,file=fat:rw:$W/esp" \
    -display none -vga none -device virtio-gpu-pci,xres=1024,yres=768 -nic none \
    -monitor none -no-reboot -serial file:serial.log -qmp unix:qmp.sock,server=on,wait=off \
    -fw_cfg name=opt/fsc/hv,string=linux -fw_cfg "name=opt/fsc/hv/kernel,file=$VMLINUZ" \
    -fw_cfg "name=opt/fsc/hv/initrd,file=$(realpath "$initrd")" -fw_cfg "name=opt/fsc/hv/cmdline,string=$cmdline" \
    -fw_cfg name=opt/fsc/hv/gpu,string=800x600 -fw_cfg "name=opt/fsc/hv/smp,string=${GUEST_SMP:-2}" \
    -fw_cfg name=opt/fsc/hv/ram-mib,string=1024 -fw_cfg name=opt/fsc/hv/boots,string=2 "${opt[@]}"
if [[ $RECORD = 1 && $INTERACTIVE != 1 ]]; then
    python3 -I harness/hv/desktop_video.py "$W/record.img" "$W/record.ppm" "$W/video" --serial "$W/serial.log"
fi
