#!/usr/bin/env bash
# OS_EFI=... ENGINE_PAGES=... [HOME_RBO=...] bash scripts/test_nt_lifecycle.sh pair|home
# ENGINE_PAGES must be a desktop engine image (build.sh --desktop).
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
efi=${OS_EFI:-${B_PIN_EFI:?set OS_EFI or use the pinned EFI}}
pages=$(realpath -e -- "${ENGINE_PAGES:?set ENGINE_PAGES}")
case ${1:-pair} in
    pair)
        mode=pair; w=1920; h=1080
        args=(-fw_cfg "name=opt/fsc/pager,file=${pages//,/,,}"
              -fw_cfg name=opt/fsc/engine,string=1 -fw_cfg name=opt/fsc/engine-screen,string=1)
        ;;
    home)
        mode=home; w=1024; h=768
        home=$(realpath -e -- "${HOME_RBO:?set HOME_RBO}")
        package=$(realpath -e -- "${COMPOSIT_RBO:-${home%/*}/Composit.rbo}")
        args=(-fw_cfg "name=opt/fsc/home,file=${home//,/,,}" -fw_cfg "name=opt/fsc/home-nt,file=${pages//,/,,}")
        args+=(-fw_cfg "name=opt/fsc/compositor,file=${package//,/,,}")
        ;;
    *) echo 'usage: test_nt_lifecycle.sh pair|home' >&2; exit 2 ;;
esac
source "$root/scripts/hostfiles.sh"
qemu=$(realpath -e -- "${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}")
seconds=${TIMEOUT:-120}
mem=${MEMORY:-2048}
work=$(mktemp -d -p "${WORKDIR:-$root/.cache}" "nt-$mode.XXXXXXXX")
work=$(realpath -- "$work")
echo "NT $mode: $work"
install -Dm0644 "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
if [[ -x $root/tools/build/b || -n ${B_PIN_DIR:-} ]]; then
    "$root/tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 2 --mem "$mem" --max "$seconds" --tag nt-lifecycle
fi
exec python3 -IB "$root/scripts/nt_lifecycle.py" "$mode" "$work" "$seconds" \
    "$qemu" -machine q35,accel=kvm -cpu host -m "$mem" -smp 2 \
    -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" \
    -drive format=raw,file=fat:rw:esp -display none -vga none \
    -device "virtio-gpu-pci,xres=$w,yres=$h" -nic none -monitor none \
    -fw_cfg name=opt/fsc/theme,string=motif \
    -serial file:serial.log -no-reboot -qmp unix:qmp.sock,server=on,wait=off "${args[@]}"
