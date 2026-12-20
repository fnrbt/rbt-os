#!/usr/bin/env bash
# OS_EFI=/path/to/BOOTX64.EFI bash scripts/storage/test_nvme_namespaces.sh
# One VT-d controller: unsupported metadata, blank 512B/4Kn scans, and a
# stalled 4Kn write. After reset both that disk and its 512B JFS peer must work.
set -euo pipefail
S=$(cd "$(dirname "$0")" && pwd)
source "$S/../hostfiles.sh"
efi=${OS_EFI:-${B_PIN_EFI:?set OS_EFI or run with a pinned EFI}}
seconds=${TIMEOUT:-90}  # The guest's I/O timeout alone takes 30 seconds.
mkdir -p "${WORKDIR:-$S/../../.cache}"
work=$(mktemp -d "${WORKDIR:-$S/../../.cache}/nvme-ns.XXXXXXXX")
echo "NVMe namespace artifacts: $work"
install -Dm644 "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
install -m600 "$OVMF_VARS" "$work/vars.fd"
cd "$work"
truncate -s 8M ns{1,3,4,7}.raw
bash "$S/mkimg.sh" ns9.raw 512 jfsonly >ns9.layout
bash "$S/mkimg.sh" ns11.raw 4096 rawonly >ns11.layout
args=()
namespace() {
    if [[ $1 = 11 ]]; then
        args+=(-blockdev driver=nbd,node-name=d11,server.type=unix,server.path=fault-nbd.sock,export=recovery)
    else
        args+=(-drive "file=ns$1.raw,id=d$1,if=none,format=raw")
    fi
    args+=(-device "nvme-ns,drive=d$1,nsid=$1,bus=nvme0${2:-}")
}
kn=,logical_block_size=4096,physical_block_size=4096
namespace 1 ,ms=8,mset=0
namespace 3
namespace 4 ,ms=8,mset=1,pi=1
namespace 7 "$kn"
namespace 9
namespace 11 "$kn"
# qemu_session counts resets in qemu.out, so keep the trace on stderr.
printf '%s\n' pci_nvme_create_cq pci_nvme_read pci_nvme_write pci_nvme_flush_ns \
    pci_nvme_err_req_status pci_nvme_mmio_stopped pci_nvme_identify_ctrl pci_nvme_identify_ns >events
: >serial.raw
if [[ -x $S/../../tools/build/b || -n ${B_PIN_DIR:-} ]]; then
    "$S/../../tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 2 --mem 1024 --max "$seconds" --tag nvme-ns
fi
python3 -IB "$S/qemu_session.py" "$PWD" "$seconds" '[STOR] DONE' nvme ns11.raw \
    "${QEMU_BIN:-qemu-system-x86_64}" -machine q35,accel=kvm,kernel-irqchip=split -cpu host -smp 2 -m 1024 \
    -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" -drive if=pflash,format=raw,file=vars.fd \
    -drive format=raw,file=fat:rw:esp -device nvme,id=nvme0,serial=fsc-ns "${args[@]}" \
    -trace events=events -display none -vga none -nic none -monitor none -serial file:serial.raw -no-reboot \
    -fw_cfg name=opt/fsc/storage_recovery,string=1 \
    -device intel-iommu,caching-mode=on,intremap=on -fw_cfg name=opt/fsc/iommu,string=vtd \
    -fw_cfg name=opt/fsc/iommu-test,string=1 -fw_cfg name=opt/fsc/vtd-ir,string=1

python3 -IB "$S/verify_nvme_namespaces.py"
python3 -IB "$S/verify.py" ns11.raw serial.raw --recovery nvme
python3 -IB "$S/verify.py" ns9.raw serial.raw
echo 'PASS: NVMe skipped metadata, scanned blank 512B/4Kn media and recovered 4Kn raw I/O and 512B JFS on the same controller'
