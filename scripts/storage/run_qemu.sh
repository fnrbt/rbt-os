#!/usr/bin/env bash
# usage: run_qemu.sh EFI RUNDIR [timeout [QEMU_ARG ...]]  (headless, VM-slot gated)
# env: MACH=pc|q35 SMP=n MEM=mb NVME="img1[:opts] img2" (each a controller; opts appended to -device nvme)
#      AHCI="img1 img2" (q35: ICH9 AHCI ports; pc: -device ahci)  BOOT=esp|nvme|ahci  EXTRA="..."
#      QEMU_BIN selects a QEMU binary (default qemu-system-x86_64 on PATH).
#      STORAGE_STALL=nvme|ahci holds the first write to the sole q35 test disk.
#      STORAGE_DURABILITY_IMAGE instead holds the first cache flush and
#      compares the live disk to this independently prepared expected image.
S=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
EFI=$1; W=$2; T=${3:-60}; stall=${STORAGE_STALL:-}
unset DISPLAY
mkdir -p "$W" || exit 1
W=$(cd "$W" && pwd) || exit 1
exec 9>"$W/.lock"; flock -n 9 || { echo "run_qemu.sh: $W is busy" >&2; exit 75; }
source "$S/../hostfiles.sh"   # pinned OVMF (b run)
MACH=${MACH:-q35}; SMP=${SMP:-1}; MEM=${MEM:-512}; BOOT=${BOOT:-esp}
if [[ -n $stall ]]; then
  case $stall in
    nvme) [[ -n $NVME && $NVME != *' '* && -z $AHCI ]] || exit 2; trace=pci_nvme_mmio_stopped ;;
    ahci) [[ -n $AHCI && $AHCI != *' '* && -z $NVME ]] || exit 2; trace=ahci_reset_port ;;
    *) exit 2 ;;
  esac
  [[ $MACH = q35 && $BOOT = esp ]] || exit 2
fi
A=(-drive if=pflash,format=raw,readonly=on,file=$OVMF_CODE)
# private VARS store, so firmware never falls back to writing NvVars onto a test disk's ESP
cp "$OVMF_VARS" $W/vars.fd; chmod u+w $W/vars.fd; A+=(-drive if=pflash,format=raw,file=$W/vars.fd)
if [ "$MACH" = q35 ]; then A+=(-M "q35${Q35_MACHINE_OPTS:-}"); fi
[ "${HOLE64:-1}" = 0 ] && { [ "$MACH" = q35 ] && A+=(-global q35-pcihost.pci-hole64-size=0) || A+=(-global i440FX-pcihost.pci-hole64-size=0); }
if [ "$BOOT" = esp ]; then
  mkdir -p $W/esp/EFI/BOOT; cp $EFI $W/esp/EFI/BOOT/BOOTX64.EFI
  if [ "$MACH" = q35 ]; then ESPBUS=",bus=ide.5"; else ESPBUS=""; fi
  if [ "${ESPLEGACY:-0}" = 1 ]; then A+=(-drive format=raw,file=fat:rw:$W/esp)
  else A+=(-drive format=raw,file=fat:rw:$W/esp,if=none,id=espd -device ide-hd,drive=espd,bootindex=0$ESPBUS); fi
fi
NVBOOT=""; [ "$BOOT" = nvme ] && NVBOOT=",bootindex=0"
AHBOOT=""; [ "$BOOT" = ahci ] && AHBOOT=",bootindex=0"
fault_image=
add_disk() {
  if [[ -n $stall ]]; then
    fault_image=$(realpath -- "$1")
    A+=(-blockdev "driver=nbd,node-name=$2,server.type=unix,server.path=fault-nbd.sock,export=recovery")
  else
    A+=(-drive "file=$1,if=none,id=$2,format=raw")
  fi
}
i=0
for d in $NVME; do
  img=${d%%:*}; opts=""; [ "$img" != "$d" ] && opts=",${d#*:}"
  add_disk "$img" "nvd$i"
  A+=(-device nvme,drive=nvd$i,serial=fscnv$i$opts$([ $i = 0 ] && echo "$NVBOOT"))
  i=$((i+1))
done
j=0
if [ -n "$AHCI" ]; then
  if [ "$MACH" = q35 ]; then bus=ide; else A+=(-device ahci,id=ahci0); bus=ahci0; fi
  for d in $AHCI; do
    # QEMU reserves sd0 for the default SD BlockBackend, including when
    # -blockdev supplies the stalled AHCI disk rather than -drive.
    add_disk "$d" "ata_disk$j"
    A+=(-device ide-hd,drive=ata_disk$j,bus=$bus.$j$([ $j = 0 ] && echo "$AHBOOT"))
    j=$((j+1))
  done
fi
A+=($EXTRA "${@:4}")
if [[ -n $stall ]]; then
  profile=storage_recovery
  [[ -z ${STORAGE_DURABILITY_IMAGE:-} ]] || profile=storage_durability
  A+=(-fw_cfg "opt/fsc/$profile,string=1" -trace "enable=$trace")
fi
: > "$W/serial.raw"
# The session deadline starts after VM admission. STOP='' waits for QEMU exit.
STOP=${STOP-"[STOR] DONE|[FW] self-test"}
if [[ $STOP == *"[FW] self-test"* ]]; then
  A+=(-fw_cfg name=opt/fsc/fw-selftest,string=1)
fi
"$S/../../tools/build/b" vm --weight "$SMP" --mem "$MEM" --max "$T" -- \
  python3 -I "$S/qemu_session.py" "$W" "$T" "$STOP" "$stall" "$fault_image" \
  "${QEMU_BIN:-qemu-system-x86_64}" "${A[@]}" -smp "$SMP" -m "$MEM" -display none -vga none -net none \
  -serial "file:$W/serial.raw" -no-reboot
rc=$?
sed 's/\x1b\[[0-9;]*[a-zA-Z]//g' "$W/serial.raw" | tr -d '\r' > "$W/serial.txt"
exit "$rc"
