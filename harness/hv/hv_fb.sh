#!/usr/bin/env bash
# Headless acceptance: Linux writes /dev/fb0, then compare the whole guest
# rectangle on the outer QEMU scanout. Run under tools/build/b run.
set -euo pipefail
if [[ ${1:-} == --check ]]; then
    exec python3 -I - "$2" <<'PY'
import sys
with open(sys.argv[1], "rb") as p:
    if p.readline() != b"P6\n":
        sys.exit("not a QMP P6 screenshot")
    w, h = map(int, p.readline().split())
    if w < 800 or h < 600 or p.readline() != b"255\n":
        sys.exit(f"invalid scanout: {w}x{h}")
    top = bytes.fromhex("E94327") * 400 + bytes.fromhex("4DC27A") * 400
    bottom = bytes.fromhex("286BE3") * 400 + bytes.fromhex("D5C440") * 400
    for y in range(600):
        row = p.read(w * 3)
        if row[:2400] != (top if y < 300 else bottom):
            sys.exit(f"guest framebuffer differs on scanout row {y}")
print("All 800x600 guest pixels match on the native scanout")
PY
fi
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
source "$ROOT/scripts/hostfiles.sh"
: "${B_PIN_EFI:?run with tools/build/b run bash harness/hv/hv_fb.sh}"
_hf VMLINUZ "$ROOT/models/gpu/runs/.kernel/vmlinuz-$KVER"
W=${WORKDIR:-$ROOT/models/gpu/runs/hv-fb-$$}
mkdir -p "$W/esp/EFI/BOOT"
W=$(cd "$W" && pwd)
rm -f "$W/boot-fb.ppm"
cp "$B_PIN_EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
cat >"$W/draw.sh" <<'SH'
#!/bin/sh
set -eu
set -o pipefail
fb=/sys/class/graphics/fb0
[ "$(cat "$fb/virtual_size")" = 800,600 ]
[ "$(cat "$fb/bits_per_pixel")" = 32 ]
[ "$(cat "$fb/stride")" = 3200 ]
# Four asymmetric XRGB colors, one distinct color in each quadrant. Check
# every line on the host to catch pitch, extent and byte order mistakes.
awk 'BEGIN {
    for (i = 0; i < 400; i++) {
        a = a sprintf("%c%c%c%c", 39, 67, 233, 255)
        b = b sprintf("%c%c%c%c", 122, 194, 77, 255)
        c = c sprintf("%c%c%c%c", 227, 107, 40, 255)
        d = d sprintf("%c%c%c%c", 64, 196, 213, 255)
    }
    for (i = 0; i < 300; i++) printf "%s%s", a, b
    for (i = 0; i < 300; i++) printf "%s%s", c, d
}' >/hv-fb.pixels
[ "$(wc -c </hv-fb.pixels)" = 1920000 ]
# Use a frame-sized write: Linux 7.0's fbdev damage helper miscalculates
# the end pixel for a single scanline write ending exactly on its boundary.
dd if=/hv-fb.pixels of=/dev/fb0 bs=1920000 count=1 2>/dev/null
head -c 1920000 /dev/fb0 | cmp - /hv-fb.pixels
printf '<6>HV-FB-WRITTEN\n' >/dev/kmsg
sleep 8
halt -f
SH
HV_TEST_SCRIPT="$W/draw.sh" bash "$ROOT/harness/hv/mkinitrd.sh" "$W/initrd.gz"
sock="$(sock_dir "$W")/qmp.sock"
log="$W/serial.log"
: >"$log"
qemu=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
B_VM_MEM=1024 "$ROOT/tools/build/b" vm --kvm --max 45 --tag hv-fb -- \
    "$qemu" -machine q35,accel=kvm -cpu host -m 1024 -smp 1 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" \
    -display none -vga none -device virtio-gpu-pci,xres=1024,yres=768 \
    -net none -monitor none -serial "file:$log" -qmp "unix:$sock,server=on,wait=off" -no-reboot \
    -fw_cfg name=opt/fsc/hv,string=linux \
    -fw_cfg name=opt/fsc/hv/ram-mib,string=128 \
    -fw_cfg name=opt/fsc/hv/fb,string=800x600 \
    -fw_cfg name=opt/fsc/hv/cmdline,string=vt.global_cursor_default=0 \
    -fw_cfg "name=opt/fsc/hv/kernel,file=$VMLINUZ" \
    -fw_cfg "name=opt/fsc/hv/initrd,file=$W/initrd.gz" >"$W/qemu.out" 2>&1 &
qpid=$!
trap 'kill "$qpid" 2>/dev/null || true; wait "$qpid" || true' EXIT
export QMP_PID=$qpid
printf -v SHOTCHECK 'bash %q --check "{}"' "$ROOT/harness/hv/hv_fb.sh"
export SHOTCHECK
if ! python3 -I "$ROOT/scripts/qmp_drive.py" "$sock" "$log" "$W" \
    'wait:(?m)^\[G0\].*HV-FB-WRITTEN:30' shotcheck:boot-fb:6 \
    'wait:(?m)^\[HV\] teardown: free pages .* OK:12' quit; then
    tail -n 40 "$log"
    tail -n 10 "$W/qemu.out"
    exit 1
fi
wait "$qpid"
printf 'HV boot framebuffer PASS (screenshot: %s/boot-fb.ppm)\n' "$W"
