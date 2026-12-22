#!/usr/bin/env bash
# WORKDIR=/writable/scratch B_PINS='efi qemu nonative' tools/build/b run bash scripts/test_engine_screen.sh
# ENGINE_PAGES may name a prebuilt engine.pages from the same source as the EFI.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
: "${WORKDIR:=$ROOT/.cache/engine-screen-$$}"
WORKDIR=$(realpath -m -- "$WORKDIR")
efi=${OS_EFI:-${B_PIN_EFI:?set OS_EFI or run with a pinned EFI}}
[[ -s $efi ]] || { printf 'Missing EFI: %s\n' "$efi" >&2; exit 2; }
if [[ -z ${ENGINE_PAGES:-} ]]; then
    cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
    bash "$ROOT/harness/nt-host/engine/build.sh" "$cache" "$WORKDIR/image"
    ENGINE_PAGES=$WORKDIR/image/engine.pages
fi
[[ -s $ENGINE_PAGES ]] || { printf 'Missing engine pages: %s\n' "$ENGINE_PAGES" >&2; exit 2; }
pages=$(realpath -- "$ENGINE_PAGES")
source "$ROOT/scripts/hostfiles.sh"
qemu=$(realpath -- "${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}")
seconds=${TIMEOUT:-120}
memory=${MEMORY:-512}

mkdir -p "$WORKDIR/esp/EFI/BOOT"
install -m 0644 "$efi" "$WORKDIR/esp/EFI/BOOT/BOOTX64.EFI"
"$ROOT/tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 2 --mem "$memory" \
    --max "$seconds" --tag engine-screen

# q35's built-in relative PS/2 mouse and keyboard; no USB tablet or host window.
exec python3 -IB "$ROOT/scripts/engine_screen.py" "$WORKDIR" "$seconds" \
    "$qemu" -machine q35,accel=kvm -cpu host -m "$memory" -smp 2 \
    -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" \
    -drive format=raw,file=fat:rw:esp \
    -display none -vga none -device virtio-gpu-pci,xres=1920,yres=1080 \
    -nic none -monitor none -serial file:serial.log -no-reboot \
    -qmp unix:qmp.sock,server=on,wait=off \
    -fw_cfg "name=opt/fsc/pager,file=${pages//,/,,}" \
    -fw_cfg name=opt/fsc/engine,string=1 \
    -fw_cfg name=opt/fsc/engine-screen,string=1
