#!/usr/bin/env bash
# Boot our OS on q35 + OVMF with X's AX211 model (fsc-pci-model at 00:14.3) and
# the Air; ESP = vvfat dir on ICH9 AHCI holding BOOTX64.EFI + the firmware.
# Env: NAME, EFI, SECS (default 240), MODEL_ARGS, ENV_SPEC
set -uo pipefail
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackWF
R=/home/dave/Dev/fsc
export TMPDIR=$S/tmp; mkdir -p $TMPDIR
unset DISPLAY WAYLAND_DISPLAY
NAME=${NAME:-iwl}
W=$S/runs/$NAME; rm -rf $W; mkdir -p $W/esp/EFI/BOOT
EFI=${EFI:-$S/efi/BOOTX64.EFI}
cp $EFI $W/esp/EFI/BOOT/BOOTX64.EFI
# firmware the way the fwsvc wants it: ESP:/firmware/<linux name>
mkdir -p $W/esp/firmware/mediatek
cp $S/dl/fw/intel/iwlwifi/* $W/esp/firmware/
cp $S/dl/fw/mediatek/* $W/esp/firmware/mediatek/
FWF=$S/dl/fw/intel/iwlwifi/iwlwifi-so-a0-gf-a0-89.ucode
CHIP=${CHIP:-iwl}
if [[ $CHIP = mt ]]; then
  cp $S/mtree/fakewifi/NativeMt7922/out/libfakewifi_mt7922.so $W/model.so || exit 3
else
  cp $S/mtree/fakewifi/Native/out/libfakewifi_iwl.so $W/model.so
fi
QEMU=$R/fakegpu/qemu/prefix/bin/qemu-system-x86_64
if [[ $CHIP = mt ]]; then ARGS="--hw-lint ${MODEL_ARGS:-}"; DEVX="addr=05.0"; else ARGS="--fw $FWF --platform adl-p ${MODEL_ARGS:-}"; DEVX="addr=14.3"; fi
[[ -n "${ENV_SPEC:-}" ]] && { printf '%s\n' "$ENV_SPEC" >$W/env.txt; ARGS="$ARGS --env-file $W/env.txt"; }
# GPT disk with one FAT32 ESP: EFI/BOOT/BOOTX64.EFI + firmware
export MTOOLS_SKIP_CHECK=1
python3 -I $R/scripts/storage/gptmake.py $W/disk.img 128 512 "EFI system:esp:1:100" > $W/layout
ESPOFF=$(grep "^EFI system=" $W/layout | cut -d= -f2 | cut -d: -f1)
truncate -s 100M $W/esp.fat; mkfs.fat -F 32 -S 512 -s 1 -n EFI $W/esp.fat >/dev/null
mcopy -s -i $W/esp.fat $W/esp/* ::
dd if=$W/esp.fat of=$W/disk.img bs=1M seek=$((ESPOFF >> 20)) conv=notrunc,sparse status=none
rm -rf $W/esp.fat $W/esp
cp /usr/share/OVMF/OVMF_VARS_4M.fd $W/vars.fd
XHCI=(); [[ $CHIP = iwl ]] && XHCI=(-device qemu-xhci,addr=14.0,multifunction=on)
FWC=(); [[ -n "${WIFITEST:-}" ]] && FWC=(-fw_cfg "name=opt/fsc/wifitest,string=$WIFITEST")
ACC="-accel tcg"; [[ "${KVM:-0}" = 1 ]] && { ACC="-accel kvm -cpu host"; export B_KVM=1; }
CMD=($QEMU -machine q35 $ACC -m 1024 -smp 1
  -drive if=pflash,format=raw,readonly=on,file=/usr/share/OVMF/OVMF_CODE_4M.fd
  -drive if=pflash,format=raw,file=$W/vars.fd
  -drive if=none,id=esp,format=raw,file=$W/disk.img -device ide-hd,drive=esp,bus=ide.0
  -netdev user,id=n0
  "${XHCI[@]}"
  -device "fsc-pci-model,id=wifi0,model=$W/model.so,netdev=n0,mac=02:00:00:00:11:01,log=$W/model.log,$DEVX,args=$ARGS"
  "${FWC[@]}"
  -vga none -display none -monitor unix:$W/monitor.sock,server=on,wait=off -serial file:$W/serial.log -no-reboot)
printf '%q ' "${CMD[@]}" >$W/cmdline.txt
$R/tools/build/b vm hold --pid $BASHPID --max $((${SECS:-240}+60)) --tag "WF iwl $NAME" >/dev/null 2>&1 || true
python3 -I $R/fakewifi/Mt7922/harness/mt7922_ctl.py $W/serial.log $W/monitor.sock wifi0 $W/ctl.log 2>>$W/ctl.log &
ctl=$!
timeout ${SECS:-240} "${CMD[@]}" </dev/null >$W/qemu.out 2>$W/qemu.stderr
kill $ctl 2>/dev/null
rm -rf $W/disk.img $W/model.so $W/vars.fd
echo "== serial (WF lines)"; grep -a "\[MT7922\]\|\[IWL\]\|\[WLAN\]\|\[WPA\]\|\[WIFITEST\]\|\[ctl\]\|\[FW\]\|PANIC\|panic\|#GP\|#PF\|exception" $W/serial.log | head -${LINES_MAX:-120}
echo "== model.log tail"; tail -5 $W/model.log 2>/dev/null
