#!/usr/bin/env bash
# Record the native compositor and compare FFmpeg-decoded frames with the
# independent display scanout. SOURCE=stub uses the deterministic fixture.
# The intel device defaults to VDEnc and requires video-engine model evidence.
# On virtio/std, BACKEND=2 checks explicit rejection without fallback.
# BACKEND=4 exercises both ivshmem doorbells and host FFmpeg encoding.
# usage: scripts/h264/test_record.sh [virtio|std|intel] [--native EFI]
# With --native, the supplied EFI must boot the RBT kernel.
# Without it: EFI / OS_EFI / B_PIN_EFI, else tools/build/b path efi.
# env: WORKDIR, TIMEOUT (s), SMP, SOURCE, BACKEND, FRAMES
set -euo pipefail

fail() { echo "FAIL: $*" >&2; exit 1; }

# B_ROOT is the build input, not the run's pinned model/QEMU tree.
ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
DEV=${1:-virtio}
if (( $# )); then shift; fi
case $DEV in
  virtio) GPU=(-device virtio-gpu-pci,xres=640,yres=480) ;;
  std) GPU=(-device VGA) ;;
  intel) ;;
  *) fail "usage: $0 [virtio|std|intel] [--native EFI]" ;;
esac
NATIVE=0
case $# in
  0)
    EFI="${EFI:-${OS_EFI:-${B_PIN_EFI:-}}}"
    if [[ -z "$EFI" ]]; then EFI="$("$ROOT/tools/build/b" path efi | tail -1)"; fi
    ;;
  2)
    [[ $1 == --native && -n $2 ]] || fail "usage: $0 [virtio|std|intel] [--native EFI]"
    EFI=$2
    NATIVE=1
    ;;
  *) fail "usage: $0 [virtio|std] [--native EFI]" ;;
esac
[[ -f "$EFI" && -s "$EFI" ]] || fail "EFI missing or empty: $EFI"

WORK="${WORKDIR:-$ROOT/.cache/h264-rec}"
mkdir -p "$WORK"
W=$(mktemp -d "$WORK/rec-$DEV.XXXXXX")
trap 'rc=$?; printf "rc=%d\n" "$rc" > "$W/result.txt"; if (( rc )); then echo "FAIL (work dir $W)" >&2; fi' EXIT
SOURCE=${SOURCE:-live}
DEFAULT_BACKEND=1
if [[ $DEV == intel ]]; then DEFAULT_BACKEND=2; fi
BACKEND=${BACKEND:-$DEFAULT_BACKEND}
FRAMES=${FRAMES:-6}
case "$SOURCE" in
  live) KEY=opt/fsc/record ;;
  stub) KEY=opt/fsc/record-stub ;;
  *) fail "unknown capture source: $SOURCE" ;;
esac
[[ $BACKEND == 1 || $BACKEND == 2 || $BACKEND == 4 ]] || fail "test BACKEND must be 1 (CPU), 2 (VDEnc) or 4 (QEMU)"
[[ $FRAMES =~ ^[1-9][0-9]{0,2}$ && $FRAMES -ge 2 && $FRAMES -le 120 ]] || fail "FRAMES must be 2–120"
MEM=1024
IMAGE="$W/run/screen.ppm"
DUMP=0
if [[ $DEV == intel ]]; then
  # Same seeded ADL-S platform as the native Intel display/GT tests.
  MODE=os DEV_ARG=gop_1024x768 DEV_DIR="$W" DEV_ADDR=02.0 LOW_RAM_MB=$MEM
  source "$ROOT/harness/multi/devices/gpu/host.sh"
  dev_check_available || fail "run the Intel test via tools/build/b run"
  export QEMU_BIN="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
  [[ -x $QEMU_BIN ]] || fail "missing model-capable QEMU; run via tools/build/b run"
  mapfile -t GPU < <(dev_qemu_args)
  GPU+=(-icount shift=1,sleep=off)
  export FAKEGPU_MEDIA_TRACE="$W/media.trace"
  IMAGE="$W/scanout.png"
elif [[ $SOURCE == live && $BACKEND != 2 ]]; then
  DUMP=1
fi
DISK=
EXPECT=cpu-reference
MARKER=file=screen.h264
if [[ $BACKEND == 2 ]]; then
  if [[ $DEV == intel ]]; then EXPECT=intel-vdenc; else EXPECT=none; MARKER=file=none; fi
elif [[ $BACKEND == 4 ]]; then
  EXPECT=qemu-ffmpeg
  QENC="$ROOT/harness/rec/qemuenc.py"
  REGION="$W/qenc.mem"
  python3 -I "$QENC" create "$REGION"
  coproc ENCODER { exec python3 -I "$QENC" serve "$REGION" --log "$W/qemuenc.log" --until-pid "$$"; }
  encoder_pid=$ENCODER_PID
  IFS= read -r ready <&"${ENCODER[0]}" && [[ $ready == "qemuenc ready: $REGION.sock" ]] \
    || fail "encoder doorbell server failed to start"
  GPU+=(-chardev "socket,id=qenc,path=$REGION.sock" -device ivshmem-doorbell,chardev=qenc,vectors=2)
fi
if [[ $EXPECT != none ]]; then
  # The ESP boot is separate from this data disk.
  DISK="$W/d.img"
  bash "$ROOT/scripts/storage/mkimg.sh" "$DISK" 512 jfs > /dev/null
  rm -rf -- "$DISK.parts"
fi
STOP="[REC] DONE|$MARKER" BOOT=esp SMP=${SMP:-1} MEM=$MEM NVME="$DISK" STORAGE_SCREENDUMP="$DUMP" \
  bash "$ROOT/scripts/storage/run_qemu.sh" "$EFI" "$W/run" "${TIMEOUT:-180}" \
  "${GPU[@]}" -fw_cfg name=opt/fsc/buf-regions,string=1 \
  -fw_cfg "name=$KEY,string=$BACKEND:$FRAMES" > "$W/run.log" 2>&1 \
  || fail "QEMU run failed (see $W/run.log and $W/run/qemu.out)"
if [[ $BACKEND == 4 ]]; then
  wait "$encoder_pid" || fail "encoder doorbell server failed"
  grep -Eq "^session [0-9]+: $FRAMES frames, $FRAMES AUs$" "$W/qemuenc.log" \
    || fail "host frame and access unit counts did not match"
fi
cmp "$EFI" "$W/run/esp/EFI/BOOT/BOOTX64.EFI"
sha256sum "$W/run/esp/EFI/BOOT/BOOTX64.EFI"
SER="$W/run/serial.txt"
grep -aqFx '[BUF-REGION] PASS rights bounds stale revoke full and peer death' "$SER" \
  || fail "bounded grant isolation/reaping check did not pass"
if (( NATIVE )); then
  grep -aFx '[RBT] dispatch' "$SER" || fail "supplied EFI did not boot the RBT kernel"
fi
grep -aE '\[ENC\] open|\[REC\] (encoder|started|DONE)' "$SER"
grep -aqFx "[REC] encoder requested=$BACKEND" "$SER" || fail "encoder request not observed"
if [[ $EXPECT == none ]]; then
  grep -aqFx '[REC] encoder open rc=-2' "$SER" || fail "no unsupported-backend reply"
  grep -aqFx '[REC] encoder selected=0' "$SER" || fail "unsupported backend selected a fallback"
  grep -aqFx '[REC] DONE rc=-2 frames=0 idr=0 bytes=0 dropped=0 backend=none mp4=0 file=none' "$SER" \
    || fail "unsupported backend produced a recording"
  echo 'PASS: Intel VDEnc request rejected, no fallback or output'
  exit 0
fi
grep -aqFx "[REC] encoder selected=$BACKEND" "$SER" || fail "requested encoder not selected"
NE=$(sed -nE "s/^\[REC\] DONE rc=0 frames=([0-9]+) .* backend=$EXPECT mp4=[0-9]+ file=screen\.h264$/\1/p" "$SER")
[[ $NE == "$FRAMES" ]] || fail "expected $FRAMES frames from $EXPECT, got '${NE:-no successful completion}'"
if [[ $EXPECT == intel-vdenc ]]; then
  # Require each VCS walker to produce one completed CABAC picture. Pair its
  # type and PAK byte count with the AU metadata seen by the recorder.
  awk '/^vcs[0-9]+ bb .* VDENC_WALKER_STATE / { n++ } END { print n+0 }' "$FAKEGPU_MEDIA_TRACE" \
    | grep -qx "$FRAMES" || fail "expected $FRAMES model VCS walkers"
  MODEL=$(sed -nE 's/^media: slice 0 type=([02]) .* cabac=True .* cursor=([1-9][0-9]*) last=True$/\2 \1/p' "$FAKEGPU_MEDIA_TRACE" \
    | awk '{ print $1, ($2 == 2 ? 1 : 2) }')
  CODED=$(sed -nE 's/.*\[REC\] F [0-9]+ pts=[0-9]+ len=([0-9]+) type=([12]) .*/\1 \2/p' "$SER")
  [[ -n $MODEL && $MODEL == "$CODED" ]] || fail "recorder AUs do not match the model's completed slices"
  if grep -aq HWLINT "$W/run/qemu.out"; then fail "model flagged invalid hardware programming"; fi
  echo "PASS: $FRAMES modeled VCS walkers and completed CABAC pictures match recorder AUs"
fi

SCREEN=()
WIDTH=320 HEIGHT=240
if [[ $SOURCE == live ]]; then
  if [[ $DEV == intel ]]; then
    python3 -I "$ROOT/models/gpu/harness/scanout_png.py" "$W/dma/scanout_A1.bin" "$IMAGE"
  fi
  IFS=x read -r WIDTH HEIGHT < <(ffprobe -v error -select_streams v:0 \
    -show_entries stream=width,height -of csv=p=0:s=x "$IMAGE")
  WIDTH=$((WIDTH & ~1))
  HEIGHT=$((HEIGHT & ~1))
  SCREEN=("$IMAGE")
fi

python3 -I "$ROOT/harness/h264/jfs_extract.py" "$W/d.img" FSCTEST-JFS screen.h264 "$W/screen.h264"
if ! python3 -I "$ROOT/harness/h264/verify_rec.py" "$W/screen.h264" "$SER" "$WIDTH" "$HEIGHT" 10 "$FRAMES" 32 "${SCREEN[@]}" \
  --backend "$EXPECT" > "$W/verify.txt"; then
  grep -v '^frame ' "$W/verify.txt"
  fail "Annex-B verification"
fi
tail -1 "$W/verify.txt"
python3 -I "$ROOT/harness/h264/jfs_extract.py" "$W/d.img" FSCTEST-JFS screen.mp4 "$W/screen.mp4"
NF=$(ffprobe -v error -count_frames -select_streams v:0 -show_entries stream=nb_read_frames -of csv=p=0 "$W/screen.mp4")
H1=$(sha256sum < "$W/screen.h264.nv12")
H2=$(ffmpeg -v error -xerror -err_detect explode -i "$W/screen.mp4" -fps_mode passthrough -f rawvideo -pix_fmt nv12 - | sha256sum)
[[ "$NF" == "$NE" && "$H1" == "$H2" ]] || fail "MP4 frames=$NF (want $NE), h264=$H1, mp4=$H2"
# MP4 packet PTS must match the capture timestamps recorded by the guest.
P1=$(ffprobe -v error -select_streams v:0 -show_entries packet=pts_time -of csv=p=0 "$W/screen.mp4" | awk '{printf "%d ", $1*1000000+0.5}')
P2=$(sed -nE 's/.*\[REC\] F [0-9]+ pts=([0-9]+) .*/\1/p' "$SER" | tr '\n' ' ')
[[ "$P1" == "$P2" ]] || fail "MP4 PTS [$P1] != recorder PTS [$P2]"
echo "PASS: MP4 frames=$NF, decode identical to screen.h264, PTS match"
rm -f -- "$W/d.img" "$W/screen.h264.nv12"
