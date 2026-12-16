#!/usr/bin/env bash
# Claimed test (track W): the xHCI class-request protocol (xhci.fs usbCls*)
# end to end on a QEMU usb-storage disk, driven by os/usbclstest.fs
# (fw_cfg opt/fsc/usbclstest=1): usbClassRegisterIf match precedence +
# ATTACH interface/key, BULK_OUT (op 16) of a 128 KiB data phase as one
# request (chained TRBs across 64 KiB boundaries), BULK_IN reads and CSWs.
# The host then checks the written sectors in the disk image byte by byte.
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
W=${WORKDIR:-$ROOT/fakegpu/runs/test-os-usbcls-$$}
rm -rf "$W"; mkdir -p "$W"
IMG=$W/disk.img
truncate -s 4M "$IMG"
SKIP=0   # EFI=path: boot a prebuilt image instead of building the tree
if [ -n "${EFI:-}" ]; then cp "$EFI" "$W/fsc-fakegpu-vfio-BOOTX64.EFI"; SKIP=1; fi
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-200} SMP=${SMP:-1} MEMORY=2048 \
  SKIP_BUILD=$SKIP \
  QEMU_EXTRA="-device qemu-xhci,id=uxhci,addr=0x0a -drive if=none,id=ucd,format=raw,file=$IMG -device usb-storage,bus=uxhci.0,drive=ucd" \
  FW_CFG="name=opt/fsc/usbclstest,string=1" \
  DONE_RE='USBCLS\] TEST (PASS|FAIL)|KERNEL PANIC' \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
if grep -aq "KERNEL PANIC" "$log"; then grep -a -A10 "KERNEL PANIC" "$log" | clean | head -12; echo "FAIL: panic"; exit 1; fi
grep -a "\[USBCLS\]" "$log" | clean
grep -aq "\[USBCLS\] TEST PASS" "$log" || { echo "FAIL: OS self-test"; exit 1; }
# device side: LBA 100.. holds the pattern the OS wrote
python3 -I - "$IMG" <<'PY' || { echo "FAIL: disk image content"; exit 1; }
import sys
d = open(sys.argv[1], 'rb').read()[100 * 512: 100 * 512 + 131072]
bad = sum(1 for i, b in enumerate(d) if b != ((i * 7 + (i >> 9)) & 0xFF))
print(f"image: {len(d)} bytes at LBA 100, {bad} differ")
sys.exit(0 if len(d) == 131072 and bad == 0 else 1)
PY
echo "PASS: xHCI class requests (BULK_OUT chained TD, BULK_IN, match precedence) on usb-storage"
[ -n "${WORKDIR:-}" ] || rm -rf "$W"
