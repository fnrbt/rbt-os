#!/usr/bin/env bash
# Linux oracle for the xHCI controller model (Xhci/, libfakexhci.so): the
# unmodified xhci_hcd of KVER drives it through QEMU's fsc-pci-model, with this
# directory's USB device models on its root ports.  No QEMU USB code is
# involved (no qemu-xhci).  Guest checks: oracle_guest.sh; judge:
# oracle_verdict.py.  The camera oracle on qemu-xhci is harness/run_uvc.sh.
#
# Runs on vst only, one VM at a time under flock /tmp/vst-qemu.lock.
#
# Env:
#   NAME        run dir models/usb/runs/<NAME> (default xhci-<pid>)
#   MACHINE     pc (default) | q35
#   SMP         guest CPUs (default 2)
#   ACCEL       tcg (default) | kvm
#   ICOUNT      default shift=1,sleep=off (tcg only); off = none
#   IRQ         msix (default) | msi | intx: what the guest must end up using
#   APPEND      extra kernel cmdline
#   TESTS       default "pci probe roothub enum irq rw audio hid hotplug reload"
#               ("soak" = 60 short streams, run it alone: pci probe enum soak)
#   MODEL_ARGS  default: SuperSpeed disk on port 1, high-speed disk on port 5,
#               full-speed audio + HID device on port 6
#   MODEL_SO    default models/usb/Xhci/Native/out/libfakexhci.so
#   KVER        guest kernel (default 7.0.0-38-generic)
#   TIMEOUT     VM budget in seconds (default 600)
#   LOCK_WAIT   seconds to wait for the QEMU lock (default 1800)
#   DRY_RUN     1 = print the command line only
# Exit status = verdict (0 = PASS).
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../.." && pwd)"
export TMPDIR="${TMPDIR:-$H/runs/.tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

export KVER="${KVER:-7.0.0-38-generic}"
source "$ROOT/scripts/hostfiles.sh"
NAME="${NAME:-xhci-$$}"
MACHINE="${MACHINE:-pc}"
SMP="${SMP:-2}"
ACCEL="${ACCEL:-tcg}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off || $ACCEL != tcg ]] && ICOUNT=""
IRQ="${IRQ:-msix}"
TESTS="${TESTS:-pci probe roothub enum irq rw audio hid hotplug reload}"
MODEL_ARGS="${MODEL_ARGS:---dev 1:msc --dev 5:msc --dev 6:dock-audio}"
APPEND="${APPEND:-}"
case $IRQ in
    msix) ;;
    msi) MODEL_ARGS+=" --no-msix" ;;
    intx) APPEND+=" pci=nomsi" ;;
    *) echo "IRQ=msix|msi|intx" >&2; exit 2 ;;
esac
TIMEOUT="${TIMEOUT:-600}"
source "$ROOT/scripts/timescale.sh"
ts_scale TIMEOUT
MODEL_SO="${MODEL_SO:-$H/Xhci/Native/out/libfakexhci.so}"

QEMU="${QEMU_BIN:-}"
for q in "$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64" "$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64"; do
    [[ -z "$QEMU" && -x "$q" ]] && QEMU="$q"
done

W="${WORKDIR:-$H/runs/$NAME}"
mkdir -p "$W" && find "$W" -mindepth 1 -maxdepth 1 ! -name 'pins.*' -exec rm -rf {} +
W="$(cd "$W" && pwd)"
LOG="$W/serial.log"
MON="$(sock_dir "$W")/monitor.sock"
FW=(); SLOT=03.0
[[ "$MACHINE" = q35 ]] && { FW=(-bios "$OVMF_FD"); SLOT=05.0; }
ICARGS=(); [[ -n "$ICOUNT" ]] && ICARGS=(-icount "$ICOUNT")
CPU=(); [[ $ACCEL = kvm ]] && CPU=(-cpu host)
KC="${VMLINUZ:-/boot/vmlinuz-$KVER}"

CMD=("$QEMU" -machine "$MACHINE" -accel "$ACCEL" "${CPU[@]}" "${ICARGS[@]}" "${FW[@]}" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 log_buf_len=8M panic=-1 rdinit=/init $APPEND"
     -device "fsc-pci-model,id=xhci0,addr=$SLOT,model=$W/model.so,log=$W/model.log,args=$MODEL_ARGS"
     -smp "$SMP" -m 1024 -vga none -display none -net none -serial stdio -no-reboot
     -monitor "unix:$MON,server=on,wait=off")
if [[ "${DRY_RUN:-0}" = 1 ]]; then printf '%q ' "${CMD[@]}"; echo; exit 0; fi

[[ "$(hostname)" = vst ]] || { echo "refusing to start QEMU on $(hostname): this oracle runs on vst" >&2; exit 3; }
[[ -x "$QEMU" ]] || { echo "missing QEMU binary: $QEMU" >&2; exit 3; }
[[ -r "$KC" ]] || { echo "unreadable Linux kernel: $KC" >&2; exit 3; }
[[ -r "$MODEL_SO" ]] || { echo "model .so missing: $MODEL_SO (dotnet publish models/usb/Xhci/Native/FakeXhci.Native.fsproj -c Release -r linux-x64 -o models/usb/Xhci/Native/out)" >&2; exit 3; }

# The lock can be hours away: take it first, so the run tests the build of its
# own time.  Preparing the initrd under it costs a second or two.
exec 9>/tmp/vst-qemu.lock
flock -w "${LOCK_WAIT:-1800}" 9 || { echo "QEMU lock /tmp/vst-qemu.lock is busy" >&2; exit 3; }
cp "$MODEL_SO" "$W/model.so"
MODEL_SHA=$(sha256sum <"$W/model.so" | cut -c1-16)

# ---- initrd: busybox, class drivers (xhci_hcd and usbcore are built in), tools
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods}
cp "${BUSYBOX:-/usr/bin/busybox}" "$I/bin/busybox"
ln -s busybox "$I/bin/sh"
for t in pcmio uac2pat; do gcc -O2 -Wall -static -o "$I/bin/$t" "$H/harness/$t.c" || exit 3; done
declare -A seen
: >"$I/mods/order"
addmod() {   # dependencies first
    local m=$1 p d b
    [[ -n "${seen[$m]:-}" ]] && return; seen[$m]=1
    p=$(modinfo -b "${MODROOT:-/}" -k "$KVER" -n "$m") || { echo "no module $m for $KVER" >&2; exit 3; }
    [[ $p = "(builtin)" ]] && return
    for d in $(modinfo -b "${MODROOT:-/}" -k "$KVER" -F depends "$m" | tr ',' ' '); do addmod "$d"; done
    b=$(basename "$p"); b=${b%.zst}
    case "$p" in *.zst) zstd -q -d -c "$p" >"$I/mods/$b" ;; *) cp "$p" "$I/mods/$b" ;; esac
    echo "$b" >>"$I/mods/order"
}
for m in usb_storage usbhid hid_generic evdev snd_usb_audio usbmon; do addmod "$m"; done
cp "$H/oracle_guest.sh" "$I/bin/oracle_guest.sh"
cat >"$I/init" <<EOF2
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp; mount -t debugfs debugfs /sys/kernel/debug
echo "[xhci] start \$(uname -r)"
for m in \$(cat /mods/order); do insmod /mods/\$m || echo "[t] insmod FAIL \$m"; done
TESTS="$TESTS" IRQ=$IRQ sh /bin/oracle_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
sleep 1
echo b >/proc/sysrq-trigger
sleep 30
EOF2
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz")
rm -rf "$I"

printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
: >"$LOG"
python3 -I "$H/harness/hostctl.py" "$LOG" "$MON" /machine/peripheral/xhci0 "$W/hostctl.log" 9>&- &
HCTL=$!
start=$(date +%s.%N)
timeout "${TIMEOUT}s" "${CMD[@]}" </dev/null >"$LOG" 2>"$W/qemu.stderr" 9>&-
qrc=$?
end=$(date +%s.%N)
flock -u 9
kill $HCTL 2>/dev/null; wait $HCTL 2>/dev/null
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')
echo "workdir=$W kver=$KVER machine=$MACHINE smp=$SMP accel=$ACCEL icount=${ICOUNT:-off} irq=$IRQ model_sha=$MODEL_SHA args='$MODEL_ARGS' append='$APPEND' qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/oracle_verdict.py" "$W" --kver "$KVER" --tests "$TESTS" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
rm -f "$W/initrd.cpio.gz" "$W/model.so" "$MON"
exit $rc
