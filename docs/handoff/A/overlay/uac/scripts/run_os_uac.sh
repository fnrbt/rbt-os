#!/usr/bin/env bash
# Boot our OS with the UAC2 dock audio (fakeusb dock-audio) on a qemu-xhci and judge the OS UVC
# driver (os/uvc.fs) from its serial log.
#
#   CAMS="c270:2 b751:8"   profile:usb2-port[:bulk] per camera (default c270:2)
#   EFI=path               prebuilt OS EFI (default: build the tree's OS file list)
#   WORKDIR, TIMEOUT (s, default 240), SMP (1), MEMORY (2048),
#   QEMU_BIN (default fakegpu/qemu/prefix), UVC_SO (libfakeusb_model.so),
#   REPO: tree whose scripts/run_fake_gpu_vfio_user.sh boots the OS (default: this one)
#   FW_CFG="name=opt/fsc/usbtrace,string=1" (passed to the OS run script)
#   UNPLUG=cam0            after the first "[UVC] TEST" line, unplug that camera
#                          (device_del) and expect "[UVC] camera gone"
#
# Verdict: per camera "[UVC] TEST PASS" (every streaming interface streamed
# and every frame matched the fakeusb test pattern bit-exactly in the OS's
# sink process), no panic, the model's own verdict PASS.
set -u
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
H="$ROOT/fakeusb/harness"
CAMS="${CAMS:-c270:2}"
W="${WORKDIR:-$ROOT/fakeusb/runs/os-uvc-$$}"
TIMEOUT="${TIMEOUT:-240}"
UVC_SO="${UVC_SO:-$ROOT/fakeusb/Native/out/libfakeusb_model.so}"
REPO="${REPO:-$ROOT}"
REAL_QEMU="${QEMU_BIN:-$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64}"
rm -rf "$W"; mkdir -p "$W"
[[ -r "$UVC_SO" ]] || { echo "model .so missing: $UVC_SO" >&2; exit 3; }
"$REAL_QEMU" -device help 2>/dev/null | grep -q '"fsc-usb-model"' || { echo "QEMU has no fsc-usb-model" >&2; exit 3; }

DEVS=(-device "qemu-xhci,id=uhc,p2=4,p3=4,addr=0x0a")
cp "$UVC_SO" "$W/model0.so"; n=1; want=1
DEVS+=(-device "{\"driver\":\"fsc-usb-model\",\"id\":\"hs0\",\"bus\":\"uhc.0\",\"port\":\"1\",\"model\":\"$W/model0.so\",\"log\":\"$W/model0.log\",\"args\":\"--profile dock-audio --jack ${JACK:-headset}\"}")
MON="$W/mon.sock"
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
    cp "$EFI" "$W/fsc-fakegpu-vfio-BOOTX64.EFI"; SKIP=1
else SKIP=0; fi

LOG="$W/fsc-fakegpu-vfio-qemu.log"
env -u MODEL_SO WORKDIR=$W SKIP_BUILD=$SKIP BACKEND_MODE=inqemu TRACE=0 TIMEOUT=$TIMEOUT SMP=${SMP:-1} MEMORY=${MEMORY:-2048} \
  QEMU_BIN="$W/qemu.sh" \
  DONE_RE="${DONE_RE:-UAC\] TEST (PASS|FAIL)|KERNEL PANIC}" \
  SEED_STATE=$REPO/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$REPO/scripts/run_fake_gpu_vfio_user.sh" >"$W/run.out" 2>&1 || true
[[ -n "${UPID:-}" ]] && { kill "$UPID" 2>/dev/null; wait "$UPID" 2>/dev/null; }

clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
rc=0
if [[ ! -s "$LOG" ]]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; echo "rc=1" >"$W/result.txt"; exit 1; fi
grep -a '\[UAC\]\|\[USB\] class\|\[USB-CLS\]' "$LOG" | clean | head -60
if grep -aq "KERNEL PANIC" "$LOG"; then grep -a -A10 "KERNEL PANIC" "$LOG" | clean | head -12; echo "FAIL: panic"; rc=1; fi
grep -aq '\[UAC\] TEST PASS' "$LOG" || { echo "FAIL: no UAC TEST PASS"; rc=1; }
grep 'uac2: \(playback\|capture\)' "$W/model0.log" | sed 's/^/model: /'
v=$(grep -a '\[fakeusb\].*\(PASS\|FAIL\) ctrl' "$W/model0.log" 2>/dev/null | tail -1)
echo "model: ${v:-no verdict}"
[[ -z "$v" || "$v" == *FAIL* ]] && { echo "FAIL: model verdict"; rc=1; }
grep -q 'uac2: playback .*frames 96256 .*pattern ok 96256 bad 0' "$W/model0.log" || { echo "FAIL: model did not get 96256 exact frames"; rc=1; }
[[ $rc = 0 ]] && echo "PASS: OS UAC driver" || echo "FAIL: OS UAC log $LOG"
echo "rc=$rc" >"$W/result.txt"
exit $rc
