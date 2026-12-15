#!/usr/bin/env bash
# usage: run_qemu.sh EFI RUNDIR [timeout]  (track V storage tests; headless, VM-slot gated)
# env: MACH=pc|q35 SMP=n MEM=mb NVME="img1[:opts] img2" (each a controller; opts appended to -device nvme)
#      AHCI="img1 img2" (q35: ICH9 AHCI ports; pc: -device ahci)  BOOT=esp|nvme|ahci  EXTRA="..."
EFI=$1; W=$2; T=${3:-60}
unset DISPLAY
mkdir -p $W
exec 9>$W/.lock; flock -n 9 || { echo "run.sh: $W is busy" >&2; exit 75; }
MACH=${MACH:-q35}; SMP=${SMP:-1}; MEM=${MEM:-512}; BOOT=${BOOT:-esp}
A=(-drive if=pflash,format=raw,readonly=on,file=/usr/share/OVMF/OVMF_CODE_4M.fd)
# private VARS store, so firmware never falls back to writing NvVars onto a test disk's ESP
cp /usr/share/OVMF/OVMF_VARS_4M.fd $W/vars.fd; A+=(-drive if=pflash,format=raw,file=$W/vars.fd)
if [ "$MACH" = q35 ]; then A+=(-M q35); fi
[ "${HOLE64:-1}" = 0 ] && { [ "$MACH" = q35 ] && A+=(-global q35-pcihost.pci-hole64-size=0) || A+=(-global i440FX-pcihost.pci-hole64-size=0); }
if [ "$BOOT" = esp ]; then
  mkdir -p $W/esp/EFI/BOOT; cp $EFI $W/esp/EFI/BOOT/BOOTX64.EFI
  if [ "$MACH" = q35 ]; then ESPBUS=",bus=ide.5"; else ESPBUS=""; fi
  if [ "${ESPLEGACY:-0}" = 1 ]; then A+=(-drive format=raw,file=fat:rw:$W/esp)
  else A+=(-drive format=raw,file=fat:rw:$W/esp,if=none,id=espd -device ide-hd,drive=espd,bootindex=0$ESPBUS); fi
fi
NVBOOT=""; [ "$BOOT" = nvme ] && NVBOOT=",bootindex=0"
AHBOOT=""; [ "$BOOT" = ahci ] && AHBOOT=",bootindex=0"
i=0
for d in $NVME; do
  img=${d%%:*}; opts=""; [ "$img" != "$d" ] && opts=",${d#*:}"
  A+=(-drive file=$img,if=none,id=nvd$i,format=raw -device nvme,drive=nvd$i,serial=fscnv$i$opts$([ $i = 0 ] && echo "$NVBOOT"))
  i=$((i+1))
done
j=0
if [ -n "$AHCI" ]; then
  if [ "$MACH" = q35 ]; then bus=ide; else A+=(-device ahci,id=ahci0); bus=ahci0; fi
  for d in $AHCI; do
    A+=(-drive file=$d,if=none,id=sd$j,format=raw -device ide-hd,drive=sd$j,bus=$bus.$j$([ $j = 0 ] && echo "$AHBOOT"))
    j=$((j+1))
  done
fi
A+=($EXTRA)
: > $W/serial.raw
"$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)/tools/build/b" vm --weight $SMP -- timeout ${T}s qemu-system-x86_64 "${A[@]}" -smp $SMP -m $MEM -display none -vga none -net none \
  -serial file:$W/serial.raw -no-reboot > $W/qemu.out 2>&1 &
QP=$!
# stop early once the storage manager and the firmware service self-test are
# done (STOP="" disables; '|' separates strings that must all appear)
STOP=${STOP-"[STOR] DONE|[FW] self-test"}
stop_seen() { local IFS='|' x; for x in $STOP; do grep -aqF "$x" $W/serial.raw || return 1; done; return 0; }
while kill -0 $QP 2>/dev/null; do
  if [ -n "$STOP" ] && stop_seen; then sleep 2; kill $QP 2>/dev/null; break; fi
  sleep 1
done
wait $QP; echo "qemu rc=$?"
sed 's/\x1b\[[0-9;]*[a-zA-Z]//g' $W/serial.raw | tr -d '\r' > $W/serial.txt
