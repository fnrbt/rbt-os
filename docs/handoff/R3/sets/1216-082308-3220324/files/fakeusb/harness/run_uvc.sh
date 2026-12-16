#!/usr/bin/env bash
# Linux oracle for the fakeusb UVC cameras: boot the host's kernel with a
# busybox initrd (uvcvideo + deps, v4l2-ctl, v4l2-compliance, uvccap) on a
# q35 (or pc) machine with the camera model on QEMU's fsc-usb-model device,
# run uvc_guest.sh, then judge with uvc_verdict.py (strict dmesg).
#
# Env:
#   NAME       run dir fakeusb/runs/<NAME> (default uvc-<pid>)
#   PROFILE    c270 (external webcam, default) | b751 (ThinkPad X1C10 integrated RGB+IR)
#   HC         xhci (qemu-xhci at 00:14.0 like the ADL PCH xHCI, default) | ehci (ich9-usb-ehci1 at 00:1d.0)
#   PORT       root port (default: b751 8 = internal port, c270 2 = external port)
#   TRANSPORT  iso (default) | bulk
#   TESTS      guest tests (default all: enum formats compliance capture controls unplug suspend audio)
#   MODEL_ARGS extra model args
#   UVC_MODARGS uvcvideo module args (e.g. 'dyndbg=+p trace=0xffff')
#   ICOUNT     default shift=1,sleep=off; off = none
#   ACCEL      tcg (default) | kvm
#   QEMU_BIN   default fakegpu/qemu/prefix/bin/qemu-system-x86_64
#   MODEL_SO   default fakeusb/Native/out/libfakeusb_model.so
#   TIMEOUT    host safety timeout seconds (default 2400)
# Never uses /tmp or a display.  Exit status = verdict (0 = PASS).
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="${ROOT:-$(cd "$H/../.." && pwd)}"
export TMPDIR="${TMPDIR_TRACKW:-/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackW/tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

KVER="${KVER:-$(uname -r)}"
NAME="${NAME:-uvc-$$}"
PROFILE="${PROFILE:-c270}"
HC="${HC:-xhci}"
TRANSPORT="${TRANSPORT:-iso}"
MACHINE="${MACHINE:-q35}"
TESTS="${TESTS:-enum formats compliance capture controls unplug suspend audio}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
ACCEL="${ACCEL:-tcg}"
TIMEOUT="${TIMEOUT:-2400}"
source "$(dirname "${BASH_SOURCE[0]}")/../../scripts/timescale.sh" && ts_scale TIMEOUT   # load factor (b run B_TIME_SCALE)
MODEL_SO="${MODEL_SO:-$ROOT/fakeusb/Native/out/libfakeusb_model.so}"
QEMU="${QEMU_BIN:-$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64}"
if [[ -z "${PORT:-}" ]]; then [[ $PROFILE = b751 ]] && PORT=8 || PORT=2; fi
W="${WORKDIR:-$ROOT/fakeusb/runs/$NAME}"
mkdir -p "$W" && find "$W" -mindepth 1 -maxdepth 1 ! -name 'pins.*' -exec rm -rf {} +
W="$(cd "$W" && pwd)"
LOG="$W/serial.log"

KC="$ROOT/fakegpu/runs/.kernel/vmlinuz-$KVER"
if [[ ! -r "$KC" ]]; then
    mkdir -p "$(dirname "$KC")"
    sudo -n cp "/boot/vmlinuz-$KVER" "$KC" && sudo -n chown "$(id -u):$(id -g)" "$KC" || {
        echo "cannot copy /boot/vmlinuz-$KVER" >&2; exit 3; }
fi
[[ -r "$MODEL_SO" ]] || { echo "model .so missing: $MODEL_SO" >&2; exit 3; }
[[ -x "$QEMU" ]] || { echo "QEMU missing: $QEMU" >&2; exit 3; }
"$QEMU" -device help 2>/dev/null | grep -q '"fsc-usb-model"' || { echo "$QEMU has no fsc-usb-model device" >&2; exit 3; }
DEPS="$("$H/deps.sh")" || exit 3
cp "$MODEL_SO" "$W/model.so"

# ---- initrd: busybox, v4l-utils (+libs), uvccap, modules with deps
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,etc}
cp /usr/bin/busybox "$I/bin/"
ln -s busybox "$I/bin/sh"
cp "$DEPS/uvccap" "$I/bin/"
for b in v4l2-ctl v4l2-compliance; do
    cp "$DEPS/x/usr/bin/$b" "$I/bin/"
    for lib in $(LD_LIBRARY_PATH="$DEPS/x/usr/lib/x86_64-linux-gnu" ldd "$DEPS/x/usr/bin/$b" | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
        [[ -e "$I/lib64/$(basename "$lib")" ]] && continue
        mkdir -p "$I/lib64"; cp -L "$lib" "$I/lib64/"
    done
done
mkdir -p "$I/lib/x86_64-linux-gnu" && cp -L "$I"/lib64/* "$I/lib/x86_64-linux-gnu/" 2>/dev/null
echo "/lib64" >"$I/etc/ld.so.conf"
MODS=(uvcvideo); [[ $PROFILE = c270 ]] && MODS+=(snd-usb-audio)
declare -A seen; ORDER=()
addmod() {   # post-order: dependencies first
    local m=$1 p d
    [[ -n "${seen[$m]:-}" ]] && return; seen[$m]=1
    p=$(modinfo -k "$KVER" -n "$m" 2>/dev/null) || return 0
    [[ $p = "(builtin)" || -z $p ]] && return 0
    for d in $(modinfo -k "$KVER" -F depends "$m" | tr ',' ' '); do addmod "$d"; done
    ORDER+=("$p")
}
for m in "${MODS[@]}"; do addmod "$m"; done
: >"$I/mods/order"
for p in "${ORDER[@]}"; do
    b=$(basename "$p"); b=${b%.zst}
    case "$p" in *.zst) zstd -q -d -c "$p" >"$I/mods/$b" ;; *) cp "$p" "$I/mods/$b" ;; esac
    echo "$b" >>"$I/mods/order"
done
cp "$H/uvc_guest.sh" "$I/bin/uvc_guest.sh"
cat >"$I/init" <<EOF
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp
export LD_LIBRARY_PATH=/lib64
echo "[uvc] start \$(uname -r)"
for m in \$(cat /mods/order); do
  a=""; [ \$m = uvcvideo.ko ] && a="${UVC_MODARGS:-}"
  insmod /mods/\$m \$a || echo "[uvc] insmod \$m failed"
done
sleep 3
PROFILE=$PROFILE TESTS="$TESTS" CAPS="${CAPS:-}" HOSTCTL=1 sh /bin/uvc_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
sleep 2
echo b >/proc/sysrq-trigger
sleep 30
EOF
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz")
rm -rf "$I"

# ---- controller + ACPI port description
ACPI=()
case $HC in
xhci)
    HCSLOT=14.0
    HCDEV="qemu-xhci,id=hc0,p2=10,p3=4,addr=$HCSLOT"
    ADROFF=4     # qemu-xhci: raw ports 1-4 are USB3, 5-14 USB2
    ;;
ehci)
    HCSLOT=1d.0
    HCDEV="ich9-usb-ehci1,id=hc0,addr=$HCSLOT"
    ADROFF=0
    ;;
*) echo "HC=xhci|ehci" >&2; exit 2 ;;
esac
if [[ $MACHINE = q35 ]] && command -v iasl >/dev/null; then
    if [[ $PROFILE = b751 ]]; then
        aml=$(python3 -I "$H/gen_ssdt_usb.py" --slot "$HCSLOT" --adr-offset $ADROFF --out "$W" --internal "$PORT" --external 1 --external 2) || exit 3
    else
        aml=$(python3 -I "$H/gen_ssdt_usb.py" --slot "$HCSLOT" --adr-offset $ADROFF --out "$W" --internal 8 --external "$PORT") || exit 3
    fi
    ACPI=(-acpitable "file=$aml")
fi
ARGS="--profile $PROFILE --transport $TRANSPORT ${MODEL_ARGS:-}"
MON="$W/mon.sock"
ICARGS=(); [[ -n "$ICOUNT" && $ACCEL = tcg ]] && ICARGS=(-icount "$ICOUNT")
# QTRACE="usb_xhci_queue_event,usb_xhci_ep_*": QEMU trace events into $W/qemu.trace
if [[ -n "${QTRACE:-}" ]]; then
    for t in ${QTRACE//,/ }; do ICARGS+=(-trace "enable=$t"); done
    ICARGS+=(-D "$W/qemu.trace")
fi
CMD=("$QEMU" -machine "$MACHINE" -accel "$ACCEL" "${ICARGS[@]}" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 panic=-1 rdinit=/init ${APPEND:-}"
     "${ACPI[@]}"
     -device "$HCDEV"
     -device "{\"driver\":\"fsc-usb-model\",\"id\":\"cam0\",\"bus\":\"hc0.0\",\"port\":\"$PORT\",\"model\":\"$W/model.so\",\"log\":\"$W/model.log\",\"args\":\"$ARGS\",\"pcap\":\"$W/usb.pcap\"}"
     -smp "${SMP:-2}" -m 1024 -vga none -display none -net none -monitor "unix:$MON,server,nowait" -serial stdio -no-reboot)
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
start=$(date +%s.%N)
if [[ -x "$ROOT/tools/build/b" ]]; then "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --max "$TIMEOUT" --tag "fakeusb run_uvc $W" || true; fi
python3 -I "$H/hostctl.py" "$LOG" "$MON" /machine/peripheral/cam0 "$W/hostctl.log" &
HCTL=$!
timeout "${TIMEOUT}s" "${CMD[@]}" </dev/null >"$LOG" 2>"$W/qemu.stderr"
qrc=$?
kill $HCTL 2>/dev/null; wait $HCTL 2>/dev/null
end=$(date +%s.%N)
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')
echo "workdir=$W profile=$PROFILE hc=$HC port=$PORT transport=$TRANSPORT machine=$MACHINE accel=$ACCEL icount=${ICOUNT:-off} qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/uvc_verdict.py" "$W" --profile "$PROFILE" --hc "$HC" --tests "$TESTS" ${CAPS:+--want-caps $(echo "$CAPS" | tr ',' '\n' | grep -c .)} --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
rm -f "$W/initrd.cpio.gz" "$W/model.so"
[[ $rc = 0 ]] && rm -f "$W/usb.pcap"
exit $rc
