#!/usr/bin/env bash
# Run under tools/build/b run. --triple adds a second NVMe requester.
set -euo pipefail
S=$(cd -- "$(dirname -- "$0")" && pwd)
: "${B_PIN_EFI:?Expected a pinned RBT EFI image}"
[[ ${B_PIN_EFI_COMPILER:-} == rbt && -s $B_PIN_EFI ]]
profile=dual
if [[ ${1:-} = --triple ]]; then profile=triple; shift; fi
[[ $# -gt 0 ]] || set -- vtd amdvi
base=${WORKDIR:-$S/../../.cache/storage-test}
mkdir -p "$base"
base=$(cd "$base" && pwd)

for model in "$@"; do
    case $model in
        vtd)
            unit=intel-iommu,caching-mode=on,intremap=off
            events=(vtd_dmar_translate vtd_dmar_fault vtd_fault_disabled vtd_inv_desc_iotlb_domain) ;;
        amdvi)
            unit=amd-iommu,dma-remap=on,intremap=off
            events=(amdvi_translation_result amdvi_iotlb_hit amdvi_page_fault amdvi_invalid_dte
                    amdvi_mode_invalid amdvi_dte_get_fail amdvi_get_pte_hwerror amdvi_pages_inval) ;;
        *) echo "Unknown IOMMU model: $model" >&2; exit 2 ;;
    esac
    R=$(mktemp -d "$base/iommu-$profile-$model.XXXXXXXX")
    echo "$profile $model logs: $R"
    python3 -I "$S/gptmake.py" "$R/nvme.raw" 42 512 'EFI system:esp:1:36' 'FSCTEST-RAW:linux:38:1' > "$R/nvme.layout"
    # The generic dma_blk_io trace has no BDF. Place the AHCI test page
    # beyond both NVMe disks so no other disk access can alias its offset.
    python3 -I "$S/gptmake.py" "$R/ahci.raw" 56 512 'FSCTEST-RAW:linux:54:1' > "$R/ahci.layout"
    nvmes="$R/nvme.raw:bus=pcie.0,addr=06.0"
    images=("$R/nvme.raw" "$R/ahci.raw")
    cfg=()
    if [[ $profile = triple ]]; then
        python3 -I "$S/gptmake.py" "$R/nvme-peer.raw" 50 512 'FSCTEST-RAW:linux:48:1' > "$R/nvme-peer.layout"
        nvmes+=" $R/nvme-peer.raw:bus=pcie.0,addr=07.0"
        images+=("$R/nvme-peer.raw")
        cfg+=(-fw_cfg name=opt/fsc/iommu-triple,string=1)
    fi
    # Boot from NVMe so the only SATA device is the port 0 test disk.
    esp="$R/nvme.raw@@1048576"
    mkfs.fat --offset=2048 -F 32 -n EFI "$R/nvme.raw" 36864
    mmd -i "$esp" ::EFI ::EFI/BOOT
    mcopy -i "$esp" "$B_PIN_EFI" ::EFI/BOOT/BOOTX64.EFI
    sha256sum "${images[@]}" > "$R/before.sha256"
    printf '%s\n' "${events[@]}" pci_nvme_read pci_nvme_write pci_nvme_map_prp dma_blk_io dma_complete > "$R/events"
    MACH=q35 BOOT=nvme MEM=512 STOP='[STOR] DONE' \
      NVME="$nvmes" AHCI="$R/ahci.raw" \
      bash "$S/run_qemu.sh" "$B_PIN_EFI" "$R" 45 \
        -device "$unit" -fw_cfg "name=opt/fsc/iommu,string=$model" \
        -fw_cfg "name=opt/fsc/iommu-ahci,string=$model" -fw_cfg name=opt/fsc/iommu-test,string=1 \
        "${cfg[@]}" -trace "events=$R/events,file=$R/trace"
    python3 -I "$S/verify_dual_dma.py" "$model" "$R" "$profile"
    rm "${images[@]}" "$R/vars.fd"
done
