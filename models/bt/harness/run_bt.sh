#!/usr/bin/env bash
# Linux oracle for the fakebt Bluetooth dongles: boot the pinned Linux kernel
# with a busybox initrd (btusb + btintel/btmtk and deps, vendor firmware from
# linux-firmware, BlueZ btmgmt/hciconfig) on q35 with the dongle model on
# QEMU's fsc-usb-model device behind qemu-xhci, run bt_guest.sh, then judge
# with bt_verdict.py (strict dmesg).
#
# Env:
#   NAME       run dir models/bt/runs/<NAME> (default bt-<pid>)
#   PROFILE    ax211 (default) | mt7922
#   TESTS      guest tests (default: setup power cycle; raw HCI always checked)
#   MODEL_ARGS extra model args
#   PORT       root port (default 10: internal USB2 port like the X1's 1-10)
#   ACCEL      tcg (default) | kvm;  ICOUNT default shift=1,sleep=off; off = none
#   QEMU_BIN, MODEL_SO, TIMEOUT (default 1800), BOOT_DEADLINE (default 300)
#   QEMU_LOCK  file to flock around QEMU instead of taking a b vm slot; set by
#              run_oracle.sh, which also provides the host files (no b run)
#   GUEST_PRE  guest script to run after the modules are loaded, before
#              bt_guest.sh
# Never uses /tmp or a display.  Exit status = verdict (0 = PASS).
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="${ROOT:-$(cd "$H/../../.." && pwd)}"
FSC="$(realpath -s "${FSC_ROOT:-$ROOT}")"
B="$FSC/tools/build/b"
export TMPDIR="${TMPDIR_TRACKBT:-$ROOT/models/bt/runs/.tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

if [[ -z ${B_PIN_DIR:-} && -z ${QEMU_LOCK:-} ]]; then
    B_PINS='qemu native:models/bt/Native nonative' exec "$B" run "$H/run_bt.sh"
fi
source "$ROOT/scripts/hostfiles.sh" || exit 3
: "${VMLINUZ:?Pinned Linux kernel missing}" "${MODROOT:?Pinned module root missing}" "${BUSYBOX:?Pinned BusyBox missing}"

NAME="${NAME:-bt-$$}"
PROFILE="${PROFILE:-ax211}"
TESTS="${TESTS:-setup power cycle}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
ACCEL="${ACCEL:-tcg}"
TIMEOUT="${TIMEOUT:-1800}"
PORT="${PORT:-10}"
MODEL_SO="${MODEL_SO:-$ROOT/models/bt/Native/out/libfakebt_model.so}"
QEMU="$(realpath -s "${QEMU_BIN:-$FSC/models/gpu/qemu/prefix/bin/qemu-system-x86_64}")"
W="${WORKDIR:-$ROOT/models/bt/runs/$NAME}"
mkdir -p "$W" || exit 3
W="$(cd "$W" && pwd)"
rm -rf -- "$W/initrd"
rm -f -- "$W"/{firmware.sha256,watchdog.txt,mon.sock,model.log,usb.pcap}

[[ -r "$VMLINUZ" ]] || { echo "pinned Linux kernel missing: $VMLINUZ" >&2; exit 3; }
[[ -d "$MOD_DIR" ]] || { echo "pinned kernel modules missing: $MOD_DIR" >&2; exit 3; }
[[ -r "$MODEL_SO" ]] || { echo "model .so missing: $MODEL_SO" >&2; exit 3; }
[[ -x "$QEMU" ]] || { echo "QEMU missing: $QEMU" >&2; exit 3; }
case $PROFILE in
ax211) FW=(intel/ibt-0040-0041.sfi intel/ibt-0040-0041.ddc) ;;
mt7922) FW=(mediatek/BT_RAM_CODE_MT7922_1_1_hdr.bin) ;;
*) echo "PROFILE=ax211|mt7922" >&2; exit 2 ;;
esac
cp "$MODEL_SO" "$W/model.so"

# ---- initrd: busybox, BlueZ tools (+libs), firmware, modules with deps
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,etc,lib/firmware}
cp "$BUSYBOX" "$I/bin/busybox" || exit 3
ln -s busybox "$I/bin/sh"
TOOLS="btmgmt hciconfig hcitool"
for t in $TESTS; do
    case "$t" in
        l2ping|rfkill) TOOLS="$TOOLS $t" ;;
        hid) "${CC:-cc}" -Wall -Wextra -Werror -static -O2 "$H/hid_oracle.c" -o "$I/bin/hid-oracle" || exit 3 ;;
        audio) "${CC:-cc}" -Wall -Wextra -Werror -static -O2 "$H/sco_oracle.c" -o "$I/bin/sco-oracle" || exit 3 ;;
        suspend|suspend-reset) TOOLS="$TOOLS rtcwake" ;;
        ctl) TOOLS="$TOOLS dbus-daemon bluetoothd bluetoothctl" ;;
    esac
done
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
    if [[ -r "$FW_DIR/$f" ]]; then cp "$FW_DIR/$f" "$I/lib/firmware/$f" || exit 3
    elif [[ -r "$FW_DIR/$f.zst" ]]; then zstd -q -d -c "$FW_DIR/$f.zst" >"$I/lib/firmware/$f" || exit 3
    else echo "pinned firmware missing: $FW_DIR/$f" >&2; exit 3; fi
    sha256sum "$I/lib/firmware/$f" | sed "s|$I/lib/firmware/||" >>"$W/firmware.sha256"
done
declare -A seen; ORDER=()
addmod() {
    local m=$1 p d
    [[ -n "${seen[$m]:-}" ]] && return; seen[$m]=1
    p=$(modinfo -b "$MODROOT" -k "$KVER" -n "$m") || exit 3
    [[ $p = "(builtin)" ]] && return 0
    for d in $(modinfo -b "$MODROOT" -k "$KVER" -F depends "$m" | tr ',' ' '); do addmod "$d"; done
    ORDER+=("$p")
}
for m in btusb cmac; do addmod "$m"; done   # cmac: SMP crypto (ecdh_generic is built in here)
if [[ " $TESTS " = *" hid "* ]]; then
    addmod hid_generic
    addmod hidp
fi
: >"$I/mods/order"
for p in "${ORDER[@]}"; do
    b=$(basename "$p"); b=${b%.zst}
    case "$p" in *.zst) zstd -q -d -c "$p" >"$I/mods/$b" ;; *) cp "$p" "$I/mods/$b" ;; esac
    echo "$b" >>"$I/mods/order"
done
cp "$H/bt_guest.sh" "$I/bin/bt_guest.sh"
if [[ -n "${GUEST_PRE:-}" ]]; then cp "$GUEST_PRE" "$I/bin/guest_pre.sh" || exit 3; fi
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
[ -r /bin/guest_pre.sh ] && PROFILE=$PROFILE sh /bin/guest_pre.sh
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

ARGS="--profile $PROFILE"
if [[ " $TESTS " = *" hid "* ]]; then ARGS+=" --env hid"
elif [[ " $TESTS " = *" audio "* ]]; then ARGS+=" --env audio"; fi
ARGS+=" ${MODEL_ARGS:-}"
ICARGS=(); [[ -n "$ICOUNT" && $ACCEL = tcg ]] && ICARGS=(-icount "$ICOUNT")
# XHCI_RESET_ON_RESUME (bit 7): exercise recovery from a real HCRST
# without treating the controller's unimplemented CRS as the trigger.
if [[ " $TESTS " = *" suspend-reset "* ]]; then APPEND="${APPEND:-} xhci_hcd.quirks=128"; fi
CMD=("$QEMU" -machine q35 -accel "$ACCEL" "${ICARGS[@]}" -kernel "$VMLINUZ" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 panic=-1 no_console_suspend rdinit=/init ${APPEND:-}"
     -rtc base=utc,clock=vm
     -device "qemu-xhci,id=hc0,p2=10,p3=4,addr=14.0"
     -device "{\"driver\":\"fsc-usb-model\",\"id\":\"bt0\",\"bus\":\"hc0.0\",\"port\":\"$PORT\",\"model\":\"$W/model.so\",\"log\":\"$W/model.log\",\"args\":\"$ARGS\",\"pcap\":\"$W/usb.pcap\"}"
     -smp "${SMP:-2}" -m 1024 -vga none -display none -net none -monitor "unix:mon.sock,server,nowait" -serial stdio -no-reboot)
printf 'cd %q; ' "$W" >"$W/cmdline.txt"
printf '%q ' "${CMD[@]}" >>"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
VMARGS=()
[[ $ACCEL = kvm ]] && VMARGS+=(--kvm)
if [[ -n ${QEMU_LOCK:-} ]]; then
    exec {lockfd}>>"$QEMU_LOCK" && flock "$lockfd" || exit 3
else
    "$B" vm hold "${VMARGS[@]}" --pid "$BASHPID" --weight "${SMP:-2}" --mem 1024 --max "$TIMEOUT" --tag "fakebt $PROFILE" || exit 3
fi
start=$(date +%s.%N)
(cd "$W" && python3 -I "$H/bt_watchdog.py" "$TIMEOUT" "${BOOT_DEADLINE:-300}" "${CMD[@]}")
qrc=$?
end=$(date +%s.%N)
if [[ -n ${QEMU_LOCK:-} ]]; then exec {lockfd}>&-; else "$B" vm release --pid "$BASHPID"; fi
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')
echo "workdir=$W profile=$PROFILE port=$PORT accel=$ACCEL icount=${ICOUNT:-off} qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/bt_verdict.py" "$W" --profile "$PROFILE" --tests "$TESTS" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
if (( qrc != 0 )); then rc=1; fi
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
rm -f "$W/initrd.cpio.gz" "$W/model.so"
[[ $rc = 0 ]] && rm -f "$W/usb.pcap"
exit $rc
