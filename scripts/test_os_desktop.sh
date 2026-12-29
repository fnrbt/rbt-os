#!/usr/bin/env bash
# os-virtio-desktop (track J): the OS as a desktop on stock QEMU devices, no
# fake GPU.  For each display device -- virtio-gpu, and the plain UEFI GOP
# framebuffer (bochs-display) as the fallback -- boot q35 + OVMF headless,
# then over QMP:
#   1. wait for the GPU proc's console surface and the console proc;
#   2. type "help" + Enter on the PS/2 keyboard (input-send-event);
#   3. screendump.
# Checks: the backend bound in the GPU proc, no panic; the screen above the
# console band equals the golden (the deterministic demo scene); the console
# band, read back as text with the OS font (scripts/screen_text.py), shows
# the typed command echoed and its output -- i.e. the key reached the
# console proc and the GPU proc drew the log line. virtio-lowmem also
# forces QEMU to reject the preferred scanout and checks the resulting
# 1024x768 scanout, title strip and live console. virtio-resize also sends
# live UI sizes over QEMU's D-Bus display on a private bus, and checks both
# successful resizes and rejection without losing the desktop.
#
# env: EFI (defaults to the build-service pin, or a standalone canonical
# build outside the service), DEVICES
# ("virtio bochs virtio-lowmem virtio-resize"), QEMU (stock /usr/bin/qemu-system-x86_64), OVMF,
# REF (golden dir), UPDATE_GOLDEN=1 (write the goldens instead of comparing).
set -uo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"     # helper scripts live next to this one
ROOT="${ROOT:-$(cd "$HERE/.." && pwd)}"
QEMU="${QEMU:-/usr/bin/qemu-system-x86_64}"
source "$HERE/hostfiles.sh" || exit 1
OVMF="${OVMF:-$OVMF_CODE}"
DEVICES="${DEVICES:-virtio bochs virtio-lowmem virtio-resize}"
REF="${REF:-$ROOT/models/gpu/harness/reference}"
W="${WORKDIR:-$ROOT/models/gpu/runs/os-desktop-$(date +%m%d-%H%M%S)-$$}"
mkdir -p "$W"
EFI="${EFI:-${B_PIN_EFI:-}}"
if [[ -z "$EFI" && -z "${B_PINNED:-}" ]]; then
    EFI=$(B_ROOT="${B_ROOT:-$ROOT}" "$ROOT/tools/build/b" path efi | tail -n 1) || exit 1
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
        virtio-lowmem)
            # 1920x1080 XRGB8888 needs ~8 MiB; 6 MiB leaves room for
            # OVMF's boot mode and the guest's 1024x768 recovery mode.
            G=(-vga none -device virtio-gpu-pci,xres=1920,yres=1080,max_hostmem=6M)
            bound='\[GPU-V\] Bound' ;;
        virtio-resize)
            # Allows a live replacement, but not a 1920x1080 replacement
            # alongside the running 1600x900 scanout.
            G=(-vga none -device virtio-gpu-pci,max_hostmem=12M)
            bound='\[GPU-V\] Bound' ;;
        *) echo "unknown device $dev"; exit 2 ;;
    esac
    # QMP socket: a UNIX socket path is limited to 107 bytes, which a gate pin
    # root (.cache/b/pins/<id>/root/models/gpu/runs/...) exceeds; use a short
    # per-run path under $HOME/.cache then.
    sock="$d/qmp.sock"
    if (( ${#sock} > 100 )); then
        mkdir -p "$HOME/.cache/fsc-qmp"
        sock="$HOME/.cache/fsc-qmp/$$-$dev.sock"
        rm -f "$sock"
    fi
    display=(-display none)
    quit=(quit)
    if [[ $dev == virtio-resize ]]; then
        bus="unix:path=${sock%.sock}.bus"
        if ! buspid=$(dbus-daemon --session --address="$bus" --fork --print-pid=1); then
            fail "cannot start private display bus"
            continue
        fi
        trap 'kill "$buspid" 2>/dev/null || true' EXIT
        display=(-display "dbus,addr=$bus")
        quit=()
    fi
    "$VM" vm --tag "os-desktop $dev" -- timeout 300 "$QEMU" -machine q35 -smp 1 -m 512 \
        -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
        -drive format=raw,file=fat:rw:"$d/esp" "${G[@]}" "${display[@]}" \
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
        "python3 -I '$HERE/screen_text.py' \"\$1\" 0 \$((top + 2)) \$((bw / 8)) \$(((bh - 2) / 16)) 000000 '$ROOT/lib/graphics/font.fs' > '$d/screen.txt' || exit 1" \
        "grep -q '\[CON\] \\\$ help\$' '$d/screen.txt' && grep -q '\[CON\] commands: help' '$d/screen.txt'" \
        > "$d/check.sh"
    SHOTCHECK="bash $d/check.sh {}" QMP_PID=$qpid python3 -I "$HERE/qmp_drive.py" "$sock" "$d/serial.log" "$d" \
        'wait:\[GPU-P\] console is surface 0:200' 'wait:\[CON\] console pid:200' sleep:2 \
        'keys:help\n' 'wait:\[CON\] commands:30' shotcheck:screen:90 "${quit[@]}" > "$d/drive.out" 2>&1
    rc=$?
    if [[ $dev == virtio-resize ]]; then
        if [[ $rc -eq 0 ]]; then
            QMP_PID=$qpid python3 -I "$HERE/virtio_resize_desktop.py" "$bus" "$sock" "$d" "$ROOT/lib/graphics/font.fs" \
                >> "$d/drive.out" 2>&1 || fail "live resize (see $d/drive.out)"
        fi
        QMP_PID=$qpid python3 -I "$HERE/qmp_drive.py" "$sock" "$d/serial.log" "$d" quit >> "$d/drive.out" 2>&1
        kill "$buspid" 2>/dev/null || true
        trap - EXIT
    fi
    wait $qpid 2>/dev/null
    cat "$d/drive.out" | sed "s/^/[$dev] /"
    log="$d/serial.log"
    [[ $rc -eq 0 ]] || fail "QMP script (timeout or no QEMU): $(tail -2 "$d/qemu.out" | tr '\n' ' ')"
    if panic=$(grep -aEm1 -A2 'KERNEL PANIC|\[PANIC\]|\*\*\* system halted' "$log"); then fail "panic: $panic"; fi
    grep -aq "$bound" "$log" || fail "backend not bound (/$bound/)"
    if [[ $dev == virtio-lowmem ]]; then
        grep -aFq '[GPU-V] Preferred RESOURCE_CREATE_2D failed, resp=0x00001201' "$log" ||
            fail "QEMU did not reject the preferred resource with OUT_OF_MEMORY"
    fi
    grep -aq "\[CON\] \$ help" "$log" || fail "typed command not seen by the console proc"
    band=$(grep -a -m1 -o 'band=0,[0-9]*,[0-9]*,[0-9]*' "$log" | head -1)
    [[ -n "$band" && -s "$d/screen.ppm" ]] || { fail "no console band or no screendump"; continue; }
    IFS=, read -r _ top bw bh <<< "${band#band=}"
    gold="$REF/os_desktop_${dev%%-*}.png"
    python3 -I - "$d/screen.ppm" "$gold" "$top" "$bw" "$bh" "$dev" "${UPDATE_GOLDEN:-0}" "$d/screen.png" <<'EOF' || fail "scanout geometry or demo pixels wrong"
import sys
from PIL import Image, ImageChops
shot, gold, top, bw, bh, dev, update, png = sys.argv[1:]
top, bw, bh = int(top), int(bw), int(bh)
im = Image.open(shot).convert("RGB")
im.save(png)
if top <= 0 or bh < 18 or im.size != (bw, top + bh):
    sys.exit(f"scanout {im.size} disagrees with console band 0,{top},{bw},{bh}")
if dev == "virtio-lowmem":
    if im.size != (1024, 768):
        sys.exit(f"fallback scanout {im.size} != (1024, 768)")
    # The title and blue separator do not depend on width or height;
    # keep using the existing golden for this portion of the scene.
    title = (0, 0, 448, 34)
    g = Image.open(gold).convert("RGB")
    if ImageChops.difference(im.crop(title), g.crop(title)).getbbox():
        sys.exit("fallback scanout title differs from the golden")
    print("1024x768 fallback scanout matches the golden title")
    sys.exit(0)
above = im.crop((0, 0, im.size[0], top))
if update == "1":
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
