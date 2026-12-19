#!/usr/bin/env bash
set -euo pipefail
ROOT=$(cd -- "$(dirname -- "$0")/../.." && pwd)
DIR=$ROOT/harness/iommu
case ${1:-} in
    intel) model=intel; iommu=intel-iommu,caching-mode=on,intremap=off; extra='intel_iommu=on' ;;
    intel-ir) model=intel-ir; iommu=intel-iommu,caching-mode=on,intremap=on; extra='intel_iommu=on' ;;
    amd) model=amd; iommu=amd-iommu,dma-remap=on,intremap=off; extra='' ;;
    amd-ir) model=amd-ir; iommu=amd-iommu,dma-remap=on,intremap=on; extra='' ;;
    *) echo "Usage: $0 intel|intel-ir|amd|amd-ir [nvme|ahci|dual|triple] (run under tools/build/b run)" >&2; exit 2 ;;
esac
storage=${2:-nvme}
case $storage in
    nvme|ahci) modules=("$storage") ;;
    dual|triple) modules=(nvme ahci) ;;
    *) echo "Unknown storage profile: $storage" >&2; exit 2 ;;
esac
if [[ $model = *-ir && $storage != nvme ]]; then
    echo 'IRQ remapping reference requires NVMe' >&2
    exit 2
fi
: "${HOSTFILES_KEY:?Run under tools/build/b run with pinned host files}"
: "${VMLINUZ:?}" "${KVER:?}" "${MODROOT:?}" "${BUSYBOX:?}"
test -r "$VMLINUZ" && test -x "$BUSYBOX"
qemu=${QEMU_BIN:-qemu-system-x86_64}
if [[ -n ${WORKDIR:-} ]]; then
    mkdir -p "$WORKDIR"
    base=$(cd "$WORKDIR" && pwd)
else
    base=$ROOT/.cache
    mkdir -p "$base"
fi
out=$(mktemp -d "$base/iommu-$model-$storage.XXXXXXXX")
echo "IOMMU $model $storage logs: $out"
stage=$out/initrd
mkdir -p "$stage"/{bin,dev,proc,sys,modules}
cp "$BUSYBOX" "$stage/bin/busybox"
cp "$DIR/init" "$stage/init"
chmod +x "$stage/init"
for module in "${modules[@]}"; do
    modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends "$module"
done > "$out/modules.txt"
while read -r action path _; do
    [[ $action == insmod ]]
    name=${path##*/}
    case $name in
        *.ko.zst) name=${name%.zst}; zstd -dc -- "$path" > "$stage/modules/$name" ;;
        *.ko.xz) name=${name%.xz}; xz -dc -- "$path" > "$stage/modules/$name" ;;
        *.ko) cp -- "$path" "$stage/modules/$name" ;;
        *) echo "Unexpected module format: $path" >&2; exit 1 ;;
    esac
    printf '%s\n' "$name"
done < <(awk '!seen[$0]++' "$out/modules.txt") > "$stage/modules/load"
(cd "$stage"; find . -print0 | cpio --null -o -H newc --quiet | gzip -n) > "$out/initrd.gz"
rm -r "$stage"
disk=()
trace=()
for module in "${modules[@]}"; do
    truncate -s 16M "$out/scratch-$module.raw"
    disk+=(-drive "if=none,id=$module,format=raw,cache=none,file=$out/scratch-$module.raw")
    case $module in
        nvme)
            disk+=(-device nvme,drive=nvme,serial=IOMMU-ORACLE,bus=pcie.0,addr=06.0)
            trace+=(pci_nvme_read pci_nvme_write pci_nvme_map_prp) ;;
        ahci)
            disk+=(-device ide-hd,drive=ahci,serial=IOMMU-ORACLE,bus=ide.0)
            trace+=(execute_ncq_command_read execute_ncq_command_write dma_blk_io dma_complete) ;;
    esac
done
if [[ $storage = triple ]]; then
    truncate -s 16M "$out/scratch-nvme-peer.raw"
    disk+=(-drive "if=none,id=peer,format=raw,cache=none,file=$out/scratch-nvme-peer.raw"
           -device nvme,drive=peer,serial=IOMMU-PEER,bus=pcie.0,addr=07.0)
fi

case $model in
    intel|intel-ir) trace+=(vtd_dmar_translate vtd_dmar_fault vtd_fault_disabled) ;;
    amd|amd-ir) trace+=(amdvi_translation_result amdvi_iotlb_hit amdvi_page_fault amdvi_invalid_dte amdvi_dte_get_fail amdvi_get_pte_hwerror amdvi_mode_invalid) ;;
esac
if [[ $model = amd-ir ]]; then
    trace+=(amdvi_ir_remap_msi_req amdvi_ir_remap_msi amdvi_ir_target_abort amdvi_ir_err pci_nvme_irq_msix)
fi
printf '%s\n' "${trace[@]}" > "$out/events"
# Confirm that this stock binary provides every required trace event.
"$qemu" -trace help > "$out/supported-events"
for event in "${trace[@]}"; do grep -qxF "$event" "$out/supported-events"; done
machine=q35,accel=kvm
[[ $model != *-ir ]] || machine+=,kernel-irqchip=split
cmd=("$qemu" -machine "$machine" -cpu host -smp 1 -m 512
     -nodefaults -display none -monitor none -serial "file:$out/serial.log" -no-reboot
     -device "$iommu" "${disk[@]}"
     -kernel "$VMLINUZ" -initrd "$out/initrd.gz"
     -append "console=ttyS0 rdinit=/init iommu.passthrough=0 iommu.strict=1 oracle=$model storage=$storage $extra"
     -trace "events=$out/events,file=$out/qemu.trace")
{
    "$qemu" --version
    echo "hostfiles=$HOSTFILES_KEY kernel=$KVER"
    sha256sum "$VMLINUZ"
    printf '%q ' "${cmd[@]}"; printf '\n'
} | tee "$out/command.txt"
# Time the VM after admission, not while waiting for a KVM slot.
"$ROOT/tools/build/b" vm --kvm --mem 512 --max 30 --tag "iommu-$model-$storage" -- timeout 30s "${cmd[@]}" 2> "$out/qemu.stderr" || {
    cat "$out/qemu.stderr" >&2
    exit 1
}
python3 "$DIR/verify.py" "$model" "$KVER" "$out" "$storage" | tee "$out/result.txt"
rm "$out/initrd.gz" "$out"/scratch-*.raw "$out/supported-events"
