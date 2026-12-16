#!/usr/bin/env bash
# Desktop recording showcase (track E): boot J's C1 desktop (two windows) on
# stock QEMU (virtio-gpu or bochs-display), record the composed screen with
# the SW H.264 encoder while QMP drives the mouse/keyboard (focus Notes, type,
# drag About around), export screen.h264 + screen.mp4 as a record stream on
# COM2, rebuild them on the host and verify with ffmpeg + verify_rec-style
# checks (decode clean, frame count; PSNR of the first frame vs a screendump).
# usage: record_desktop.sh DEV(virtio|bochs) OUTDIR [MODE(1 full NV12 | 2 half BGRA)] [SECS] [FPS]
set -uo pipefail
DEV=$1; OUT=$2; MODE=${3:-1}; SECS=${4:-15}; FPS=${5:-10}
ROOT=/home/dave/Dev/fsc
EFI=${EFI:?EFI}
QEMU=${QEMU:-/usr/bin/qemu-system-x86_64}
OVMF=${OVMF:-/usr/share/OVMF/OVMF_CODE_4M.fd}
DRV=${DRV:-/home/dave/Dev/fsc/.cache/J-c1s/scripts/qmp_drive.py}
X=${X:-/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackE/v2/harness/h264/sink_extract.py}
d="$OUT/$DEV"; rm -rf "$d"; mkdir -p "$d/esp/EFI/BOOT"
cp "$EFI" "$d/esp/EFI/BOOT/BOOTX64.EFI"; chmod u+w "$d/esp/EFI/BOOT/BOOTX64.EFI"
truncate -s 16M "$d/disk.img"
case $DEV in
    virtio) G=(-vga none -device virtio-gpu-pci) ;;
    bochs)  G=(-vga none -device bochs-display) ;;
esac
# QENC=1: offer the "qemu" paravirtual encoder (ivshmem region + host
# ffmpeg daemon); the recorder picks it over the CPU encoder.
QE=(); QD=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackE/v2/harness/rec/qemuenc.py
if [[ ${QENC:-0} == 1 ]]; then
    python3 -I "$QD" create "$d/qenc.mem" --mb 64 --slots 4 || exit 1
    QE=(-object memory-backend-file,id=qenc,share=on,mem-path="$d/qenc.mem",size=64M -device ivshmem-plain,memdev=qenc)
fi
ACC=(); [[ ${KVM:-1} == 1 && -w /dev/kvm ]] && ACC=(-enable-kvm -cpu host)
VMW=("$ROOT/tools/build/b" vm ${ACC:+--kvm} --tag "rec-desktop $DEV" --); [[ -n ${NOB:-} ]] && VMW=(nice)
"${VMW[@]}" timeout ${TIMEOUT:-900} "$QEMU" "${ACC[@]}" -machine q35 -smp ${SMP:-2} -m 1024 \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
    -drive format=raw,file=fat:rw:"$d/esp" "${G[@]}" -display none \
    -device qemu-xhci,id=xhci \
    -drive file="$d/disk.img",if=none,id=d0,format=raw -device virtio-blk-pci,drive=d0 \
    -fw_cfg name=opt/fsc/windows,string=1 -fw_cfg name=opt/fsc/recdesk,string="$MODE,,$SECS,,$FPS" \
    -serial file:"$d/serial.log" -chardev file,id=rec,path="$d/rec.bin" -device isa-serial,chardev=rec \
    "${QE[@]}" -qmp unix:"$d/qmp.sock",server=on,wait=off -no-reboot > "$d/qemu.out" 2>&1 &
qpid=$!
if [[ ${QENC:-0} == 1 ]]; then
    python3 -I "$QD" serve "$d/qenc.mem" --keep "$d/src" --log "$d/qemuenc.log" --until-pid $qpid &
fi
steps=( 'wait:\[WIN\] notes window sid:300' 'wait:\[WIN\] about window sid:60' 'wait:\[PS2M\] mouse ready:60'
        'wait:\[CAP\] start:120' sleep:1 )
# glide onto Notes (-340,0 in 17 steps), click, type two lines slowly
for i in $(seq 17); do steps+=( 'mouse:-20,0' sleep:0.08 ); done
steps+=( click:left sleep:0.5 'keys:hello fsc\n' sleep:0.8 'keys:recording the desktop\n' sleep:0.8 'keys:h264 sw encoder\n' sleep:1 )
# onto About's title bar (+500,-260 in 20 steps), drag it around in a loop
for i in $(seq 20); do steps+=( 'mouse:25,-13' sleep:0.05 ); done
steps+=( press:left sleep:0.3 )
for i in $(seq 15); do steps+=( 'mouse:-8,6' sleep:0.1 ); done
for i in $(seq 15); do steps+=( 'mouse:-6,-4' sleep:0.1 ); done
for i in $(seq 15); do steps+=( 'mouse:10,2' sleep:0.1 ); done
steps+=( release:left sleep:0.5 shot:mid )
for i in $(seq 10); do steps+=( 'mouse:-30,15' sleep:0.1 ); done
steps+=( 'wait:\[REC\] DONE:1200' sleep:5 shot:end quit )
QMP_PID=$qpid python3 -I "$DRV" "$d/qmp.sock" "$d/serial.log" "$d" "${steps[@]}" > "$d/drive.out" 2>&1
wait $qpid 2>/dev/null
grep -a '\[REC\]\|\[CAP\]\|\[ENC\]\|PANIC' "$d/serial.log" | grep -v '\[REC\] F ' | tail -15
[[ ${NOX:-0} == 1 ]] && exit 0
python3 -I "$X" "$d/rec.bin" "$d" || exit 1
wait
rm -f "$d/qenc.mem"
# verify_rec against the host-side source frames (qemu backend: the exact
# frames the OS handed the encoder, in seq order): clean decode, frame count,
# per-frame PSNR
if [[ ${QENC:-0} == 1 && -f "$d/src/source-1.raw" ]]; then
    hdr=$(head -1 "$d/src/frames-1.tsv"); W=$(sed 's/.*w=\([0-9]*\).*/\1/' <<<"$hdr"); H=$(sed 's/.*h=\([0-9]*\).*/\1/' <<<"$hdr"); PF=$(sed 's/.*fmt=\([a-z0-9]*\).*/\1/' <<<"$hdr")
    ns=$(( $(wc -l < "$d/src/frames-1.tsv") - 2 ))
    CSC=format=yuv420p; [[ $PF == bgra ]] && CSC=scale=out_color_matrix=bt709:out_range=tv,format=yuv420p
    h264=$(ls "$d"/*.h264 | head -1)
    python3 -I /home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackE/v2/harness/rec/psnr_seq.py "$(ls "$d"/*.h264 | head -1)" "$d/src/source-1.raw" $W $H $PF
fi
