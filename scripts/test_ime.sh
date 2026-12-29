#!/usr/bin/env bash
# Build with tools/build/b path efi --files-from os/files_desktop.txt --app-from user/apps/write.txt
# OS_EFI=.../BOOTX64.EFI bash scripts/test_ime.sh
# Standalone staging: both test_ime scripts, hostfiles.sh, render_probe_qmp.py,
# the linked EFI and its lib/graphics/UiTextData.bin (or set UI_TEXT_DATA).
set -euo pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
root=$(cd "$here/.." && pwd)
source "$here/hostfiles.sh"
fail() { echo "IME: FAIL: $*" >&2; exit 1; }
efi=${B_PIN_EFI:-${OS_EFI:?supply the EFI linked with user/apps/write.txt}}
font=${UI_TEXT_DATA:-$root/lib/graphics/UiTextData.bin}
qemu=${QEMU_BIN:-qemu-system-x86_64}
limit=${TIMEOUT:-120}
[[ $limit =~ ^[1-9][0-9]*$ ]] || fail 'TIMEOUT must be a positive integer'
[[ -r /dev/kvm && -w /dev/kvm ]] || fail 'need read/write access to /dev/kvm'
for file in "$efi" "$font" "$OVMF_CODE"; do [[ -s $file ]] || fail "missing $file"; done
base=${WORKDIR:-$root/models/gpu/runs/ime}
mkdir -p "$base"
work=$(mktemp -d "$(cd "$base" && pwd)/write.XXXXXX")
echo "IME: screenshots and logs in $work"
mkdir -p "$work/esp/EFI/BOOT"
install -m 0644 "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
sock=$(sock_dir "$work")/qmp.sock
if [[ -x $root/tools/build/b || -n ${B_PIN_EFI:-} ]]; then
    "$root/tools/build/b" vm hold --pid "$BASHPID" --kvm --mem 512 --max "$limit" --tag ime
fi
python3 -IB "$here/test_ime_qmp.py" "$work" "$sock" "$limit" "$font" \
    "$qemu" -enable-kvm -cpu host -machine q35 -smp 1 -m 512 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$work/esp" \
    -name ime -vga none -device virtio-gpu-pci,id=render-gpu,xres=1024,yres=768 \
    -display none -monitor none -nic none -no-reboot \
    -fw_cfg name=opt/fsc/theme,string=motif \
    -fw_cfg name=opt/rbt-os/native-window,string=software \
    -fw_cfg name=opt/rbt-os/ime-trace,string=1 \
    -serial "file:$work/serial.log" -qmp "unix:$sock,server=on,wait=off"
