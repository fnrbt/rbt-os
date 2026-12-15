#!/usr/bin/env bash
# Track H: Debian + sway guest under our VMM, shown through virtio-gpu.
# Checks (Linux is the oracle):
#   - the guest reaches sway with a terminal (HV-DESKTOP-READY on ttyS0)
#   - the guest's own screenshot (grim, PPM) hashes the same as the window
#     our OS shows (QEMU screendump of the GOP framebuffer, cropped to the
#     guest mode at 0,0 where the stub compositor blits)
#   - typed keys reach the terminal: scripted key events (fw_cfg
#     opt/fsc/hv/keys) type "echo HV-KEYS-OK > /dev/ttyS0" + Enter into foot
# Needs the disk from mkdistro.sh (DISTRO=dir with fscvm-debian.img, vmlinuz,
# initrd.img). Runs QEMU with an NVMe drive (bdev "FSCVM-debian"), -vga std.
set -u
if [[ -z ${ROOT:-} && -x $PWD/tools/build/b ]]; then ROOT=$PWD; fi
ROOT=${ROOT:-$(cd "$(dirname "$0")/../.." && pwd)}
DISTRO=${DISTRO:?DISTRO=dir from mkdistro.sh}
MODE_W=${MODE_W:-1024}; MODE_H=${MODE_H:-768}
TIMEOUT=${TIMEOUT:-900}
MEMORY=${MEMORY:-6144}
GMEM=${GUEST_MEM:-2048}
W=${WORKDIR:-$ROOT/fakegpu/runs/hv-desktop-$$}
rm -rf "$W"; mkdir -p "$W/esp/EFI/BOOT"
EFI=${EFI:-${B_PIN_EFI:-}}
[[ -n $EFI ]] || EFI=$("$ROOT/tools/build/b" path efi)
cp "$EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
QEMU=${QEMU_BIN:-qemu-system-x86_64}
[[ -z ${QEMU_BIN:-} && -x $ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64 ]] && QEMU=$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64
OVMF=${OVMF:-${OVMF_CODE:-/usr/share/OVMF/OVMF_CODE_4M.fd}}
# overlay so the pinned image stays pristine
qemu-img create -q -f qcow2 -F raw -b "$DISTRO/fscvm-debian.img" "$W/disk.qcow2"
CMDLINE="root=/dev/vda1 rw quiet systemd.show_status=0"
FW=(-fw_cfg "name=opt/fsc/hv,string=linux"
    -fw_cfg "name=opt/fsc/hv/kernel,file=$DISTRO/vmlinuz"
    -fw_cfg "name=opt/fsc/hv/initrd,file=$DISTRO/initrd.img"
    -fw_cfg "name=opt/fsc/hv/cmdline,string=$CMDLINE"
    -fw_cfg "name=opt/fsc/hv/mem,string=$GMEM"
    -fw_cfg "name=opt/fsc/hv/smp,string=${GUEST_SMP:-2}"
    -fw_cfg "name=opt/fsc/hv/acpi,string=1"
    -fw_cfg "name=opt/fsc/hv/boots,string=1"
    -fw_cfg "name=opt/fsc/hv/gpu,string=${MODE_W}x${MODE_H}"
    -fw_cfg "name=opt/fsc/hv/disk,string=FSCVM-debian")
# keys: "text" typed after HV-DESKTOP-READY (the stub compositor injects them)
printf 'echo HV-KEYS-OK > /dev/ttyS0\n' > "$W/keys.txt"
FW+=(-fw_cfg "name=opt/fsc/hv/keys,file=$W/keys.txt")
LOG=$W/serial.log
MON=$W/mon.sock
export B_VM_MEM=$MEMORY
LAUNCH=("$ROOT/tools/build/b" vm --kvm --)
[[ -n ${HV_DIRECT:-} ]] && LAUNCH=()
"${LAUNCH[@]}" timeout "$TIMEOUT" "$QEMU" -machine q35 -enable-kvm -cpu host -m "$MEMORY" -smp "${HOST_SMP:-2}" \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
    -drive format=raw,file=fat:rw:"$W/esp" \
    -drive file="$W/disk.qcow2",if=none,id=vmd,format=qcow2,cache=writeback -device nvme,serial=fscvm0,drive=vmd \
    -vga std -display none -serial file:"$LOG" -monitor unix:"$MON",server=on,wait=off -no-reboot \
    "${FW[@]}" > "$W/qemu.out" 2>&1 &
QP=$!
# wait for the guest's screenshot hash, then take ours
GH=""
for _ in $(seq 1 $((TIMEOUT - 30))); do
    sleep 1
    GH=$(tr -d '\r' < "$LOG" 2>/dev/null | grep -a "HV-GRIM" | tail -1)
    [[ -n $GH ]] && break
    kill -0 $QP 2>/dev/null || break
done
OURS=""
if [[ -n $GH ]]; then
    sleep 3
    python3 -I - "$MON" "$W/screen.ppm" <<'PY'
import socket, sys, time
s = socket.socket(socket.AF_UNIX); s.connect(sys.argv[1])
time.sleep(0.3); s.recv(65536)
s.sendall(f"screendump {sys.argv[2]}\n".encode()); time.sleep(2)
PY
    OURS=$(python3 -I - "$W/screen.ppm" "$MODE_W" "$MODE_H" <<'PY'
import sys, hashlib
d = open(sys.argv[1], 'rb').read()
w, h = int(sys.argv[2]), int(sys.argv[3])
# P6 header: magic, width height, maxval, each on its own line
parts = d.split(b"\n", 3)
fw, fh = map(int, parts[1].split())
px = parts[3]
rows = b"".join(px[y * fw * 3:(y * fw + w) * 3] for y in range(h))
print(hashlib.sha256(rows).hexdigest())
PY
)
fi
for _ in $(seq 1 60); do
    tr -d '\r' < "$LOG" | grep -aq "HV-KEYS-OK" && break
    sleep 1
done
kill $QP 2>/dev/null; wait $QP 2>/dev/null
tr -d '\r' < "$LOG" > "$W/serial.txt"
rc=0
grep -a "\[HV\]\|HV-" "$W/serial.txt" | tail -${SHOW:-30}
grep -aq "HV-DESKTOP-READY" "$W/serial.txt" || { echo "MISSING: HV-DESKTOP-READY"; rc=1; }
GHASH=$(echo "$GH" | awk '{print $NF}')
echo "guest grim sha256: ${GHASH:-none}"
echo "our window sha256: ${OURS:-none}"
[[ -n $GHASH && $GHASH == "$OURS" ]] || { echo "MISMATCH: guest screenshot vs our scanout"; rc=1; }
grep -aq "HV-KEYS-OK" "$W/serial.txt" || { echo "MISSING: HV-KEYS-OK (typed keys)"; rc=1; }
if grep -aqE "KERNEL PANIC|\[HV\] stop:|\[G0\].*(cut here|BUG:|Oops|Call Trace|Kernel panic)" "$W/serial.txt"; then rc=1; fi
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) desktop dir=$W"
exit $rc
