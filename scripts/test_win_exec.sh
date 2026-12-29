#!/usr/bin/env bash
# WORKDIR=/writable/scratch B_PINS='efi qemu nonative' tools/build/b run bash scripts/test_win_exec.sh
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
# Standalone: WIN_ACCEL=kvm OS_EFI=... WIN_CLIENT=... WIN_GPU_WORKER=... WORKDIR=... \
#   GL=1 QEMU_BIN=/usr/bin/qemu-system-x86_64 bash scripts/test_win_exec.sh --d3d9
# Profiles: DIB by default, the --d3d9 cube, the --d3d11 triangle, or --vertices
# (Microsoft's unmodified Tut02_Vertices, built for Win64). The Direct3D ones run
# on the software renderer with GL=0, and must stay on the VirGL image path with GL=1.
efi=${B_PIN_EFI:-${OS_EFI:?supply OS_EFI or run with a pinned EFI}}
case ${1:-} in
    '') profile=() ;;
    --d3d9|--d3d11|--vertices) profile=("$1") ;;
    *) echo 'usage: test_win_exec.sh [--d3d9 | --d3d11 | --vertices]' >&2; exit 2 ;;
esac
: "${WORKDIR:?set WORKDIR to a writable scratch directory}"
source "$ROOT/scripts/hostfiles.sh"

mkdir -p "$WORKDIR/esp/EFI/BOOT"
W=$(cd "$WORKDIR" && pwd)
install -m 0644 "$efi" "$W/esp/EFI/BOOT/BOOTX64.EFI"
client=${WIN_CLIENT:-$W/win-client.rbp2}
if [[ -z ${WIN_CLIENT:-} ]]; then
    bash "$ROOT/user/win/build-image.sh" "${profile[@]}" "$client"
fi
client=$(realpath -e -- "$client")
qemu=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
seconds=${TIMEOUT:-120}
memory=${MEMORY:-512}
smp=${SMP:-2}
device=virtio-gpu-pci
display=none
extra=()
if (( ${#profile[@]} )); then
    # NativeAOT needs the PAL managed heap in addition to guest process pages.
    memory=${MEMORY:-2048}
    case ${GL:-0} in
        0) profile+=(software) ;;
        1)
            profile+=(virgl)
            extra=(-vnc unix:scanout.sock)
            device=virtio-gpu-gl-pci
            display=${GL_DISPLAY:-egl-headless,rendernode=/dev/dri/renderD128}
            node=${display#*=}
            if [[ ! $display =~ ^egl-headless,rendernode=/dev/dri/renderD[0-9]+$ || ! -r $node || ! -w $node ]]; then
                echo "GL_DISPLAY must select an accessible EGL render node (got $display)" >&2
                exit 2
            fi
            ;;
        *) echo 'GL must be 0 or 1' >&2; exit 2 ;;
    esac
    worker=${WIN_GPU_WORKER:-$W/gpu-worker.elf}
    if [[ -z ${WIN_GPU_WORKER:-} ]]; then
        bash "$ROOT/user/gpu-worker/build.sh" "$worker"
    fi
    worker=$(realpath -e -- "$worker")
    extra+=(-fw_cfg "name=opt/fsc/gpu-worker,file=${worker//,/,,}")
fi

# q35's built-in relative PS/2 mouse feeds the native compositor; do not
# select an absolute QEMU tablet. TCG needs neither KVM nor a nested guest.
case ${WIN_ACCEL:-tcg} in
    tcg) cpu=(-machine q35,accel=tcg); slot=() ;;
    kvm) cpu=(-machine q35,accel=kvm -cpu host); slot=(--kvm) ;;
    *) echo 'WIN_ACCEL must be kvm or tcg' >&2; exit 2 ;;
esac
if [[ -x $ROOT/tools/build/b || -n ${B_PIN_DIR:-} ]]; then
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" "${slot[@]}" --weight "$smp" --mem "$memory" --max "$seconds" --tag win-exec
fi
exec python3 -IB "$ROOT/scripts/win_exec_check.py" "$W" "$seconds" "${profile[@]}" \
    "$qemu" "${cpu[@]}" -m "$memory" -smp "$smp" \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive format=raw,file=fat:rw:esp \
    -display "$display" -vga none -device "$device,xres=1600,yres=900" \
    -nic none -monitor none -serial file:serial.log -no-reboot \
    -qmp unix:qmp.sock,server=on,wait=off -fw_cfg name=opt/fsc/win-probe,string=1 \
    -fw_cfg name=opt/fsc/theme,string=motif -fw_cfg "name=opt/fsc/win-client,file=${client//,/,,}" \
    "${extra[@]}"
