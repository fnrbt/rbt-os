#!/usr/bin/env bash
# Opt-in guest proof of two NT application domains. Builds nothing itself.
# Run the stages in order; coordinate with the owner of $cache before the build.
#   bash harness/nt-host/engine/domain_probe.sh "$OUT"
#   RBT_NT_SPLIT=1 RBT_NT_PACKAGE="$OUT/A/manifest.json" \
#     RBT_NT_DOMAIN_PROOF="$OUT/B/manifest.json" \
#     bash harness/nt-host/engine/build.sh "$cache" "$WORK" --desktop
#   OS_EFI=... NT_DOMAIN_ENGINE="$WORK" bash scripts/test_nt_domains.sh
# NT_DOMAIN_ENGINE is the absolute WORK directory, holding engine.pages and launches
# (two distinct nonzero little-endian uint16 image units; nt_domains.py validates them).
# Optional: QEMU_BIN, WORKDIR, TIMEOUT (default 120 seconds), MEMORY (default 2048 MiB).
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
usage() { echo "test_nt_domains.sh: $1" >&2; exit 2; }
[[ $# == 0 ]] || usage 'takes no arguments'
efi=${OS_EFI:-${B_PIN_EFI:?set OS_EFI or use the pinned EFI}}
engine=${NT_DOMAIN_ENGINE:?set NT_DOMAIN_ENGINE to the absolute engine WORK directory}
[[ $engine == /* ]] || usage 'NT_DOMAIN_ENGINE must be absolute'
engine=$(realpath -e -- "$engine")
pages=$engine/engine.pages
[[ -f $pages && -s $pages ]] || usage "missing or empty: $pages"
[[ -f $engine/launches ]] || usage "missing: $engine/launches"
source "$root/scripts/hostfiles.sh"
qemu=$(realpath -e -- "${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}")
seconds=${TIMEOUT:-120}
mem=${MEMORY:-2048}
work=$(mktemp -d -p "${WORKDIR:-$root/.cache}" nt-domains.XXXXXXXX)
work=$(realpath -- "$work")
echo "NT domains: $work"
install -Dm0644 -- "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
install -m0600 -- "$OVMF_VARS" "$work/vars.fd"
install -m0600 -- "$engine/launches" "$work/launches"
if [[ -x $root/tools/build/b || -n ${B_PIN_DIR:-} ]]; then
    "$root/tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 2 --mem "$mem" --max "$seconds" --tag nt-domains
fi
# The runner starts QEMU inside $work, so relative paths name the private copies.
exec python3 -IB "$root/scripts/nt_domains.py" "$work" "$seconds" \
    "$qemu" -machine q35,accel=kvm -cpu host -m "$mem" -smp 2 \
    -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" \
    -drive if=pflash,format=raw,file=vars.fd \
    -drive format=raw,file=fat:rw:esp -display none -vga none \
    -device virtio-gpu-pci,xres=1920,yres=1080 -nic none -monitor none \
    -fw_cfg name=opt/fsc/theme,string=motif \
    -fw_cfg "name=opt/fsc/pager,file=${pages//,/,,}" \
    -fw_cfg name=opt/fsc/engine,string=1 -fw_cfg name=opt/fsc/engine-screen,string=1 \
    -fw_cfg name=opt/fsc/engine-launches,file=launches \
    -fw_cfg name=opt/fsc/engine-print,string=RAW1 \
    -serial file:serial.log -no-reboot -qmp unix:qmp.sock,server=on,wait=off
