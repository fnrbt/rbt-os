#!/usr/bin/env bash
# Exercise the same full native EFI on both scanout backends and virtio-SCSI.
set -eu
root=$(cd "$(dirname "$0")/.." && pwd)
work=${WORKDIR:-$root/models/gpu/runs/rbt-devices-$(date +%m%d-%H%M%S)-$$}
if [[ -n ${OS_EFI:-} ]]; then
    efi=$OS_EFI
elif [[ ${B_PIN_EFI_COMPILER:-} = rbt ]]; then
    efi=${B_PIN_EFI:?missing native EFI pin}
else
    bash "$root/scripts/build_rbt_kernel.sh" "$work/image" full
    efi=$work/image/esp/EFI/BOOT/BOOTX64.EFI
fi
EFI=$efi DEVICES='virtio bochs' WORKDIR=$work/desktop bash "$root/scripts/test_os_desktop.sh"
for dev in virtio bochs; do
    run=$work/desktop/$dev
    cmp "$efi" "$run/esp/EFI/BOOT/BOOTX64.EFI"
    grep -aF '[RBT] dispatch' "$run/serial.log"
done
B_PIN_EFI=$efi WORKDIR=$work/storage bash "$root/scripts/storage/test_vscsi.sh" pc q35
