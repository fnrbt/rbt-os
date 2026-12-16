#!/usr/bin/env bash
# Boot our OS with emulated UVC cameras on a qemu-xhci and judge the OS UVC
# driver (os/uvc.fs) from its serial log.
#
#   CAMS="c270:2 b751:8"   profile:usb2-port[:bulk] per camera (default c270:2)
#   MODEL_ARGS="--verbose ..." extra fakeusb model args for every camera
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
if [[ ! -r "$UVC_SO" && -x "$ROOT/tools/build/b" ]]; then
    UVC_SO=$("$ROOT/tools/build/b" path native:fakeusb/Native 2>/dev/null | tail -n1)
fi
[[ -r "$UVC_SO" ]] || { echo "model .so missing: $UVC_SO" >&2; exit 3; }
"$REAL_QEMU" -device help 2>/dev/null | grep -q '"fsc-usb-model"' || { echo "QEMU has no fsc-usb-model" >&2; exit 3; }

# camera devices (JSON -device, so model args may contain spaces)
DEVS=(-device "qemu-xhci,id=uhc,p2=10,p3=4,addr=0x0a")
n=0; want=0
for c in $CAMS; do
    IFS=: read -r prof port tr <<<"$c"
    cp "$UVC_SO" "$W/model$n.so"
    a="--profile $prof --transport ${tr:-iso}${MODEL_ARGS:+ $MODEL_ARGS}"
    DEVS+=(-device "{\"driver\":\"fsc-usb-model\",\"id\":\"cam$n\",\"bus\":\"uhc.0\",\"port\":\"$port\",\"model\":\"$W/model$n.so\",\"log\":\"$W/model$n.log\",\"args\":\"$a\"}")
    n=$((n + 1)); want=$((want + 1))
done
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
if [[ -n "${UNPLUG:-}" ]]; then
    python3 -I - "$LOG" "$MON" "$UNPLUG" >"$W/unplug.log" 2>&1 <<'PY' &
import socket, sys, time
log, mon, dev = sys.argv[1:4]
for _ in range(7200):
    try:
        if b'[UVC] TEST' in open(log, 'rb').read(): break
    except OSError: pass
    time.sleep(0.25)
s = socket.socket(socket.AF_UNIX); s.connect(mon); time.sleep(0.2)
s.send(('device_del ' + dev + '\n').encode()); time.sleep(0.5)
print('unplugged', dev, flush=True)
PY
    UPID=$!
fi

env -u MODEL_SO WORKDIR=$W SKIP_BUILD=$SKIP BACKEND_MODE=inqemu TRACE=0 TIMEOUT=$TIMEOUT SMP=${SMP:-1} MEMORY=${MEMORY:-2048} \
  QEMU_BIN="$W/qemu.sh" \
  DONE_RE="${DONE_RE:-UVC\] TEST (PASS|FAIL).*cameras=$want/$want|UVC\] camera gone|KERNEL PANIC}" \
  SEED_STATE=$REPO/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$REPO/scripts/run_fake_gpu_vfio_user.sh" >"$W/run.out" 2>&1 || true
[[ -n "${UPID:-}" ]] && { kill "$UPID" 2>/dev/null; wait "$UPID" 2>/dev/null; }

clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
rc=0
if [[ ! -s "$LOG" ]]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; echo "rc=1" >"$W/result.txt"; exit 1; fi
grep -a '\[UVC\]\|\[USB\] class\|\[USB-CLS\]' "$LOG" | clean | head -60
if grep -aq "KERNEL PANIC" "$LOG"; then grep -a -A10 "KERNEL PANIC" "$LOG" | clean | head -12; echo "FAIL: panic"; rc=1; fi
np=$(grep -ac '\[UVC\] TEST PASS' "$LOG")
nf=$(grep -ac '\[UVC\] TEST FAIL' "$LOG")
[[ $np -ge $want && $nf -eq 0 ]] || { echo "FAIL: UVC self-test pass=$np fail=$nf want=$want"; rc=1; }
if [[ -n "${UNPLUG:-}" ]]; then
    grep -aq '\[UVC\] camera gone' "$LOG" || { echo "FAIL: no '[UVC] camera gone' after unplug"; rc=1; }
fi
for ((i = 0; i < n; i++)); do
    v=$(grep -a '\[fakeusb\].*\(PASS\|FAIL\)' "$W/model$i.log" 2>/dev/null | tail -1)
    echo "model cam$i: ${v:-no verdict}"
    [[ -z "$v" || "$v" == *FAIL* ]] && { echo "FAIL: model cam$i verdict"; rc=1; }
done
[[ $rc = 0 ]] && echo "PASS: OS UVC driver, $want camera(s): $CAMS" || echo "FAIL: OS UVC ($CAMS) log $LOG"
echo "rc=$rc" >"$W/result.txt"
exit $rc
