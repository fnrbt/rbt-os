#!/usr/bin/env bash
# Screen recording end to end (track E): the OS records 3 s (30 frames at
# 10 fps, 320x240) of the scripted capture scene through the encoder service
# (software H.264 backend) and writes screen.h264 to the FSCTEST-JFS
# partition via VFS/JFS on NVMe; the host extracts the file from the disk
# image and verifies it with ffmpeg (harness/h264/verify_rec.py: clean
# decode, Constrained Baseline 320x240 BT.709, frame count, PSNR vs golden
# frames).
# usage: scripts/h264/test_record.sh [virtio|std]   (display device; default virtio = virtio-gpu)
# env: B_PIN_EFI / EFI (else tools/build/b path efi), WORKDIR, TIMEOUT (s), SMP, MIN_FRAMES, PSNR_MIN
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DEV=${1:-virtio}
W="${WORKDIR:-$ROOT/.cache/h264-rec}/rec-$DEV.$$"
mkdir -p "$W"
EFI="${EFI:-${B_PIN_EFI:-}}"
[[ -s "$EFI" ]] || EFI="$("$ROOT/tools/build/b" path efi | tail -1)"
[[ -s "$EFI" ]] || { echo "FAIL: no EFI"; exit 1; }
cp "$EFI" "$W/os.efi"
bash "$ROOT/scripts/storage/mkimg.sh" "$W/d.img" 512 jfs "$W/os.efi" > /dev/null || { echo "FAIL: image"; exit 1; }
case $DEV in
  virtio) GPU="-device virtio-gpu-pci" ;;
  std) GPU="-device VGA" ;;
  *) echo "usage: $0 [virtio|std]"; exit 2 ;;
esac
EXTRA="$GPU -fw_cfg name=opt/fsc/record,string=1" STOP="[REC] DONE" SMP=${SMP:-2} MEM=1024 NVME="$W/d.img" \
  bash "$ROOT/scripts/storage/run_qemu.sh" "$W/os.efi" "$W/run" "${TIMEOUT:-1500}" > "$W/run.log" 2>&1
grep -a '\[REC\]\|\[ENC\]\|\[CAPSTUB\]\|\[STOR\] self-test' "$W/run/serial.txt" | grep -v '\[REC\] F ' | tail -12
grep -aq '\[REC\] DONE' "$W/run/serial.txt" || { echo "FAIL: no [REC] DONE (see $W/run/serial.txt)"; exit 1; }
python3 -I "$ROOT/harness/h264/jfs_extract.py" "$W/d.img" FSCTEST-JFS screen.h264 "$W/screen.h264" || { echo "FAIL: extract"; exit 1; }
if python3 -I "$ROOT/harness/h264/verify_rec.py" "$W/screen.h264" "$W/run/serial.txt" 320 240 10 "${MIN_FRAMES:-30}" "${PSNR_MIN:-32}" > "$W/verify.txt"; then
  tail -1 "$W/verify.txt"
  # MP4: same pictures as the elementary stream, sane container
  python3 -I "$ROOT/harness/h264/jfs_extract.py" "$W/d.img" FSCTEST-JFS screen.mp4 "$W/screen.mp4" > /dev/null || { echo "FAIL: extract mp4"; echo "rc=1" > "$W/result.txt"; exit 1; }
  NF=$(ffprobe -v error -count_frames -select_streams v:0 -show_entries stream=nb_read_frames -of csv=p=0 "$W/screen.mp4")
  NE=$(grep -ao '\[REC\] DONE rc=0 frames=[0-9]*' "$W/run/serial.txt" | tail -1 | sed 's/.*=//')
  H1=$(ffmpeg -v error -xerror -i "$W/screen.h264" -fps_mode passthrough -f rawvideo -pix_fmt nv12 - | md5sum | cut -c1-32)
  H2=$(ffmpeg -v error -xerror -i "$W/screen.mp4" -fps_mode passthrough -f rawvideo -pix_fmt nv12 - | md5sum | cut -c1-32)
  # sample times: the MP4's packet pts == the recorder's [REC] F pts (us)
  P1=$(ffprobe -v error -select_streams v:0 -show_entries packet=pts_time -of csv=p=0 "$W/screen.mp4" | awk '{printf "%d ", $1*1000000+0.5}')
  P2=$(grep -ao '\[REC\] F [0-9]* pts=[0-9]*' "$W/run/serial.txt" | sed 's/.*pts=//' | tr '\n' ' ')
  [[ "$P1" == "$P2" ]] || { echo "FAIL: mp4 pts [$P1] != recorder pts [$P2]"; echo "rc=1" > "$W/result.txt"; exit 1; }
  if [[ "$NF" != "$NE" || "$H1" != "$H2" ]]; then echo "FAIL: mp4 frames=$NF (want $NE) h264=$H1 mp4=$H2"; echo "rc=1" > "$W/result.txt"; exit 1; fi
  echo "PASS: mp4 frames=$NF, decode identical to screen.h264"
  echo "rc=0" > "$W/result.txt"; rm -f "$W/d.img" "$W/screen.h264.nv12"; exit 0
else
  grep -v '^frame ' "$W/verify.txt"; echo "rc=1" > "$W/result.txt"; echo "FAIL (work dir $W)"; exit 1
fi
