#!/usr/bin/env bash
# Boot our OS with emulated UVC cameras on a qemu-xhci and judge the OS UVC
# driver (drivers/usb/uvc.fs) from its serial log.
#
#   CAMS="c270:2 b751:8"   profile:usb2-port[:bulk] per camera (default c270:2)
#   MODEL_ARGS="--verbose ..." extra fakeusb model args for every camera
#   EFI=path               prebuilt OS EFI (default: build the tree's OS file list)
#   WORKDIR, TIMEOUT (s, default 240), SMP (1), MEMORY (2048),
#   QEMU_BIN (default models/gpu/qemu/prefix), UVC_SO (libfakeusb_model.so),
#   GPU_SO (optional libfakegpu_model.so override for the OS boot script),
#   REPO: tree whose scripts/run_fake_gpu_vfio_user.sh boots the OS (default: this one)
#   FW_CFG="name=opt/fsc/usbtrace,string=1" (passed to the OS run script)
#   UNPLUG=cam0            interrupt verified capture twice, then run every mode
#   FRAMES=4               verified frames per mode (1–9)
#   INVENTORY=1            normal boot, verify shutter status and no capture
#
# The native client requests advertised raw and MJPEG modes plus an invalid
# format. The checker requires the raw pattern, JPEG framing and dimensions,
# and, when requested, an in-flight disconnect and fresh capture after replug.
set -u
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
read -r -a cams <<<"${CAMS:-c270:2}"
frames="${FRAMES:-4}"
[[ "$frames" =~ ^[1-9]$ ]] || { echo "FRAMES must be 1–9" >&2; exit 3; }
W="${WORKDIR:-$ROOT/models/usb/runs/os-uvc-$$}"
TIMEOUT="${TIMEOUT:-240}"
UVC_SO="${UVC_SO:-$ROOT/models/usb/Native/out/libfakeusb_model.so}"
REPO="$(cd "${REPO:-$ROOT}" && pwd)" || exit 3
REAL_QEMU="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
GPU_SO="${GPU_SO:-$REPO/models/gpu/Native/bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so}"
mkdir -p "$W" || exit 3
W="$(cd "$W" && pwd)" || exit 3
source "$REPO/scripts/hostfiles.sh"
if [[ ! -r "$UVC_SO" ]]; then
    UVC_SO=$("$ROOT/tools/build/b" path native:models/usb/Native) || exit 3
fi
[[ -r "$UVC_SO" ]] || { echo "camera model .so missing: $UVC_SO" >&2; exit 3; }
if [[ ! -r "$GPU_SO" ]]; then
    GPU_SO=$("$REPO/tools/build/b" path so) || exit 3
fi
GPU_SO=$(realpath -- "$GPU_SO") || exit 3
"$REAL_QEMU" -device help 2>/dev/null | grep -q '"fsc-usb-model"' || { echo "QEMU has no fsc-usb-model: $REAL_QEMU" >&2; exit 3; }
REAL_QEMU=$(command -v -- "$REAL_QEMU") && REAL_QEMU=$(realpath -- "$REAL_QEMU") || exit 3

# camera devices (JSON -device, so model args may contain spaces)
# These profiles are USB 2.0. With no USB 3.x ports prepended, a QEMU
# connector number is also the native xHCI root-port number in the verdict.
DEVS=(-device "qemu-xhci,id=uhc,p2=10,p3=0,addr=0x0a")
n=0; cut_port=0; cut_args=()
for c in "${cams[@]}"; do
    IFS=: read -r prof port tr <<<"$c"
    [[ "$prof" == c270 || "$prof" == b751 ]] && [[ "$port" =~ ^[1-9]$ ]] || { echo "invalid camera: $c" >&2; exit 3; }
    if [[ "${UNPLUG:-}" == "cam$n" ]]; then
        cut_port="$port"
        cut_args=(--cut "$n")
    fi
    rm -f "$W/model$n.log"
    cp "$UVC_SO" "$W/model$n.so" || exit 3
    a="--profile $prof --transport ${tr:-iso}${MODEL_ARGS:+ $MODEL_ARGS}"
    device=$(python3 -I -c '
import json, sys
name, port, model, log, args = sys.argv[1:]
print(json.dumps(dict(driver="fsc-usb-model", id=name, bus="uhc.0", port=port, model=model, log=log, args=args)))
' "cam$n" "$port" "$W/model$n.so" "$W/model$n.log" "$a") || exit 3
    DEVS+=(-device "$device")
    n=$((n + 1))
done
if [[ -n "${UNPLUG:-}" && "$cut_port" == 0 ]]; then echo "unknown camera: $UNPLUG" >&2; exit 3; fi
MON="$(sock_dir "$W")/mon.sock"
rm -f "$MON"
# QTRACE="usb_xhci_*,...": QEMU trace events into $W/qemu.trace
if [[ -n "${QTRACE:-}" ]]; then
    for t in ${QTRACE//,/ }; do DEVS+=(-trace "enable=$t"); done
    DEVS+=(-D "$W/qemu.trace")
fi
# QEMU wrapper: the OS run script word-splits QEMU_EXTRA, the JSON can't go there
{
    echo '#!/usr/bin/env bash'
    printf 'exec %q "$@"' "$REAL_QEMU"
    printf ' %q' "${DEVS[@]}" -monitor "unix:$MON,server,nowait"
    echo
} >"$W/qemu.sh"
chmod +x "$W/qemu.sh"

if [[ -n "${EFI:-}" ]]; then
    cp "$EFI" "$W/fsc-fakegpu-vfio-BOOTX64.EFI" || exit 3
    SKIP=1
else SKIP=0; fi

LOG="$W/fsc-fakegpu-vfio-qemu.log"
rm -f "$LOG" "$W/result.txt" "$W/uvc-proof.txt"
if [[ ${INVENTORY:-0} == 1 ]]; then
    [[ -z ${UNPLUG:-} ]] || { echo "UNPLUG requires capture mode" >&2; exit 3; }
    shutter=open
    [[ " ${MODEL_ARGS:-} " == *" --shutter-closed "* ]] && shutter=closed
    cut_args=(--inventory "$shutter")
else
    FW_CFG="name=opt/fsc/uvctest,string=$frames$cut_port${FW_CFG:+;$FW_CFG}"
fi
python3 -I "$ROOT/models/usb/harness/os_uvc_watch.py" "${cut_args[@]}" "$W" "$MON" "${cams[@]}" >"$W/uvc-watch.log" 2>&1 &
watch=$!

env WORKDIR="$W" SKIP_BUILD="$SKIP" BACKEND_MODE=inqemu TRACE=0 TIMEOUT="$TIMEOUT" SMP="${SMP:-1}" MEMORY="${MEMORY:-2048}" \
  MODEL_SO="$GPU_SO" \
  QEMU_BIN="$W/qemu.sh" \
  FW_CFG="${FW_CFG:-}" \
  DONE_RE='UVC\] TEST FAIL|KERNEL PANIC' \
  SEED_STATE="$REPO/models/gpu/harness/reference/seed_gop_1024x768.json" \
  bash "$REPO/scripts/run_fake_gpu_vfio_user.sh" >"$W/run.out" 2>&1 || true
kill "$watch" 2>/dev/null
wait "$watch" 2>/dev/null

clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
rc=0
if [[ ! -s "$LOG" ]]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; echo "rc=1" >"$W/result.txt"; exit 1; fi
grep -a '\[UVC\]\|\[USB\] class\|\[USB-CLS\]' "$LOG" | clean | head -60
if grep -aE -m1 -A10 'KERNEL PANIC|\[PANIC\]|\*\*\* system halted' "$LOG"; then echo "FAIL: panic"; rc=1; fi
if [[ ! -s "$W/uvc-proof.txt" ]] || grep -aq '\[UVC\] TEST FAIL' "$LOG"; then
    echo "FAIL: incomplete native UVC proof"
    tail -n 12 "$W/uvc-watch.log"
    rc=1
else cat "$W/uvc-proof.txt"
fi
for ((i = 0; i < n; i++)); do
    v=$(grep -a '\[fakeusb\].*\(PASS\|FAIL\)' "$W/model$i.log" 2>/dev/null | tail -1)
    echo "model cam$i: ${v:-no verdict}"
    [[ "$v" == *PASS* && "$v" != *FAIL* ]] || { echo "FAIL: model cam$i verdict"; rc=1; }
    if [[ ${INVENTORY:-0} == 1 && ( "$v" != *"starts=0 frames=0"* || "$v" =~ (starts|frames|payloads)=[1-9] ) ]]; then
        echo "FAIL: model cam$i expected idle streaming interfaces"; rc=1
    fi
done
[[ $rc = 0 ]] && echo "PASS: OS UVC driver: ${cams[*]}" || echo "FAIL: OS UVC (${cams[*]}) log $LOG"
echo "rc=$rc" >"$W/result.txt"
exit $rc
