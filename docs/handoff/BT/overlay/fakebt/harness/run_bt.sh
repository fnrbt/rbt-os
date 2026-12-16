#!/usr/bin/env bash
# Linux oracle for the fakebt Bluetooth dongles: boot the host kernel with a
# busybox initrd (btusb + btintel/btmtk and deps, the vendor firmware from
# linux-firmware, BlueZ btmgmt/hciconfig) on q35 with the dongle model on
# QEMU's fsc-usb-model device behind qemu-xhci, run bt_guest.sh, then judge
# with bt_verdict.py (strict dmesg).
#
# Env:
#   NAME       run dir fakebt/runs/<NAME> (default bt-<pid>)
#   PROFILE    ax211 (default) | mt7922
#   FWDIR      linux-firmware tree (default /lib/firmware; .zst decompressed)
#   TESTS      guest tests (default: setup power cycle)
#   MODEL_ARGS extra model args
#   PORT       root port (default 10: internal USB2 port like the X1's 1-10)
#   ACCEL      tcg (default) | kvm;  ICOUNT default shift=1,sleep=off; off = none
#   QEMU_BIN, MODEL_SO, TIMEOUT (default 1800)
# Never uses /tmp or a display.  Exit status = verdict (0 = PASS).
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="${ROOT:-$(cd "$H/../.." && pwd)}"
FSC="${FSC_ROOT:-$ROOT}"
export TMPDIR="${TMPDIR_TRACKBT:-$ROOT/fakebt/runs/.tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

KVER="${KVER:-$(uname -r)}"
NAME="${NAME:-bt-$$}"
PROFILE="${PROFILE:-ax211}"
TESTS="${TESTS:-setup power cycle}"
FWDIR="${FWDIR:-/lib/firmware}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
ACCEL="${ACCEL:-tcg}"
TIMEOUT="${TIMEOUT:-1800}"
PORT="${PORT:-10}"
MODEL_SO="${MODEL_SO:-$ROOT/fakebt/Native/out/libfakebt_model.so}"
QEMU="${QEMU_BIN:-$FSC/fakegpu/qemu/prefix/bin/qemu-system-x86_64}"
W="${WORKDIR:-$ROOT/fakebt/runs/$NAME}"
mkdir -p "$W" && find "$W" -mindepth 1 -maxdepth 1 -exec rm -rf {} +
W="$(cd "$W" && pwd)"
LOG="$W/serial.log"

KC="$FSC/fakegpu/runs/.kernel/vmlinuz-$KVER"
if [[ ! -r "$KC" ]]; then
    mkdir -p "$(dirname "$KC")"
    sudo -n cp "/boot/vmlinuz-$KVER" "$KC" && sudo -n chown "$(id -u):$(id -g)" "$KC" || {
        echo "cannot copy /boot/vmlinuz-$KVER" >&2; exit 3; }
fi
[[ -r "$MODEL_SO" ]] || { echo "model .so missing: $MODEL_SO" >&2; exit 3; }
[[ -x "$QEMU" ]] || { echo "QEMU missing: $QEMU" >&2; exit 3; }
case $PROFILE in
ax211) FW=(intel/ibt-0040-0041.sfi intel/ibt-0040-0041.ddc); VMOD=btintel ;;
mt7922) FW=(mediatek/BT_RAM_CODE_MT7922_1_1_hdr.bin); VMOD=btmtk ;;
*) echo "PROFILE=ax211|mt7922" >&2; exit 2 ;;
esac
cp "$MODEL_SO" "$W/model.so"

# ---- initrd: busybox, BlueZ tools (+libs), firmware, modules with deps
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,etc,lib/firmware}
cp /usr/bin/busybox "$I/bin/"
ln -s busybox "$I/bin/sh"
TOOLS="btmgmt hciconfig l2ping rfkill rtcwake"
case " $TESTS " in *" ctl"*) TOOLS="$TOOLS dbus-daemon bluetoothd bluetoothctl" ;; esac
for b in $TOOLS; do
    p=$(command -v $b) || { echo "missing host tool $b" >&2; exit 3; }
    cp "$p" "$I/bin/"
    for lib in $(ldd "$p" | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
        [[ -e "$I/lib64/$(basename "$lib")" ]] && continue
        mkdir -p "$I/lib64"; cp -L "$lib" "$I/lib64/"
    done
done
mkdir -p "$I/lib/x86_64-linux-gnu" && cp -L "$I"/lib64/* "$I/lib/x86_64-linux-gnu/" 2>/dev/null
for f in "${FW[@]}"; do
    mkdir -p "$I/lib/firmware/$(dirname "$f")"
    if [[ -r "$FWDIR/$f" ]]; then cp "$FWDIR/$f" "$I/lib/firmware/$f"
    elif [[ -r "$FWDIR/$f.zst" ]]; then zstd -q -d -c "$FWDIR/$f.zst" >"$I/lib/firmware/$f"
    else echo "firmware missing: $FWDIR/$f" >&2; exit 3; fi
    sha256sum "$I/lib/firmware/$f" | sed "s|$I/lib/firmware/||" >>"$W/firmware.sha256"
done
declare -A seen; ORDER=()
addmod() {
    local m=$1 p d
    [[ -n "${seen[$m]:-}" ]] && return; seen[$m]=1
    p=$(modinfo -k "$KVER" -n "$m" 2>/dev/null) || return 0
    [[ $p = "(builtin)" || -z $p ]] && return 0
    for d in $(modinfo -k "$KVER" -F depends "$m" | tr ',' ' '); do addmod "$d"; done
    ORDER+=("$p")
}
for m in btusb cmac; do addmod "$m"; done   # cmac: SMP crypto (ecdh_generic is built in here)
: >"$I/mods/order"
for p in "${ORDER[@]}"; do
    b=$(basename "$p"); b=${b%.zst}
    case "$p" in *.zst) zstd -q -d -c "$p" >"$I/mods/$b" ;; *) cp "$p" "$I/mods/$b" ;; esac
    echo "$b" >>"$I/mods/order"
done
cp "$H/bt_guest.sh" "$I/bin/bt_guest.sh"
# BlueZ daemon side (only for the bluetoothctl tests): a private system bus
# with an allow-all policy, root-only passwd, state on tmpfs.
if [[ " $TESTS " = *" ctl"* ]]; then
    mkdir -p "$I/etc/dbus-1" "$I/run/dbus" "$I/var/lib/bluetooth" "$I/etc/bluetooth"
    printf 'root:x:0:0:root:/:/bin/sh\nmessagebus:x:100:100::/:/bin/false\n' >"$I/etc/passwd"
    printf 'root:x:0:\nmessagebus:x:100:\n' >"$I/etc/group"
    cat >"$I/etc/dbus-1/system.conf" <<'EOD'
<!DOCTYPE busconfig PUBLIC "-//freedesktop//DTD D-Bus Bus Configuration 1.0//EN"
 "http://www.freedesktop.org/standards/dbus/1.0/busconfig.dtd">
<busconfig>
  <type>system</type>
  <listen>unix:path=/run/dbus/system_bus_socket</listen>
  <auth>EXTERNAL</auth>
  <policy context="default">
    <allow user="*"/><allow own="*"/><allow send_type="method_call"/>
    <allow send_destination="*" eavesdrop="true"/><allow receive_sender="*"/>
  </policy>
</busconfig>
EOD
    printf '[General]\nName = fakebt-host\n[Policy]\nAutoEnable=false\n' >"$I/etc/bluetooth/main.conf"
fi
cat >"$I/init" <<EOI
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp
export LD_LIBRARY_PATH=/lib64
echo "[bt] start \$(uname -r)"
for m in \$(cat /mods/order); do
  insmod /mods/\$m ${MODARGS:-} || echo "[bt] insmod \$m failed"
done
PROFILE=$PROFILE TESTS="$TESTS" sh /bin/bt_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
sleep 2
echo b >/proc/sysrq-trigger
sleep 30
EOI
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz")
rm -rf "$I"

ARGS="--profile $PROFILE ${MODEL_ARGS:-}"
MON="$W/mon.sock"
ICARGS=(); [[ -n "$ICOUNT" && $ACCEL = tcg ]] && ICARGS=(-icount "$ICOUNT")
CMD=("$QEMU" -machine q35 -accel "$ACCEL" "${ICARGS[@]}" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 panic=-1 no_console_suspend rdinit=/init ${APPEND:-}"
     -rtc base=utc,clock=vm
     -device "qemu-xhci,id=hc0,p2=10,p3=4,addr=14.0"
     -device "{\"driver\":\"fsc-usb-model\",\"id\":\"bt0\",\"bus\":\"hc0.0\",\"port\":\"$PORT\",\"model\":\"$W/model.so\",\"log\":\"$W/model.log\",\"args\":\"$ARGS\",\"pcap\":\"$W/usb.pcap\"}"
     -smp "${SMP:-2}" -m 1024 -vga none -display none -net none -monitor "unix:$MON,server,nowait" -serial stdio -no-reboot)
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
start=$(date +%s.%N)
if [[ -x "$FSC/tools/build/b" ]]; then "$FSC/tools/build/b" vm hold --pid "$BASHPID" --max "$TIMEOUT" --tag "fakebt run_bt $W" || true; fi
timeout "${TIMEOUT}s" "${CMD[@]}" </dev/null >"$LOG" 2>"$W/qemu.stderr" &
QPID=$!
# Watchdog: each guest step announces "[bt] STEP <name> <deadline-s>"; a step
# that overruns (or a boot that never reaches the first step) ends the VM
# through the monitor so the slot is freed and the model still logs its end.
BOOT_DEADLINE=${BOOT_DEADLINE:-300}
cur="boot"; dl=$BOOT_DEADLINE; since=$(date +%s)
while kill -0 $QPID 2>/dev/null; do
    sleep 2
    last=$(grep -a -o '\[bt\] STEP [a-z0-9]* [0-9]*' "$LOG" 2>/dev/null | tail -n 1)
    if [[ -n "$last" ]]; then
        set -- $last; n="$3 #$(grep -a -c '\[bt\] STEP ' "$LOG")"
        if [[ "$n" != "$cur" ]]; then cur="$n"; dl=$4; since=$(date +%s); fi
    fi
    if (( $(date +%s) - since > dl )); then
        echo "DEADLINE step=${cur%% *} after ${dl}s" >"$W/watchdog.txt"
        python3 -I -c 'import socket,sys; s=socket.socket(socket.AF_UNIX); s.connect(sys.argv[1]); s.sendall(b"quit\n")' "$MON" 2>/dev/null
        for _ in 1 2 3 4 5; do kill -0 $QPID 2>/dev/null || break; sleep 2; done
        kill $QPID 2>/dev/null
        break
    fi
done
wait $QPID
qrc=$?
end=$(date +%s.%N)
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')
echo "workdir=$W profile=$PROFILE port=$PORT accel=$ACCEL icount=${ICOUNT:-off} qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/bt_verdict.py" "$W" --profile "$PROFILE" --tests "$TESTS" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
rm -f "$W/initrd.cpio.gz" "$W/model.so"
[[ $rc = 0 ]] && rm -f "$W/usb.pcap"
exit $rc
