#!/usr/bin/env bash
# Claimed test (track L): USB HID input reaches the console through the
# input rings (os/input.fs). qemu-xhci + usb-kbd + usb-mouse; the HMP
# monitor types "help", "keys" (trace on), moves the mouse and clicks.
# Requires: the console's help output (typed on the USB keyboard), KEY
# trace lines, and REL x/y + BTN down/up from the USB mouse.
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
W="/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackL/dbgk/run-$TAG-$$"
rm -rf "$W"; mkdir -p "$W"; cp "$PRE_EFI" "$W/fsc-fakegpu-vfio-BOOTX64.EFI"
# monitor socket: AF_UNIX paths are limited to 108 bytes, run dirs can be longer
SD=/run/user/$(id -u); [ -d "$SD" ] && [ -w "$SD" ] || SD=${TMPDIR:-$W}
SOCK="$SD/fsc-usbin-$$.sock"; rm -f "$SOCK"
python3 -I - "$W" "$SOCK" <<'PY' &
import socket, time, sys, os
w = sys.argv[1]; sock = sys.argv[2]
log = os.path.join(w, 'fsc-fakegpu-vfio-qemu.log')
# the VM may wait a long time for a slot (hours while a wave gate runs):
# wait for the console for as long as the run is alive (run.done is
# written when run_fake_gpu_vfio_user.sh returns)
done = os.path.join(w, 'run.done')
while not os.path.exists(done):
    try:
        if b'type help + Enter' in open(log, 'rb').read(): break
    except OSError: pass
    time.sleep(0.5)
if os.path.exists(done): sys.exit(0)
time.sleep(3)
s = socket.socket(socket.AF_UNIX)
ok = False
for _ in range(120):
    try:
        s.connect(sock); ok = True; break
    except OSError: time.sleep(1)
if not ok:
    print('injector: cannot connect to the QEMU monitor at', sock, file=sys.stderr); sys.exit(1)
time.sleep(0.3); s.settimeout(0.3)
def cmd(c):
    s.send(c.encode() + b'\n'); time.sleep(0.3)
    try: s.recv(65536)
    except OSError: pass
def word(t):
    for ch in t: cmd('sendkey ' + ch)
    cmd('sendkey ret')
word('help'); word('keys')
cmd('mouse_move 10 5'); cmd('mouse_button 1'); cmd('mouse_button 0')
time.sleep(3)
PY
inj=$!
SKIP_BUILD=1 WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-150} SMP=1 MEMORY=2048 \
  QEMU_EXTRA="-device qemu-xhci,id=uxhci,addr=0x0a -device usb-kbd,bus=uxhci.0 -device usb-mouse,bus=uxhci.0 -monitor unix:$SOCK,server,nowait -D $W/qtrace.log -trace enable=hid_kbd_queue_full -trace enable=usb_xhci_xfer_* -trace enable=usb_xhci_ep_kick -trace enable=usb_xhci_queue_event" \
  DONE_RE='PTR\] btn dev=[0-9]+ code=0 value=0|KERNEL PANIC' \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackL/rroot/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
touch "$W/run.done"
kill $inj 2>/dev/null; wait $inj 2>/dev/null; rm -f "$SOCK"
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
if grep -aq "KERNEL PANIC" "$log"; then grep -a -A10 "KERNEL PANIC" "$log" | clean | head -12; echo "FAIL: panic"; exit 1; fi
grep -a "\[USB\]\|\[CON\]\|\[PTR\]" "$log" | clean | head -20
for pat in '\[USB\] Keyboard ready' '\[USB\] Mouse ready' '\[CON\] commands: help' \
           '\[KBD\] usage=' '\[PTR\] rel dev=[0-9]* code=0 value=10' '\[PTR\] rel dev=[0-9]* code=1 value=5' \
           '\[PTR\] btn dev=[0-9]* code=0 value=1' '\[PTR\] btn dev=[0-9]* code=0 value=0'; do
  grep -aq "$pat" "$log" || { echo "FAIL: missing $pat"; exit 1; }
done
echo "PASS: USB keyboard + mouse input"
echo kept $W
