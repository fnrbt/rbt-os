#!/usr/bin/env bash
# WORKDIR=/writable/scratch B_PINS='efi qemu nonative' tools/build/b run bash scripts/test_windows_apps.sh
# Optionally supply both precomposed .pages bundles instead of rebuilding them.
# Outside a pinned run, supply OS_EFI; set WIN_APPS_ACCEL=tcg only to opt out of KVM.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
: "${WORKDIR:?set WORKDIR to a writable scratch directory}"
WORKDIR=$(realpath -m "$WORKDIR")
case ${WIN_APP_MOVIE:-winmine} in
    winmine) app=winmine; recorder=windows_apps ;;
    independent) app=independent; recorder=independent ;;
    calculator) app=calc-direct; recorder=calculator ;;
    notepad|charmap) app=$WIN_APP_MOVIE; recorder=$app ;;
    file-probe) app=file-probe; recorder=file_probe ;;
    framebuf)
        : "${WIN_APP_LEFT:?supply the hosted registration/driver.pages}"
        WIN_APP_RIGHT=${WIN_APP_RIGHT:-$WIN_APP_LEFT}
        recorder=framebuf ;;
    *) echo 'Unknown application movie' >&2; exit 2 ;;
esac
if [[ -z ${WIN_APP_LEFT:-} && -z ${WIN_APP_RIGHT:-} ]]; then
    bash "$ROOT/user/win/build-client.sh" "$WORKDIR/images" --apps
    WIN_APP_LEFT=$WORKDIR/images/$app.pages
    WIN_APP_RIGHT=$WORKDIR/images/capclock.pages
    if [[ $app == file-probe ]]; then WIN_APP_RIGHT=$WIN_APP_LEFT; fi
fi
: "${WIN_APP_LEFT:?supply both application bundles}"
: "${WIN_APP_RIGHT:?supply both application bundles}"
cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
: "${REACTOS_SRC:=$cache/src}"
export REACTOS_SRC
efi=${OS_EFI:-${B_PIN_EFI:?set OS_EFI or run with a pinned EFI}}
sprites=$REACTOS_SRC/base/applications/games/winmine/rc
for path in "$efi" "$WIN_APP_LEFT" "$WIN_APP_RIGHT" "$sprites/"{mines,faces,leds}.bmp; do
    [[ -s $path ]] || { printf 'Missing input: %s\n' "$path" >&2; exit 2; }
done
source "$ROOT/scripts/hostfiles.sh"

qemu=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
qemu=$(realpath -- "$qemu")
seconds=${TIMEOUT:-120}
memory=${MEMORY:-512}
case ${WIN_APPS_ACCEL:-kvm} in
    kvm) slot=(--kvm); cpu=(-machine q35,accel=kvm -cpu host) ;;
    tcg) slot=(); cpu=(-machine q35,accel=tcg) ;;
    *) echo 'WIN_APPS_ACCEL must be kvm or tcg' >&2; exit 2 ;;
esac

mkdir -p "$WORKDIR/esp/EFI/BOOT"
W=$(cd "$WORKDIR" && pwd)
install -m 0644 "$efi" "$W/esp/EFI/BOOT/BOOTX64.EFI"
left=$(realpath -- "$WIN_APP_LEFT")
right=$(realpath -- "$WIN_APP_RIGHT")
sprites=$(realpath -- "$sprites")
"$ROOT/tools/build/b" vm hold --pid "$BASHPID" "${slot[@]}" --weight 2 --mem "$memory" \
    --max "$seconds" --tag windows-apps

# Keep the stock relative PS/2 pointer; no QEMU tablet or host window involved.
exec python3 -IB "$ROOT/scripts/${recorder}_video.py" "$W" "$seconds" "$sprites" \
    "$qemu" "${cpu[@]}" -m "$memory" -smp 2 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive format=raw,file=fat:rw:esp \
    -display none -vga none -device virtio-gpu-pci,xres=1600,yres=900 \
    -nic none -monitor none -serial file:serial.log -no-reboot \
    -qmp unix:qmp.sock,server=on,wait=off \
    -fw_cfg name=opt/fsc/win-probe,string=1 \
    -fw_cfg "name=opt/fsc/win-left,file=${left//,/,,}" \
    -fw_cfg "name=opt/fsc/win-right,file=${right//,/,,}"
