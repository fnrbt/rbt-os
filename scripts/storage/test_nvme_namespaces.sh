#!/usr/bin/env bash
# OS_EFI=/path/to/BOOTX64.EFI bash scripts/storage/test_nvme_namespaces.sh
# Mixed namespaces on one VT-d controller. Even the interrupt self-test must
# use an eligible namespace, not issue a speculative read to NSID 1.
set -euo pipefail
S=$(cd "$(dirname "$0")" && pwd)
source "$S/../hostfiles.sh"
efi=${OS_EFI:-${B_PIN_EFI:?set OS_EFI or run with a pinned EFI}}
seconds=${TIMEOUT:-30}
mkdir -p "${WORKDIR:-$S/../../.cache}"
work=$(mktemp -d "${WORKDIR:-$S/../../.cache}/nvme-ns.XXXXXXXX")
echo "NVMe namespace artifacts: $work"
install -Dm644 "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
install -m600 "$OVMF_VARS" "$work/vars.fd"
if [[ -x $S/../../tools/build/b || -n ${B_PIN_DIR:-} ]]; then
    "$S/../../tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 2 --mem 1024 --max "$seconds" --tag nvme-ns
fi
cd "$work"
args=()
namespace() {
    truncate -s 8M "ns$1.raw"
    args+=(-drive "file=ns$1.raw,id=d$1,if=none,format=raw" -device "nvme-ns,drive=d$1,nsid=$1,bus=nvme0${2:-}")
}
namespace 1 ,ms=8,mset=0
namespace 3
namespace 4 ,ms=8,mset=1,pi=1
namespace 7 ,logical_block_size=4096,physical_block_size=4096
printf '%s\n' pci_nvme_create_cq pci_nvme_read pci_nvme_write pci_nvme_flush_ns pci_nvme_err_req_status >events
: >serial.raw
python3 -IB "$S/qemu_session.py" "$PWD" "$seconds" '[STOR] DONE' '' '' \
    "${QEMU_BIN:-qemu-system-x86_64}" -machine q35,accel=kvm,kernel-irqchip=split -cpu host -smp 2 -m 1024 \
    -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" -drive if=pflash,format=raw,file=vars.fd \
    -drive format=raw,file=fat:rw:esp -device nvme,id=nvme0,serial=fsc-ns "${args[@]}" \
    -trace events=events,file=trace -display none -vga none -nic none -monitor none -serial file:serial.raw -no-reboot \
    -device intel-iommu,caching-mode=on,intremap=on -fw_cfg name=opt/fsc/iommu,string=vtd \
    -fw_cfg name=opt/fsc/iommu-test,string=1 -fw_cfg name=opt/fsc/vtd-ir,string=1

python3 -IB - <<'PY'
from pathlib import Path
import re

# OVMF scans the disks on polled queues before the guest creates its MSI-X CQ.
guest = False
seen = set()
for line in Path('trace').read_text().splitlines():
    if 'pci_nvme_create_cq ' in line and 'ien=1' in line:
        guest = True
    elif guest:
        read = re.search(r'pci_nvme_read cid \d+ (?:opname \'[^\']+\' )?nsid (\d+) nlb 1 count (\d+) lba (0x[\da-fA-F]+)$', line)
        if not read or read.groups()[:2] not in {('3', '512'), ('7', '4096')}:
            raise SystemExit(f'unexpected guest NVMe operation: {line}')
        seen.add((int(read[1]), int(read[3], 16)))
# Blank media: GPT primary and backup, then LBA 0 for raw FAT/MBR detection.
expected = {(ns, lba) for ns, last in [(3, 16383), (7, 2047)] for lba in (1, last, 0)}
if expected - seen:
    raise SystemExit(f'missing NVMe scans (namespace, LBA): {expected - seen}')
serial = Path('serial.raw').read_bytes()
for marker in (b'[NVME0] ns 1 unsupported format', b'[NVME0] ns 4 unsupported format',
               b'[IOMMU] wrong-source interrupt blocked', b'[IOMMU] remapped interrupt delivered',
               b'[STOR] nvme=1 ahci=0 bdevs=2'):
    if marker not in serial:
        raise SystemExit(f'missing guest report: {marker!r}')
print('PASS: NVMe skipped separate and extended metadata; VT-d interrupt probes and 512/4096-byte scans confined to data-only namespaces')
PY
