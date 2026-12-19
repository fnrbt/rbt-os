#!/usr/bin/env bash
# Storage oracle test (track V): NVMe / AHCI drivers + block layer + FAT32.
# usage: scripts/storage/test_storage.sh [CONFIG...]   (default: q35-nvme pc-ahci q35-foreign)
#   CONFIG: q35-nvme q35-nvme-smp4 pc-nvme q35-nvme-4kn q35-ahci pc-ahci
#           q35-rawfat q35-foreign q35-jfs boot-nvme boot-ahci
#           q35-nvme-recovery q35-ahci-recovery (stall one write, reset, verify raw data)
#   q35-{nvme,ahci}-{vtd,amdvi} (translated DMA, permission/lifetime tests and real disk I/O)
#   q35-nvme-{vtd,amdvi}-ir (also remapped MSI-X delivery and rejection)
# Each config boots the OS EFI (B_PIN_EFI, else `tools/build/b path efi`)
# under QEMU with a generated test disk, then checks on the host:
#   - every host-written file the OS read has the host's CRC;
#   - the OS read its own BOOTX64.EFI from the disk's ESP (CRC);
#   - fsck.fat -n is clean and every OS-written file is byte-exact (mtools);
#   - every partition not named FSCTEST-* (and the GPT) is unchanged;
#   - the OS self-test verdict.
# Disks: GPT with ESP + FSCTEST-FAT + FSCTEST-RAW + "Linux data" (or JFS,
# raw whole-disk FAT labelled FSCTEST, or a foreign layout that must stay
# untouched). The OS only writes to FSCTEST-marked partitions/volumes.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
S="$ROOT/scripts/storage"
WORK="${WORKDIR:-$ROOT/.cache/storage-test}/storage.$$"
mkdir -p "$WORK"
# The image under test: B_PIN_EFI when set (it must exist: a failed build
# is a FAIL, never a fallback to another EFI), else `b path efi`.
if [[ -n ${B_PINNED:-}${B_PIN_EFI:-}${B_PIN_EFI_COMPILER:-} ]]; then
  [[ ${B_PIN_EFI_COMPILER:-} == rbt ]] || { echo 'FAIL: expected a native RBT EFI pin'; exit 2; }
  EFI=${B_PIN_EFI:-}
  [[ -s "$EFI" ]] || { echo "FAIL: EFI BUILD FAILED (B_PIN_EFI=$EFI missing or empty)"; exit 2; }
else
  EFI="$("$ROOT/tools/build/b" path efi | tail -1)" || EFI=""
  [[ -s "$EFI" ]] || { echo "FAIL: EFI BUILD FAILED (tools/build/b path efi)"; exit 2; }
fi
echo "EFI: $EFI sha256=$(sha256sum < "$EFI" | cut -c1-16) built=$(date -r "$EFI" '+%F %T')"
cp "$EFI" "$WORK/os.efi"; EFI="$WORK/os.efi"
CONFIGS=("$@"); ((${#CONFIGS[@]})) || CONFIGS=(q35-nvme pc-ahci q35-foreign)
img() { local f="$WORK/img/$1-$2.img"; mkdir -p "$WORK/img"
  [[ -f "$f" ]] || bash "$S/mkimg.sh" "$f" "$2" "$1" "$EFI" >/dev/null || return 1; echo "$f"; }
one() {
  local n=$1 R="$WORK/$1" kind=full ss=512 disk=nvme limit=600 env=() verify=()
  mkdir -p "$R"
  case $n in
    q35-nvme) ;; q35-nvme-smp4) env=(SMP=4) ;; pc-nvme) env=(MACH=pc) ;;
    q35-nvme-vtd|q35-nvme-vtd-ir|q35-nvme-amdvi|q35-nvme-amdvi-ir|q35-ahci-vtd|q35-ahci-amdvi)
      local model=${n%-ir} dev events profile ir=()
      model=${model##*-}
      disk=${n#q35-}; disk=${disk%%-*}
      if [[ $n = *-ir ]]; then ir=(Q35_MACHINE_OPTS=,kernel-irqchip=split); fi
      if [[ $model == vtd ]]; then
        dev=intel-iommu,caching-mode=on,intremap=off
        events='vtd_dmar_translate vtd_dmar_fault vtd_fault_disabled'
      else
        dev=amd-iommu,dma-remap=on,intremap=off
        events='amdvi_translation_result amdvi_iotlb_hit amdvi_page_fault amdvi_invalid_dte amdvi_mode_invalid amdvi_dte_get_fail amdvi_get_pte_hwerror'
      fi
      if [[ $disk = ahci ]]; then
        profile=iommu-ahci
        events+=" ahci_port_write dma_blk_io dma_complete"
        limit=120
      else
        profile=iommu
        events+=" pci_nvme_map_prp"
      fi
      local irflag=
      if [[ $n == q35-nvme-vtd-ir ]]; then
        dev=intel-iommu,caching-mode=on,intremap=on
        events+=' vtd_ir_enable vtd_ir_irte_get vtd_ir_remap vtd_ir_remap_msi_req msix_write_config pci_nvme_irq_msix pci_nvme_irq_masked'
        irflag='-fw_cfg name=opt/fsc/vtd-ir,string=1'
      elif [[ $n == q35-nvme-amdvi-ir ]]; then
        dev=amd-iommu,dma-remap=on,intremap=on
        events+=' amdvi_intr_inval amdvi_ir_remap_msi_req amdvi_ir_irte amdvi_ir_irte_val amdvi_ir_remap_msi amdvi_ir_target_abort amdvi_ir_err amdvi_mem_ir_write'
        irflag='-fw_cfg name=opt/fsc/amdvi-ir,string=1'
      fi
      printf '%s\n' $events > "$R/events"
      env=(MACH=q35 "BOOT=$disk" MEM=512 "${ir[@]}" "EXTRA=-device $dev -fw_cfg name=opt/fsc/$profile,string=$model -fw_cfg name=opt/fsc/iommu-test,string=1 $irflag -trace events=$R/events,file=$R/trace") ;;
    q35-nvme-4kn) ss=4096 ;; q35-ahci) disk=ahci ;; pc-ahci) disk=ahci; env=(MACH=pc) ;;
    q35-rawfat) kind=rawfat ;; q35-foreign) kind=foreign ;; q35-jfs) kind=jfs ;;
    boot-nvme) env=(BOOT=nvme) ;; boot-ahci) disk=ahci; env=(BOOT=ahci) ;;
    q35-nvme-recovery|q35-ahci-recovery)
      disk=${n#q35-}; disk=${disk%-recovery}; kind=rawonly; limit=90
      env=("STORAGE_STALL=$disk" MACH=q35 SMP=1 BOOT=esp)
      verify=(--recovery "$disk") ;;
    *) echo "$n: unknown config"; return 1 ;;
  esac
  local base; base=$(img $kind $ss) || { echo "$n: FAIL (image)"; return 1; }
  cp --sparse=always "$base" "$R/d.img"; cp "$base.meta" "$R/d.img.meta"; ln -sfn "$base.parts" "$R/d.img.parts"
  local o=""; [[ $ss = 4096 ]] && o=":logical_block_size=4096,physical_block_size=4096"
  if [[ -n ${model:-} ]]; then o=:bus=pcie.0,addr=06.0; fi
  if [[ $disk = nvme ]]; then env+=("NVME=$R/d.img$o"); else env+=("AHCI=$R/d.img"); fi
  if ! env "${env[@]}" bash "$S/run_qemu.sh" "$EFI" "$R" "$limit" > "$R/run.log" 2>&1; then
    echo "$n: FAIL (QEMU session)"; cat "$R/run.log"; return 1
  fi
  if ! grep -aq '\[STOR\] DONE' "$R/serial.txt"; then echo "$n: FAIL (no [STOR] DONE; see $R/serial.txt)"; return 1; fi
  if [[ -n ${model:-} ]]; then
    local label=VT-d marker markers=('revoked write blocked' 'remap verified' 'payload unmapped')
    [[ $model != amdvi ]] || label=AMD-Vi
    if [[ $disk = ahci ]]; then
      python3 -I "$S/verify_ahci_dma.py" "$model" "$R/trace" || return 1
      markers=("$label translated AHCI" 'AHCI write permission enforced' 'AHCI revoked write blocked' 'AHCI read permission enforced' 'AHCI remap verified' 'AHCI payload unmapped')
    else
      python3 -I "$S/verify_dma.py" "$model" "$R/trace" || return 1
      markers+=("$label translated NVMe")
    fi
    if [[ $n == q35-nvme-vtd-ir ]]; then
      markers+=('wrong-source interrupt blocked' 'remapped interrupt delivered')
      grep -q 'vtd_ir_enable enable 1' "$R/trace" || return 1
      grep -q 'vtd_ir_irte_get index 1 ' "$R/trace" || return 1
      grep -q 'vtd_ir_remap index 0 ' "$R/trace" || return 1
    elif [[ $n == q35-nvme-amdvi-ir ]]; then
      markers+=('revoked interrupt blocked' 'remapped interrupt delivered')
      python3 -I "$S/verify_amdvi_irq.py" "$R/trace" || return 1
    fi
    for marker in "${markers[@]}"; do
      grep -aFm1 "[IOMMU] $marker" "$R/serial.txt" || { echo "$n: missing $marker ($R)"; return 1; }
    done
  fi
  if python3 -I "$S/verify.py" "$R/d.img" "$R/serial.txt" "$EFI" "${verify[@]}" > "$R/verify.txt" 2>&1; then
    echo "$n: PASS"; rm -f "$R/d.img"; return 0
  else echo "$n: FAIL"; grep -v '^PASS' "$R/verify.txt"; return 1; fi
}
# images first (serially), then the boots in parallel
for c in "${CONFIGS[@]}"; do
  case $c in q35-nvme-4kn) img full 4096 ;; q35-rawfat) img rawfat 512 ;; q35-foreign) img foreign 512 ;;
             q35-jfs) img jfs 512 ;; q35-nvme-recovery|q35-ahci-recovery) img rawonly 512 ;;
             *) img full 512 ;; esac >/dev/null || { echo "FAIL: image for $c"; exit 1; }
done
rc=0; pids=()
for c in "${CONFIGS[@]}"; do one "$c" > "$WORK/$c.result" 2>&1 & pids+=($!); done
for p in "${pids[@]}"; do wait $p || rc=1; done
cat "$WORK"/*.result
if ((rc == 0)); then echo PASS; rm -rf "$WORK/img"; else echo "FAIL (work dir $WORK)"; fi
exit $rc
