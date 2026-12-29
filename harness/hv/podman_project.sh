#!/usr/bin/env bash
# EFI=... INITRD=... bash harness/hv/podman_project.sh
# Use mk_podman_initrd.sh and the matching Ubuntu kernel; needs KVM, OVMF,
# Pillow and English Tesseract. No disk or network is delegated to System Linux.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
source "$here/../../scripts/hostfiles.sh"
kernel=$(realpath "${KERNEL:-${VMLINUZ:-/boot/vmlinuz-$KVER}}")
initrd=$(realpath "${INITRD:?set INITRD to the SDK guest initrd}")
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/esp/EFI/BOOT"
cp "${EFI:?set EFI to the desktop EFI}" "$work/esp/EFI/BOOT/BOOTX64.EFI"
cp "$OVMF_VARS" "$work/vars.fd"
python3 -B "$here/../../scripts/mk_font_pack.py" --desktop "$work/fonts.rbtf"
python3 -B "$here/podman_project.py" "$work" "${TIMEOUT:-90}" "${QEMU_BIN:-qemu-system-x86_64}" \
    -machine q35,accel=kvm -cpu host -m 7168 -smp 4 -nic none -display none -no-reboot \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive if=pflash,format=raw,file=vars.fd -drive format=raw,file=fat:rw:esp \
    -serial file:serial.log -monitor none -qmp unix:qmp.sock,server=on,wait=off \
    -fw_cfg name=opt/rbt-os/desktop-home,string=1 -fw_cfg name=opt/fsc/start-profile,string=development-c \
    -fw_cfg name=opt/fsc/fonts,file=fonts.rbtf \
    -fw_cfg name=opt/fsc/hv,string=linux -fw_cfg name=opt/fsc/hv/linux-kind,string=1 \
    -fw_cfg name=opt/fsc/hv/ram-mib,string=3072 -fw_cfg "name=opt/fsc/hv/kernel,file=${kernel//,/,,}" \
    -fw_cfg "name=opt/fsc/hv/initrd,file=${initrd//,/,,}"
