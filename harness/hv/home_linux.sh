#!/usr/bin/env bash
# HOME_RBO=... B_PINS='efi qemu nonative' tools/build/b run bash harness/hv/home_linux.sh
# An existing INITRD must be a standalone mkdesktop.sh --agent-oracle payload.
# PRIVATE=1 omits the network, block volume and document. Clipboard only.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
cd "$ROOT"
source scripts/hostfiles.sh
home=$(realpath "${HOME_RBO:?supply a compiled Home application}")
package=$(realpath -e -- "${COMPOSIT_RBO:-${home%/*}/Composit.rbo}")
kernel=$(realpath "${VMLINUZ:?supply a Linux kernel}")
efi=${OS_EFI:-${B_PIN_EFI:?supply an EFI or run with b}}
qemu=$(realpath "${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}")
base=${WORKDIR:-$ROOT/.cache}
mkdir -p "$base"
work=$(mktemp -d "$(realpath "$base")/home-linux.XXXXXXXX")
printf 'Home Linux: %s\n' "$work"
install -Dm644 "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
if [[ -z ${INITRD:-} ]]; then
    INITRD=$work/agent.cpio.gz
    TMPDIR=$work bash harness/hv/mkdesktop.sh --agent-oracle "$INITRD"
fi
initrd=$(realpath "$INITRD")
printf 'host clipboard λ 0\n' >"$work/clipboard"
export PRIVATE=${PRIVATE:-0}
grants=()
if [[ $PRIVATE == 1 ]]; then
    proof=hvhomelocal
else
    proof=hvhomeproof
    printf 'host file 0\n' >"$work/document"
    python3 -I scripts/storage/gptmake.py "$work/disk.raw" 16 512 FSCVM-home:linux:1:8
    printf 'FSC-HOME 0\n' | dd of="$work/disk.raw" bs=512 seek=2056 conv=notrunc,sync status=none
    grants=(-fw_cfg name=opt/fsc/home-network,string=1
            -drive "file=disk.raw,if=none,id=desktop,format=raw" -device nvme,serial=home,drive=desktop
            -fw_cfg name=opt/fsc/hv/disk,string=FSCVM-home
            -fw_cfg "name=opt/fsc/home-document,file=${work//,/,,}/document")
fi
seconds=${TIMEOUT:-180}
memory=${MEMORY:-2560}
if [[ -x tools/build/b ]]; then
    tools/build/b vm hold --pid "$BASHPID" --kvm --mem "$memory" --max "$seconds" --tag 'Home Linux'
fi
python3 -B harness/hv/home_linux.py "$work" "$seconds" "$qemu" \
    -machine q35 -enable-kvm -cpu host -m "$memory" -smp 3 \
    -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" -drive "format=raw,file=fat:rw:${work//,/,,}/esp" \
    -display none -vga none -device virtio-gpu-pci,xres=1024,yres=768 -nic none \
    -monitor none -no-reboot -serial file:serial.log -qmp unix:qmp.sock,server=on,wait=off \
    -global fw_cfg_io.x-file-slots=64 \
    -fw_cfg "name=opt/fsc/home,file=${home//,/,,}" -fw_cfg name=opt/fsc/home-linux,string=1 \
    -fw_cfg "name=opt/fsc/compositor,file=${package//,/,,}" \
    -fw_cfg "name=opt/fsc/home-clipboard,file=${work//,/,,}/clipboard" "${grants[@]}" \
    -fw_cfg name=opt/fsc/hv,string=linux -fw_cfg "name=opt/fsc/hv/kernel,file=${kernel//,/,,}" \
    -fw_cfg "name=opt/fsc/hv/initrd,file=${initrd//,/,,}" -fw_cfg "name=opt/fsc/hv/cmdline,string=loglevel=4 $proof=1" \
    -fw_cfg name=opt/fsc/hv/gpu,string=800x600 -fw_cfg name=opt/fsc/hv/agent,string=1 \
    -fw_cfg name=opt/fsc/hv/smp,string=2 -fw_cfg name=opt/fsc/hv/ram-mib,string=1024
if [[ $PRIVATE != 1 ]]; then
    printf 'FSC-HOME 2\n' | dd bs=512 conv=sync status=none | cmp - <(dd if="$work/disk.raw" bs=512 skip=2056 count=1 status=none)
fi
