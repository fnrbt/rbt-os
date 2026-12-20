#!/usr/bin/env bash
# WORKDIR=/writable/scratch B_PINS='efi qemu nonative' tools/build/b run bash scripts/test_engine_windows.sh
# ENGINE_PAGES may name a prebuilt engine.pages from the same source as the EFI.
# NT_DISKS=1 exercises real per-desktop raw storage and checks the stopped QEMU image.
# NT_HOTKEYS=1 exercises desktop hotkeys before launching optional Win32 apps.
# WINAPPS=1 plays WinMine and exercises independent live Calculators across both F12s.
# With NT_DISKS=1, also reopen each desktop's distinct WinMine difficulty after F12.
# Add NOTEPAD=1 for fast Alt+Tab round trips and peer clipboard isolation.
# LINUX_DESKTOP=1 checks the same xterm shell and Xorg scanout after each restart.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
: "${WORKDIR:=$ROOT/.cache/engine-windows-$$}"
WORKDIR=$(realpath -m -- "$WORKDIR")
efi=${OS_EFI:-${B_PIN_EFI:?set OS_EFI or run with a pinned EFI}}
[[ -s $efi ]] || { printf 'Missing EFI: %s\n' "$efi" >&2; exit 2; }
if [[ -z ${ENGINE_PAGES:-} ]]; then
    cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
    bash "$ROOT/harness/nt-host/engine/build.sh" "$cache" "$WORKDIR/image" --desktop
    ENGINE_PAGES=$WORKDIR/image/engine.pages
fi
[[ -s $ENGINE_PAGES ]] || { printf 'Missing engine pages: %s\n' "$ENGINE_PAGES" >&2; exit 2; }
pages=$(realpath -- "$ENGINE_PAGES")
source "$ROOT/scripts/hostfiles.sh"
qemu=$(realpath -- "${QEMU_BIN:-$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64}")
seconds=${TIMEOUT:-120}
memory=${MEMORY:-2048}
extra=()
cpus=2
if [[ ${LINUX_DESKTOP:-0} == 1 ]]; then
    cpus=4
    memory=${MEMORY:-3584}
    seconds=${TIMEOUT:-240}
    initrd=${INITRD:-$WORKDIR/desktop.cpio.gz}
    if [[ -z ${INITRD:-} ]]; then bash harness/hv/mkdesktop.sh "$initrd"; fi
    initrd=$(realpath -- "$initrd")
    extra+=(-fw_cfg name=opt/fsc/hv,string=linux
            -fw_cfg "name=opt/fsc/hv/kernel,file=${VMLINUZ//,/,,}"
            -fw_cfg "name=opt/fsc/hv/initrd,file=${initrd//,/,,}"
            -fw_cfg name=opt/fsc/hv/cmdline,string=loglevel=4
            -fw_cfg name=opt/fsc/hv/gpu,string=800x600
            -fw_cfg name=opt/fsc/hv/smp,string=2
            -fw_cfg name=opt/fsc/hv/ram-mib,string=1024)
fi

driver=("$ROOT/scripts/engine_windows.py")
if [[ ${NT_DISKS:-0} == 1 ]]; then
    driver=("$ROOT/scripts/engine_nt_disks.py" run)
    # Without a variables flash OVMF writes NvVars on the first FAT volume.
    install -Dm600 "$OVMF_VARS" "$WORKDIR/vars.fd"
    extra+=(-drive if=pflash,unit=1,format=raw,file=vars.fd)
    # The window oracle runs QEMU inside WORKDIR, alongside the persistent image.
    extra+=(-drive file=nt-disks.raw,if=none,id=nt-disks,format=raw,cache=writeback
            -device nvme,drive=nt-disks,serial=fsc-nt-disks
            -trace events=nt-disks.events,file=nt-disks.trace
            -fw_cfg name=opt/fsc/nt/disk0,string=FSCVM-nt-a
            -fw_cfg name=opt/fsc/nt/disk1,string=FSCVM-nt-b)
fi

mkdir -p "$WORKDIR/esp/EFI/BOOT"
install -m 0644 "$efi" "$WORKDIR/esp/EFI/BOOT/BOOTX64.EFI"
# A standalone KVM host can run just the drivers and prebuilt EFI/pages.
if [[ -x "$ROOT/tools/build/b" || -n ${B_PIN_DIR:-} ]]; then
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --kvm --weight "$cpus" --mem "$memory" \
        --max "$seconds" --tag engine-screen
fi

# q35's built-in relative PS/2 mouse and keyboard; no USB tablet or host window.
exec python3 -IB "${driver[@]}" "$WORKDIR" "$seconds" \
    "$qemu" -machine q35,accel=kvm -cpu host -m "$memory" -smp "$cpus" "${extra[@]}" \
    -drive "if=pflash,unit=0,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" \
    -drive format=raw,file=fat:rw:esp \
    -display none -vga none -device virtio-gpu-pci,xres=1920,yres=1080 \
    -nic none -monitor none -serial file:serial.log -no-reboot \
    -qmp unix:qmp.sock,server=on,wait=off \
    -fw_cfg "name=opt/fsc/pager,file=${pages//,/,,}" \
    -fw_cfg name=opt/fsc/engine,string=1 \
    -fw_cfg name=opt/fsc/engine-screen,string=1
