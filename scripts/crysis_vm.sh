#!/usr/bin/env bash
# WORKDIR=/fresh/dir OS_EFI=... ENGINE_PAGES=... CRYSIS_DISK=game.raw \
#   WIN_GPU_WORKER=/abs/gpu-worker.elf bash scripts/crysis_vm.sh
# Boots one isolated rootless NT game guest; the driver owns QEMU and all input.
# WORKDIR must not exist, but its parent must. CRYSIS_DISK is a raw GPT image,
# attached writable as NVMe. TIMEOUT defaults to 180 seconds, MEMORY to 2048 MiB.
# Guest HDA output is captured in WORKDIR/movie.wav. CRYSIS_* reaches the driver.
# CRYSIS_DRIVER=/abs/driver.py substitutes a diagnostic driver taking the same
# WORKDIR SECONDS QEMU ARGS...; only then are CRYSIS_DISK and WIN_GPU_WORKER optional.
# WIN_GPU_WORKER is the prebuilt output of user/gpu-worker/build.sh.
# GL=0 (default) uses the software GPU. GL=1 uses VirGL on the render node in
# GL_DISPLAY (default egl-headless,rendernode=/dev/dri/renderD128).
# CRYSIS_NT_METRICS=1 (default off) makes the guest print [NT-METRIC] counters.
# Drivers must chdir to WORKDIR before starting QEMU (see engine_screen.run_session).
set -euo pipefail
umask 077
ROOT=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)

die() { printf 'crysis_vm: %s\n' "$*" >&2; exit 2; }
regular() {   # regular LABEL PATH: print the canonical path of a nonempty regular file
    local path
    path=$(realpath -e -- "$2") || die "missing $1: $2"
    [[ -f $path && -r $path && -s $path ]] || die "$1 is not a readable, nonempty regular file: $path"
    printf '%s\n' "$path"
}

: "${WORKDIR:?set WORKDIR to a fresh, nonexistent directory}"
[[ ! -e $WORKDIR && ! -L $WORKDIR ]] || die "WORKDIR already exists: $WORKDIR"
work=$(realpath -m -- "$WORKDIR")
seconds=${TIMEOUT:-180}
memory=${MEMORY:-2048}
cpus=2
[[ $seconds =~ ^[1-9][0-9]*$ ]] || die "TIMEOUT must be a positive integer: $seconds"
[[ $memory =~ ^[1-9][0-9]*$ ]] || die "MEMORY must be a positive integer (MiB): $memory"

efi=$(regular OS_EFI "${OS_EFI:?set OS_EFI}")
pages=$(regular ENGINE_PAGES "${ENGINE_PAGES:?set ENGINE_PAGES}")
if [[ -n ${CRYSIS_DRIVER:-} ]]; then
    [[ $CRYSIS_DRIVER == /* ]] || die "CRYSIS_DRIVER must be an absolute path: $CRYSIS_DRIVER"
    driver=$(regular CRYSIS_DRIVER "$CRYSIS_DRIVER")
else
    : "${CRYSIS_DISK:?set CRYSIS_DISK to the raw GPT game disk}"
    : "${WIN_GPU_WORKER:?set WIN_GPU_WORKER to the prebuilt user/gpu-worker/build.sh output}"
    driver=$(regular driver "$ROOT/scripts/crysis_guest.py")
fi
gpu=()
if [[ -n ${WIN_GPU_WORKER:-} ]]; then
    [[ $WIN_GPU_WORKER == /* ]] || die "WIN_GPU_WORKER must be an absolute path: $WIN_GPU_WORKER"
    worker=$(regular WIN_GPU_WORKER "$WIN_GPU_WORKER")
    gpu=(-fw_cfg "name=opt/fsc/gpu-worker,file=${worker//,/,,}")
fi
device=virtio-gpu-pci
display=none
case ${GL:-0} in
    0) ;;
    1)
        gpu+=(-vnc unix:scanout.sock)
        device=virtio-gpu-gl-pci
        display=${GL_DISPLAY:-egl-headless,rendernode=/dev/dri/renderD128}
        node=${display#*=}
        [[ $display =~ ^egl-headless,rendernode=/dev/dri/renderD[0-9]+$ && -r $node && -w $node ]] ||
            die "GL_DISPLAY must select an accessible EGL render node (got $display)"
        ;;
    *) die "GL must be 0 or 1: $GL" ;;
esac
disk=()
if [[ -n ${CRYSIS_DISK:-} ]]; then
    image=$(regular CRYSIS_DISK "$CRYSIS_DISK")
    [[ -w $image ]] || die "CRYSIS_DISK is not writable: $image"
    # Both disk grants are selected by GPT partition name, as in engine_nt_disks.py.
    disk=(-drive "file=${image//,/,,},if=none,id=game,format=raw,cache=writeback"
          -device nvme,drive=game,serial=fsc-crysis
          -fw_cfg name=opt/fsc/nt/disk0,string=FSCVM-nt-a
          -fw_cfg name=opt/fsc/nt/disk1,string=FSCVM-nt-b)
fi
metrics=()
if [[ ${CRYSIS_NT_METRICS:-} == 1 ]]; then
    metrics=(-fw_cfg name=opt/fsc/nt-metrics,string=1)
fi

source "$ROOT/scripts/hostfiles.sh"
code=$(regular OVMF_CODE "$OVMF_CODE")
vars=$(regular OVMF_VARS "$OVMF_VARS")
qemu=$(regular QEMU_BIN "${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}")
[[ -x $qemu ]] || die "QEMU is not executable: $qemu"

# No -p: creation must fail if another run claimed the directory first.
mkdir -- "$work"
mkdir -p -- "$work/esp/EFI/BOOT"
install -m 0600 -- "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
# Without a variables flash OVMF writes NvVars on the first FAT volume.
install -m 0600 -- "$vars" "$work/vars.fd"

# A standalone KVM host can run just the driver and prebuilt EFI/pages.
if [[ -x "$ROOT/tools/build/b" || -n ${B_PIN_DIR:-} ]]; then
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --kvm --weight "$cpus" --mem "$memory" \
        --max "$seconds" --tag engine-screen
fi

# Relative QEMU paths below resolve in WORKDIR.
exec python3 -IB "$driver" "$work" "$seconds" \
    "$qemu" -machine q35,accel=kvm -cpu host -m "$memory" -smp "$cpus" \
    -drive "if=pflash,unit=0,format=raw,readonly=on,file=${code//,/,,}" \
    -drive if=pflash,unit=1,format=raw,file=vars.fd \
    -drive format=raw,file=fat:rw:esp "${disk[@]}" \
    -display "$display" -vga none -device "$device,xres=1920,yres=1080" "${gpu[@]}" \
    -audiodev wav,id=ntwave,path=movie.wav,out.frequency=48000,out.channels=2,out.format=s16 \
    -device intel-hda -device hda-duplex,audiodev=ntwave \
    -nic none -monitor none -serial file:serial.log -no-reboot \
    -qmp unix:qmp.sock,server=on,wait=off \
    -fw_cfg name=opt/fsc/theme,string=motif \
    -fw_cfg "name=opt/fsc/pager,file=${pages//,/,,}" \
    -fw_cfg name=opt/fsc/engine,string=1 \
    -fw_cfg name=opt/fsc/engine-screen,string=1 \
    -fw_cfg name=opt/fsc/engine-rootless,string=1 \
    -fw_cfg name=opt/fsc/engine-wave,string=1 "${metrics[@]}"
