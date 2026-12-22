#!/usr/bin/env bash
# Linux oracle for RTL8125B or RTL8168H/8111H: boot a busybox initrd guest with
# the host's r8169.ko (+ realtek.ko PHY driver, phylink.ko, rtl8125b-2.fw) on
# Q's fsc-pci-model device (+ QEMU user-net), run the acceptance sequence,
# then judge with r8169_verdict.py (strict).
#
# Env:
#   NAME        run dir models/nic/runs/<NAME>.<pid> (default NAME r8125-<pid>)
#   MACHINE     pc (default) | q35 (PCIe: extended caps reachable, ASPM/L1SS)
#   SMP         guest CPUs (default 2)
#   IRQ         msix (default) | msi (model --no-msix) | intx (pci=nomsi)
#   ICOUNT      default shift=1,sleep=off (deterministic guest time); off = none
#   TESTS       default "probe link ethtool net dhcp bulk offload role forced flap rpm suspend stats reload"
#   SOAK_S      soak seconds of guest time (default 120)
#   BULK_MB     TCP bulk size per direction (default 8)
#   RTL_CHIP    8125b (default) | e3000 (Killer 8125B) | 8168h (gigabit MAC/PHY)
#   ACCEL       tcg (default) | kvm (no icount)
#   MODEL_ARGS  extra model args (e.g. --link-speed 1000); --hw-lint is always on
#   MODEL_SO    model library (default models/nic/NativeRtl8125/out/libfakenic_rtl8125.so)
#   TIMEOUT     host safety timeout seconds (default 300; 1800 when TESTS has soak).
#               A normal run takes 40-90 s; a stalled guest must not hold a VM slot long.
# Never uses /tmp or a display.  Exit status = verdict (0 = PASS).
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../../../.." && pwd)"
[[ -n "${FSC_ROOT:-}" ]] && ROOT="$FSC_ROOT"
export TMPDIR="${TMPDIR:-$ROOT/models/nic/runs/.tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

source "$ROOT/scripts/hostfiles.sh"
_hf BUSYBOX /usr/bin/busybox
NAME="${NAME:-r8125-$$}"
MACHINE="${MACHINE:-pc}"
SMP="${SMP:-2}"
IRQ="${IRQ:-msix}"
source "$H/chip.sh" || exit 2
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
TESTS="${TESTS:-probe link ethtool net dhcp bulk offload role forced flap rpm suspend stats reload}"
SOAK_S="${SOAK_S:-120}"
BULK_MB="${BULK_MB:-8}"
case " $TESTS " in *" soak "*) TIMEOUT="${TIMEOUT:-1800}" ;; *) TIMEOUT="${TIMEOUT:-300}" ;; esac
source "$ROOT/scripts/timescale.sh"
ts_scale TIMEOUT
MODEL_SO="${MODEL_SO:-$ROOT/models/nic/NativeRtl8125/out/libfakenic_rtl8125.so}"
QEMU="${QEMU:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
# unique per run: concurrent runs with the same NAME (wave gates, selftests)
# must not share (and wipe) one dir
W="${WORKDIR:-$ROOT/models/nic/runs/$NAME.$$}"
mkdir -p "$W" && find "$W" -mindepth 1 -maxdepth 1 ! -name 'pins.*' -exec rm -rf {} +
W="$(cd "$W" && pwd)"
if [[ -n "${B_SOCK_DIR:-}" ]]; then QS="$B_SOCK_DIR/r8125-$$.qmp"; else QS="$W/qmp.sock"; fi   # 108-byte socket path limit
LOG="$W/serial.log"
MAC="${MAC:-52:54:00:81:25:01}"
KM="$MOD_DIR/kernel/drivers/net"

if [[ -z ${VMLINUZ:-} ]]; then
    _hf VMLINUZ "$ROOT/models/gpu/runs/.kernel/vmlinuz-$KVER"
    if [[ ! -r "$VMLINUZ" ]]; then
        mkdir -p "$(dirname "$VMLINUZ")"
        sudo -n cp "/boot/vmlinuz-$KVER" "$VMLINUZ" && sudo -n chown "$(id -u):$(id -g)" "$VMLINUZ" || {
            echo "cannot copy /boot/vmlinuz-$KVER" >&2; exit 3; }
    fi
fi
[[ -r "$VMLINUZ" ]] || { echo "guest kernel missing: $VMLINUZ" >&2; exit 3; }
[[ -r "$MODEL_SO" ]] || { echo "model .so missing: $MODEL_SO" >&2; exit 3; }
cp "$MODEL_SO" "$W/model.so"

# ---- TCP peer on the host (QEMU user-net maps 10.0.2.2 -> 127.0.0.1)
PORT=$(python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])')
python3 -I "$ROOT/models/nic/harness/bulk_peer.py" "$PORT" "$W/bulk_peer.log" &
PEER=$!
: >"$LOG"
python3 -I "$H/hostctl.py" "$LOG" "$QS" n0 "$W/hostctl.log" &
CTL=$!
trap 'kill $PEER $CTL 2>/dev/null' EXIT

# ---- initrd: busybox + ethtool (+libs) + phylink/realtek/r8169 + firmware
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,lib64,lib/x86_64-linux-gnu,lib/firmware/rtl_nic,etc}
cp "$BUSYBOX" "$I/bin/busybox" || exit 3
ln -s busybox "$I/bin/sh"
cp /usr/sbin/ethtool "$I/bin/ethtool"
for lib in $(ldd /usr/sbin/ethtool | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
    mkdir -p "$I$(dirname "$lib")"; cp -L "$lib" "$I$lib"
done
for m in phy/phylink phy/realtek/realtek ethernet/realtek/r8169; do
    zstd -q -d -c "$KM/$m.ko.zst" >"$I/mods/$(basename $m).ko"
done
# 802.1Q for the VLAN offload check (dependency order: llc stp garp mrp 8021q)
KN="$MOD_DIR/kernel/net"
for m in llc/llc 802/stp 802/garp 802/mrp 8021q/8021q; do
    zstd -q -d -c "$KN/$m.ko.zst" >"$I/mods/$(basename $m).ko" 2>/dev/null || rm -f "$I/mods/$(basename $m).ko"
done
# the firmware exactly as the distro ships it (zstd; FW_LOADER_COMPRESS_ZSTD=y)
cp "$FW_DIR/rtl_nic/$rtl_firmware" "$I/lib/firmware/rtl_nic/" || exit 3
cp "$H/r8125_guest.sh" "$I/bin/r8125_guest.sh"
cp "$H/udhcpc.script" "$I/bin/udhcpc.script"
cat >"$I/init" <<EOF2
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp
echo "[r8125] start \$(uname -r)"
insmod /mods/phylink.ko
insmod /mods/realtek.ko
insmod /mods/r8169.ko
for m in llc stp garp mrp 8021q; do [ -e /mods/\$m.ko ] && insmod /mods/\$m.ko; done
sleep 2
TESTS="$TESTS" SOAK_S=$SOAK_S BULK_MB=$BULK_MB PORT=$PORT HOSTCTL=1 R8169_KO=/mods/r8169.ko sh /bin/r8125_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
sleep 2   # let the UART drain: the sysrq printk would cut into the marker
echo b >/proc/sysrq-trigger
sleep 30
EOF2
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz")
rm -rf "$I"

DEVPROPS="model=$W/model.so,netdev=n0,mac=$MAC,log=$W/model.log,addr=03.0"
ARGS="--hw-lint ${MODEL_ARGS:-} $rtl_device_args"
EXTRA_APPEND=""
case "$IRQ" in
    msi) ARGS="$ARGS --no-msix" ;;
    intx) EXTRA_APPEND="pci=nomsi" ;;
esac
FW=()
if [[ "$MACHINE" = q35 ]]; then
    FW=(-bios "$OVMF_FD")
    DEVPROPS="${DEVPROPS/addr=03.0/addr=07.0}"
fi
accel=(-accel tcg)
case ${ACCEL:-tcg} in
    tcg) [[ -n "$ICOUNT" ]] && accel+=(-icount "$ICOUNT") ;;
    kvm) accel=(-accel kvm -cpu host); ICOUNT="" ;;
    *) echo "unsupported ACCEL=$ACCEL" >&2; exit 2 ;;
esac
CMD=("$QEMU" -machine "$MACHINE" "${accel[@]}" "${FW[@]}" -kernel "$VMLINUZ" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 panic=-1 rdinit=/init $EXTRA_APPEND ${APPEND:-}"
     -netdev user,id=n0
     -device "fsc-pci-model,$DEVPROPS,args=$ARGS"
     -qmp "unix:$QS,server=on,wait=off"
     -smp "$SMP" -m 1024 -vga none -display none -monitor none -serial "file:$LOG" -no-reboot)
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
if [[ -x "$ROOT/tools/build/b" ]]; then "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --max "$TIMEOUT" --tag "fakenic run_r8125 $W" || true; fi
start=$(date +%s.%N)
timeout "${TIMEOUT}s" "${CMD[@]}" </dev/null >"$W/qemu.stdout" 2>"$W/qemu.stderr"
qrc=$?
end=$(date +%s.%N)
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')
kill $PEER $CTL 2>/dev/null; wait $PEER $CTL 2>/dev/null
echo "workdir=$W machine=$MACHINE smp=$SMP irq=$IRQ icount=${ICOUNT:-off} qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/r8169_verdict.py" "$W" --chip "$RTL_CHIP" --tests "$TESTS" --irq "$IRQ" --machine "$MACHINE" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
rm -f "$W/initrd.cpio.gz" "$W/model.so" "$QS"
exit $rc
