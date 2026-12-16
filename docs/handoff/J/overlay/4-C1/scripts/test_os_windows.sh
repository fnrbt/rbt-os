#!/usr/bin/env bash
# os-desktop-windows (track J): the OS desktop with two windows on stock QEMU
# devices, no fake GPU.  For each display device (virtio-gpu, and the plain
# UEFI GOP framebuffer via bochs-display) boot q35 + OVMF headless
# (-display none; never a real display) with opt/fsc/windows=1, so two
# client procs open decorated windows ("About", "Notes").  Then over QMP,
# with QEMU's PS/2 mouse and keyboard:
#   1. move the pointer from the screen centre onto Notes and click it
#      (focus), type "hello fsc" + Enter;
#   2. move onto About's title bar, press, move by (-60,+40), release (drag);
#   3. screendump.
# Checks: backend bound, no panic; the PS/2 mouse came up; Notes got the
# focus and the typed line ("[WIN] notes line: hello fsc"); the WM moved
# About to 640,190; the screen above the console band (windows, title bars,
# typed text, the cursor on About's title bar) equals the golden.  Also
# opt/fsc/captest=1: the screen-capture self-test (gpu_main.fs gfxCapTest:
# a plain client is refused, a granted one gets 3 full-screen frames as bufs,
# stops, gets CaptureEnd) must log "[CAPTEST] PASS".
#
# env: EFI (default: build from os/files.txt with tools/build/b), DEVICES
# ("virtio bochs"), QEMU (stock /usr/bin/qemu-system-x86_64), OVMF,
# REF (golden dir), UPDATE_GOLDEN=1 (write the goldens instead of comparing).
set -uo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"     # helper scripts live next to this one
ROOT="${ROOT:-$(cd "$HERE/.." && pwd)}"
QEMU="${QEMU:-/usr/bin/qemu-system-x86_64}"
OVMF="${OVMF:-/usr/share/OVMF/OVMF_CODE_4M.fd}"
DEVICES="${DEVICES:-virtio bochs}"
REF="${REF:-$ROOT/fakegpu/harness/reference}"
W="${WORKDIR:-$ROOT/fakegpu/runs/os-windows-$(date +%m%d-%H%M%S)-$$}"
mkdir -p "$W"
if [[ -z "${EFI:-}" ]]; then
    mapfile -t FILES < <(bash "$ROOT/scripts/os_files.sh")
    EFI=$("$ROOT/tools/build/b" path efi --files "${FILES[@]}" | tail -n 1)
fi
[[ -s "$EFI" ]] || { echo "FAIL: no EFI ($EFI)"; exit 1; }
VM="$ROOT/tools/build/b"
fails=0
fail() { echo "FAIL[$dev]: $*"; fails=$((fails + 1)); }

for dev in $DEVICES; do
    d="$W/$dev"; rm -rf "$d"; mkdir -p "$d/esp/EFI/BOOT"
    cp "$EFI" "$d/esp/EFI/BOOT/BOOTX64.EFI"
    truncate -s 16M "$d/disk.img"
    case $dev in
        virtio) G=(-vga none -device virtio-gpu-pci); bound='\[GPU-V\] Bound' ;;
        bochs)  G=(-vga none -device bochs-display);  bound='\[GPU-BGA\] Bound' ;;
        *) echo "unknown device $dev"; exit 2 ;;
    esac
    # QMP socket: a UNIX socket path is limited to 107 bytes, which a gate pin
    # root (.cache/b/pins/<id>/root/fakegpu/runs/...) exceeds; use a short
    # per-run path under $HOME/.cache then.
    sock="$d/qmp.sock"
    if (( ${#sock} > 100 )); then
        mkdir -p "$HOME/.cache/fsc-qmp"
        sock="$HOME/.cache/fsc-qmp/$$-$dev.sock"
        rm -f "$sock"
    fi
    "$VM" vm --tag "os-windows $dev" -- timeout 300 "$QEMU" -machine q35 -smp 1 -m 512 \
        -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
        -drive format=raw,file=fat:rw:"$d/esp" "${G[@]}" -display none \
        -device qemu-xhci,id=xhci \
        -netdev user,id=n0 -device virtio-net-pci,netdev=n0 \
        -drive file="$d/disk.img",if=none,id=d0,format=raw -device virtio-blk-pci,drive=d0 \
        -fw_cfg name=opt/fsc/windows,string=1 -fw_cfg name=opt/fsc/captest,string=1 \
        -serial file:"$d/serial.log" -qmp unix:"$sock",server=on,wait=off \
        -no-reboot > "$d/qemu.out" 2>&1 &
    qpid=$!
    # Pointer starts at the screen centre (640,400 at 1280x800).  Notes'
    # content is 120..520 x 330..498; About's title bar is 700..1060 x 128..150.
    QMP_PID=$qpid python3 -I "$HERE/qmp_drive.py" "$sock" "$d/serial.log" "$d" \
        'wait:\[WIN\] notes window sid:200' 'wait:\[WIN\] about window sid:60' \
        'wait:\[PS2M\] mouse ready:60' 'wait:\[GPU-P\] console is surface 0:60' sleep:2 ${SHOTS:+shot:shot1-boot} \
        'mouse:-340,0' sleep:0.5 click:left 'wait:\[WIN\] notes focus=1:30' \
        'keys:hello fsc\n' 'wait:\[WIN\] notes line\: hello fsc:30' ${SHOTS:+sleep:1 shot:shot2-typed} \
        'mouse:500,-260' sleep:0.5 press:left sleep:0.3 'mouse:-60,40' sleep:0.5 release:left \
        'wait:\[WM\] moved window [0-9]* to 640,190:30' sleep:2 shot:screen quit > "$d/drive.out" 2>&1
    rc=$?
    wait $qpid 2>/dev/null
    cat "$d/drive.out" | sed "s/^/[$dev] /"
    log="$d/serial.log"
    [[ $rc -eq 0 ]] || fail "QMP script (a wait timed out, or no QEMU): $(tail -2 "$d/qemu.out" | tr '\n' ' ')"
    grep -aq "KERNEL PANIC\|\*\*\* system halted" "$log" && fail "panic: $(grep -a -m1 -A2 'KERNEL PANIC' "$log" | tr '\n' ' ')"
    grep -aq "$bound" "$log" || fail "backend not bound (/$bound/)"
    grep -aq '\[PS2M\] mouse ready' "$log" || fail "no PS/2 mouse"
    grep -aq '\[WIN\] notes focus=1' "$log" || fail "click did not focus Notes"
    grep -aq '\[WIN\] notes line: hello fsc' "$log" || fail "typed line did not reach Notes"
    grep -aq '\[WM\] moved window [0-9]* to 640,190' "$log" || fail "drag did not move About to 640,190"
    grep -aq '\[CAPTEST\] PASS' "$log" || fail "screen capture self-test: $(grep -a -m1 '\[CAPTEST\] \(PASS\|FAIL\)' "$log" || echo 'no result line')"
    band=$(grep -a -m1 -o 'band=0,[0-9]*,[0-9]*,[0-9]*' "$log" | head -1)
    [[ -n "$band" && -s "$d/screen.ppm" ]] || { fail "no console band or no screendump"; continue; }
    IFS=, read -r _ top bw bh <<< "${band#band=}"
    gold="$REF/os_windows_${dev}.png"
    python3 -I - "$d/screen.ppm" "$gold" "$top" "${UPDATE_GOLDEN:-0}" "$d/screen.png" <<'EOF' || fail "screen above the console band differs from the golden"
import sys
from PIL import Image, ImageChops
shot, gold, top, update, png = sys.argv[1], sys.argv[2], int(sys.argv[3]), sys.argv[4] == "1", sys.argv[5]
im = Image.open(shot).convert("RGB")
im.save(png)
above = im.crop((0, 0, im.size[0], top))
if update:
    above.save(gold); print("golden written:", gold); sys.exit(0)
g = Image.open(gold).convert("RGB")
if g.size != above.size:
    print(f"size {above.size} != golden {g.size}"); sys.exit(1)
box = ImageChops.difference(above, g).getbbox()
if box:
    print("differs in box", box); sys.exit(1)
print(f"screen above y={top} matches the golden ({above.size[0]}x{top})")
EOF
done
if [[ $fails -eq 0 ]]; then echo "OS-WINDOWS: PASS ($DEVICES)"; exit 0; fi
echo "OS-WINDOWS: FAIL ($fails problem(s); workdir $W)"
exit 1
