#!/usr/bin/env bash
# Usage: bash scripts/storage/test_root_recovery.sh FRESH_ROOT_IMAGE [EFI]
# Use a seed from scripts/build_root_env.sh. Only private copies are attached.
# HOME_DESKTOP=1 interrupts a panel binding change instead of a module update.
set -euo pipefail
S=$(cd "$(dirname "$0")" && pwd)
source "$S/../hostfiles.sh"
[[ $# == 1 || $# == 2 ]] || { echo "usage: $0 FRESH_ROOT_IMAGE [EFI]" >&2; exit 2; }
efi=${2:-${B_PIN_EFI:?supply an EFI or use a pinned build}}
[[ -f $1 && -s $1 && -f $efi && -s $efi ]] || { echo 'missing seed or EFI' >&2; exit 2; }
base=${WORKDIR:-$S/../../.cache/storage-test}
mkdir -p "$base"
work=$(mktemp -d "$base/root-recovery.XXXXXXXX")
echo "Root recovery artifacts: $work"
install -Dm644 "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
cp --sparse=always -- "$1" "$work/seed.img"
chmod u+w "$work/seed.img"
cd "$work"
sha256sum esp/EFI/BOOT/BOOTX64.EFI seed.img
seconds=${TIMEOUT:-30}
if [[ -x $S/../../tools/build/b || -n ${B_PIN_DIR:-} ]]; then
    "$S/../../tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 1 --mem 512 --max "$((7 * seconds + 15))" --tag root-recovery
fi
exec python3 -IB "$S/root_recovery.py" "$seconds" \
    "${QEMU_BIN:-qemu-system-x86_64}" -machine q35,accel=kvm -cpu host -smp 1 -m 512 \
    -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" -drive if=pflash,format=raw,file=vars.fd \
    -drive format=raw,file=fat:rw:../esp -vga none -device virtio-gpu-pci,xres=1024,yres=768 \
    -display none -monitor none -nic none -no-reboot -serial file:serial.raw \
    -fw_cfg name=opt/fsc/root-env,string=1
