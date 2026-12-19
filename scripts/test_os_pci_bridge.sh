#!/usr/bin/env bash
# Claimed test (track V): the boot PCI table (os/pci_enum.fs) finds devices
# behind PCIe root ports and a PCIe-to-PCI bridge, and converted drivers use it.
# q35 topology:
#   00:xx pcie-root-port rp1 -> bus 1: nvme
#   00:xx pcie-root-port rp2 -> bus 2: pcie-pci-bridge -> bus 3: qemu-xhci + usb-kbd
# Modes:
#   fw        bridges numbered by the firmware (OVMF)
#   unconfig  fw_cfg opt/fsc/pci_unconfig: the OS clears the root ports' bus
#             numbers first, so it must number all three bridges itself
# Checks: [PCI] table reaches bus 3, the listing shows NVMe (01.08) on bus 1
# and xHCI (0c.03) on bus 3, ACPI routes the xHCI INTx through both bridges,
# the xHCI driver enumerates the keyboard, storage finds NVMe (when built in),
# and there is no panic.
set -u
ROOT="${ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF (b run)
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
WORK="${WORKDIR:-$ROOT/.cache/pci-bridge-test}/pcib.$$"
unset DISPLAY
rc=0
one() {
  local mode=$1 W="$WORK/$1"
  mkdir -p "$W/esp/EFI/BOOT"; cp "$EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
  cp "$OVMF_VARS" "$W/vars.fd"
  chmod u+w "$W/vars.fd"
  truncate -s 16M "$W/nv.img"
  local A=(-M q35 -drive if=pflash,format=raw,readonly=on,file="$OVMF_CODE"
    -drive if=pflash,format=raw,file="$W/vars.fd"
    -drive format=raw,file=fat:rw:"$W/esp",if=none,id=espd -device ide-hd,drive=espd,bootindex=0,bus=ide.5
    -device pcie-root-port,id=rp1,chassis=1,slot=1,addr=1
    -drive file="$W/nv.img",if=none,id=nvd,format=raw -device nvme,drive=nvd,serial=pcib1,bus=rp1
    -device pcie-root-port,id=rp2,chassis=2,slot=2,addr=2
    -device pcie-pci-bridge,id=pb,bus=rp2
    -device qemu-xhci,id=xh,bus=pb,addr=1 -device usb-kbd,bus=xh.0)
  [[ $mode = unconfig ]] && A+=(-fw_cfg name=opt/fsc/pci_unconfig,string=1)
  : > "$W/serial.raw"
  "$ROOT/tools/build/b" vm -- timeout 180s qemu-system-x86_64 "${A[@]}" -smp 1 -m 512 \
    -display none -vga none -net none -serial file:"$W/serial.raw" -no-reboot > "$W/qemu.out" 2>&1 &
  local qp=$!
  while kill -0 $qp 2>/dev/null; do
    if grep -aqE 'KERNEL PANIC|\[PANIC\]|\*\*\* system halted|\[XHCI\] Not found' "$W/serial.raw" ||
       { grep -aq "\[XHCI\] slot=" "$W/serial.raw" && grep -aq "\[acpi\] service ready" "$W/serial.raw"; }; then
      sleep 3; kill $qp 2>/dev/null; break
    fi
    sleep 1
  done
  wait $qp 2>/dev/null
  sed 's/\x1b\[[0-9;]*[a-zA-Z]//g' "$W/serial.raw" | tr -d '\r' > "$W/serial.txt"
  local L="$W/serial.txt" bad=0
  chk() { if grep -aqE "$1" "$L"; then echo "  ok: $2"; else echo "  FAIL: $2"; bad=1; fi; }
  echo "== $mode"
  grep -a "^\[PCI\] t\|cl=01.08\|cl=0c.03\|\[XHCI\] Found\|\[STOR\] nvme=\|\[acpi\] INTx 03:" "$L" | sed 's/^/  | /'
  chk '^\[PCI\] table: [0-9]+ functions, buses 0-([3-9]|[1-9][0-9])' "PCI table reaches bus 3"
  chk 'cl=01\.08 dev=1:0\.0' "NVMe listed on bus 1 (behind root port 1)"
  chk 'cl=0c\.03 dev=3:1\.0' "xHCI listed on bus 3 (root port 2 -> PCIe-PCI bridge)"
  # xHCI's INTA at slot 1 swizzles to INTB; bridge slot 0 keeps INTB.
  # Q35 routes slot 2's INTB to GSIH (23).
  chk '^\[acpi\] INTx 03:1\.0 pin 1 -> gsi 23 ' "ACPI swizzled xHCI INTx to GSI 23"
  chk '\[XHCI\] Running' "xHCI driver found the controller behind two bridges and started it"
  chk '\[XHCI\] slot=' "xHCI enumerated the keyboard"
  if [[ $mode = unconfig ]]; then
    chk '\[PCI\] test: cleared bus numbers of 2 root bridges' "root port bus numbers cleared"
    chk '^\[PCI\] table: .*bridges numbered 3' "OS numbered all three bridges"
  else
    chk '^\[PCI\] table: .*bridges numbered 0' "firmware numbering kept"
  fi
  if grep -aq '\[STOR\] nvme=' "$L"; then chk '\[STOR\] nvme=1' "storage found the NVMe behind the root port"; fi
  if grep -aEm1 -A3 'KERNEL PANIC|\[PANIC\]|\*\*\* system halted' "$L"; then echo "  FAIL: kernel panic"; bad=1; fi
  if [[ $bad = 0 ]]; then echo "$mode: PASS"; rm -rf "$W"; else echo "$mode: FAIL (log $L)"; rc=1; fi
}
one fw
one unconfig
[[ $rc = 0 ]] && echo "PASS: PCI table behind bridges" && rmdir "$WORK" 2>/dev/null
exit $rc
