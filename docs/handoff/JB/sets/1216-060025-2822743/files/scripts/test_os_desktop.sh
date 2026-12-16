#!/usr/bin/env bash
# os-virtio-desktop (track J): the OS as a desktop on stock QEMU devices, no
# fake GPU.  For each display device -- virtio-gpu, and the plain UEFI GOP
# framebuffer (bochs-display) as the fallback -- boot q35 + OVMF headless
# (-display none; never a real display), then over QMP:
#   1. wait for the GPU proc's console surface and the console proc;
#   2. type "help" + Enter on the PS/2 keyboard (input-send-event);
#   3. screendump.
# Checks: the backend bound in the GPU proc, no panic; the screen above the
# console band equals the golden (the deterministic demo scene); the console
# band, read back as text with the OS font (scripts/screen_text.py), shows
# the typed command echoed and its output -- i.e. the key reached the
# console proc and the GPU proc drew the log line.
# USB keyboard / mouse + cursor: added when L's HID set and T's input.fs land.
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
W="${WORKDIR:-$ROOT/fakegpu/runs/os-desktop-$(date +%m%d-%H%M%S)-$$}"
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
    "$VM" vm --tag "os-desktop $dev" -- timeout 300 "$QEMU" -machine q35 -smp 1 -m 512 \
        -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
        -drive format=raw,file=fat:rw:"$d/esp" "${G[@]}" -display none \
        -device qemu-xhci,id=xhci \
        -netdev user,id=n0 -device virtio-net-pci,netdev=n0 \
        -drive file="$d/disk.img",if=none,id=d0,format=raw -device virtio-blk-pci,drive=d0 \
        -serial file:"$d/serial.log" -qmp unix:"$sock",server=on,wait=off \
        -no-reboot > "$d/qemu.out" 2>&1 &
    qpid=$!
    # Screen check, polled (the GPU proc draws the log asynchronously): the
    # console lines are matched unanchored (another proc's raw output, e.g.
    # the ring-3 heartbeat dots, can precede them on the same line); the
    # console band (from the "band=" log line), read back as text, shows the
    # typed command and its output.
    printf '%s\n' \
        "band=\$(grep -a -m1 -o 'band=0,[0-9]*,[0-9]*,[0-9]*' '$d/serial.log' | head -1)" \
        'IFS=, read -r _ top bw bh <<< "${band#band=}"' \
        '[[ -n "$top" ]] || exit 1' \
        "python3 -I '$HERE/screen_text.py' \"\$1\" 0 \$((top + 2)) \$((bw / 8)) \$(((bh - 2) / 16)) 000000 '$ROOT/os/font.fs' > '$d/screen.txt' || exit 1" \
        "grep -q '\[CON\] \\\$ help\$' '$d/screen.txt' && grep -q '\[CON\] commands: help' '$d/screen.txt'" \
        > "$d/check.sh"
    SHOTCHECK="bash $d/check.sh {}" QMP_PID=$qpid python3 -I "$HERE/qmp_drive.py" "$sock" "$d/serial.log" "$d" \
        'wait:\[GPU-P\] console is surface 0:200' 'wait:\[CON\] console pid:200' sleep:2 \
        'keys:help\n' 'wait:\[CON\] commands:30' shotcheck:screen:90 quit > "$d/drive.out" 2>&1
    rc=$?
    wait $qpid 2>/dev/null
    cat "$d/drive.out" | sed "s/^/[$dev] /"
    log="$d/serial.log"
    [[ $rc -eq 0 ]] || fail "QMP script (timeout or no QEMU): $(tail -2 "$d/qemu.out" | tr '\n' ' ')"
    grep -aq "KERNEL PANIC\|\*\*\* system halted" "$log" && fail "panic: $(grep -a -m1 -A2 'KERNEL PANIC' "$log" | tr '\n' ' ')"
    grep -aq "$bound" "$log" || fail "backend not bound (/$bound/)"
    grep -aq "\[CON\] \$ help" "$log" || fail "typed command not seen by the console proc"
    band=$(grep -a -m1 -o 'band=0,[0-9]*,[0-9]*,[0-9]*' "$log" | head -1)
    [[ -n "$band" && -s "$d/screen.ppm" ]] || { fail "no console band or no screendump"; continue; }
    IFS=, read -r _ top bw bh <<< "${band#band=}"
    gold="$REF/os_desktop_${dev}.png"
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
    grep -q '\[CON\] \$ help$' "$d/screen.txt" || fail "typed command not echoed on screen (console band: $d/screen.txt)"
    grep -q '\[CON\] commands: help' "$d/screen.txt" || fail "command output not on screen (console band: $d/screen.txt)"
    echo "[$dev] screen text tail:"; grep . "$d/screen.txt" | tail -3 | sed 's/^/    /'
done
if [[ $fails -eq 0 ]]; then echo "OS-DESKTOP: PASS ($DEVICES)"; exit 0; fi
echo "OS-DESKTOP: FAIL ($fails problem(s); workdir $W)"
exit 1
