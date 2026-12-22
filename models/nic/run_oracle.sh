#!/usr/bin/env bash
# Linux oracle for the fakenic models: RTL8125B under the distro's r8169 and
# Intel I225-V / I226-V under the distro's igc, on an unmodified Linux kernel.
# Runs on vst only (QEMU must not run on the dev host).
#
# Boots a busybox initrd with the host's own signed modules on QEMU's
# fsc-pci-model device, runs oracle_guest.sh (identity, MAC, IRQ and DMA checks,
# then the shared acceptance steps r8125_guest.sh / igc_guest.sh) and judges
# serial.log, dmesg, the TCP peer's log and the model log with oracle_verdict.py.
#
# Env:
#   CHIP        rtl8125 (default) | i225 | i226
#   NAME        run dir models/nic/runs/<NAME> (default oracle-<chip>-<pid>)
#   MACHINE     pc (default) | q35
#   SMP         guest CPUs (default 2)
#   IRQ         msix (default) | msi (model --no-msix) | intx (pci=nomsi)
#   TESTS       acceptance steps passed to the shared guest script
#   ICOUNT      default shift=1,sleep=off; off = none
#   MODEL_SO    model library (default: this tree's published one)
#   MODEL_ARGS  extra model args (--hw-lint is always on)
#   MAC         default 52:54:00:c0:de:<per chip>
#   APPEND      extra kernel cmdline
#   KVER        guest kernel version (default 7.0.0-38-generic)
#   TIMEOUT     QEMU budget in seconds, not counting the lock wait (default 420)
#   QEMU_BIN    QEMU binary (default <root>/fakegpu/qemu/prefix/bin/...)
#   QEMU_LOCK   host-wide QEMU lock (default /tmp/vst-qemu.lock); "held" when the
#               caller already holds it (taking it twice would deadlock)
#   DRY_RUN     1: print the QEMU command line and exit
#
# Exit status = verdict (0 = PASS, 1 = FAIL, 2 = usage, 3 = missing prerequisite).
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../.." && pwd)"
export TMPDIR="${TMPDIR:-$H/runs/.tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

export KVER="${KVER:-7.0.0-38-generic}"
source "$ROOT/scripts/hostfiles.sh"
source "$ROOT/scripts/timescale.sh"

CHIP="${CHIP:-rtl8125}"
MACHINE="${MACHINE:-pc}"
SMP="${SMP:-2}"
IRQ="${IRQ:-msix}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
TIMEOUT="${TIMEOUT:-420}"
ts_scale TIMEOUT
QEMU_LOCK="${QEMU_LOCK:-/tmp/vst-qemu.lock}"

IGC_TESTS="link ethtool net bulk offload rss selftest stats reload"
case "$CHIP" in
    rtl8125)
        DRIVER=r8169; PCI_ID=10ec:8125; SO=NativeRtl8125/out/libfakenic_rtl8125.so
        CHIP_ARGS="--device-id 0x8125"; MAC="${MAC:-52:54:00:c0:de:25}"
        TESTS="${TESTS:-probe link ethtool net dhcp bulk offload role forced flap rpm suspend stats reload}"
        STEPS="$H/rtl8125/harness/r8125_guest.sh" ;;
    i225)
        DRIVER=igc; PCI_ID=8086:15f3; SO=Native/out/libfakenic_igc.so
        CHIP_ARGS="--device-id 0x15f3 --revision 0x03"; MAC="${MAC:-52:54:00:c0:de:f3}"
        TESTS="${TESTS:-$IGC_TESTS}"; STEPS="$H/harness/igc_guest.sh" ;;
    i226)
        DRIVER=igc; PCI_ID=8086:125c; SO=Native/out/libfakenic_igc.so
        CHIP_ARGS="--device-id 0x125c"; MAC="${MAC:-52:54:00:c0:de:5c}"
        TESTS="${TESTS:-$IGC_TESTS}"; STEPS="$H/harness/igc_guest.sh" ;;
    *) echo "unsupported CHIP=$CHIP (rtl8125 | i225 | i226)" >&2; exit 2 ;;
esac
MODEL_SO="${MODEL_SO:-$H/$SO}"
has() { [[ " $TESTS " == *" $1 "* ]]; }

ARGS="--hw-lint $CHIP_ARGS ${MODEL_ARGS:-}"
APPEND="${APPEND:-}"
case "$IRQ" in
    msix) ;;
    msi) ARGS="$ARGS --no-msix" ;;
    intx) APPEND="$APPEND pci=nomsi" ;;
    *) echo "unsupported IRQ=$IRQ" >&2; exit 2 ;;
esac
case "$MACHINE" in
    pc) FW=(); SLOT=03.0 ;;
    q35) FW=(-bios "$OVMF_FD"); SLOT=05.0; [[ $CHIP = rtl8125 ]] && SLOT=07.0 ;;
    *) echo "unsupported MACHINE=$MACHINE" >&2; exit 2 ;;
esac

if [[ -n "${QEMU_BIN:-}" ]]; then QEMU="$QEMU_BIN"
elif [[ -x "$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64" ]]; then QEMU="$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64"
else QEMU="$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64"; fi
KC="${VMLINUZ:-/boot/vmlinuz-$KVER}"

NAME="${NAME:-oracle-$CHIP-$$}"
[[ "$NAME" =~ ^[A-Za-z0-9._-]+$ && "$NAME" != .* ]] || { echo "bad NAME=$NAME" >&2; exit 2; }
W="$H/runs/$NAME"
mkdir -p "$W" && find "$W" -mindepth 1 -maxdepth 1 -exec rm -rf {} +
LOG="$W/serial.log"
QS="$(sock_dir "$W")/qmp.sock"

ICARGS=(); [[ -n "$ICOUNT" ]] && ICARGS=(-icount "$ICOUNT")
CMD=("$QEMU" -machine "$MACHINE" -accel tcg "${ICARGS[@]}" "${FW[@]}" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 log_buf_len=8M panic=-1 rdinit=/init $APPEND"
     -netdev user,id=n0
     -device "fsc-pci-model,model=$W/model.so,netdev=n0,mac=$MAC,log=$W/model.log,addr=$SLOT,args=$ARGS"
     -qmp "unix:$QS,server=on,wait=off"
     -smp "$SMP" -m 1024 -vga none -display none -monitor none -serial "file:$LOG" -no-reboot)
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
if [[ "${DRY_RUN:-0}" = 1 ]]; then cat "$W/cmdline.txt"; exit 0; fi

[[ "$(uname -n)" = vst || "${ORACLE_HOST_OK:-0}" = 1 ]] || { echo "refusing to start QEMU on $(uname -n): run on vst" >&2; exit 3; }
[[ -x "$QEMU" ]] || { echo "missing QEMU binary: $QEMU" >&2; exit 3; }
[[ -r "$KC" ]] || { echo "unreadable Linux kernel: $KC" >&2; exit 3; }
[[ -r "$MODEL_SO" ]] || { echo "model .so missing: $MODEL_SO (dotnet publish -c Release -r linux-x64 -o out)" >&2; exit 3; }
cp "$MODEL_SO" "$W/model.so" || exit 3
sha256sum "$MODEL_SO" "$KC" >"$W/inputs.sha256"

# ---- initrd: busybox, ethtool, the distro's modules and PHY firmware
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,etc}
add_bin() {  # $1 = binary, $2 = extra library dir: copy with its shared libraries
    local lib dst
    cp "$1" "$I/bin/" || exit 3
    for lib in $(LD_LIBRARY_PATH="${2:-}" ldd "$1" | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
        dst="$lib"; [[ -n "${2:-}" && "$lib" == "$2"/* ]] && dst="/usr/lib/x86_64-linux-gnu/$(basename "$lib")"
        mkdir -p "$I$(dirname "$dst")"; cp -L "$lib" "$I$dst" || exit 3
    done
}
add_mod() {  # $1 = path below kernel/ without .ko.zst
    local f="$MOD_DIR/kernel/$1.ko"
    if [[ -r "$f.zst" ]]; then zstd -q -d -c "$f.zst" >"$I/mods/$(basename "$1").ko"
    else cp "$f" "$I/mods/"; fi || { echo "missing module $1 under $MOD_DIR" >&2; exit 3; }
    sha256sum "$I/mods/$(basename "$1").ko" | sed "s#$I##" >>"$W/inputs.sha256"
}
cp "${BUSYBOX:-/usr/bin/busybox}" "$I/bin/busybox" || exit 3
ln -s busybox "$I/bin/sh"
add_bin /usr/sbin/ethtool
if [[ $DRIVER = r8169 ]]; then
    MODS="phylink realtek r8169 llc stp garp mrp 8021q"
    for m in drivers/net/phy/phylink drivers/net/phy/realtek/realtek drivers/net/ethernet/realtek/r8169 \
             net/llc/llc net/802/stp net/802/garp net/802/mrp net/8021q/8021q; do add_mod "$m"; done
    mkdir -p "$I/lib/firmware/rtl_nic"
    cp "$FW_DIR/rtl_nic/rtl8125b-2.fw.zst" "$I/lib/firmware/rtl_nic/" || exit 3
else
    MODS="igc"
    add_mod drivers/net/ethernet/intel/igc/igc
fi

free_port() { python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])'; }
PIDS=()
trap 'kill "${PIDS[@]}" 2>/dev/null; rm -f "$W/initrd.cpio.gz" "$W/model.so" "$QS"' EXIT
IPORT=
if [[ $DRIVER = igc ]] && { has offload || has rss; }; then
    IP3="$(bash "$H/harness/get_iperf3.sh")" || { echo "iperf3 unavailable" >&2; exit 3; }
    IPLIB="$IP3/usr/lib/x86_64-linux-gnu"
    add_bin "$IP3/usr/bin/iperf3" "$IPLIB"
    g=$(ldconfig -p | awk '/libgcc_s.so.1 .*x86-64/ {print $NF; exit}')   # dlopened by pthread_cancel
    [[ -n "$g" ]] && { mkdir -p "$I$(dirname "$g")"; cp -L "$g" "$I$g"; }
    IPORT=$(free_port)
    LD_LIBRARY_PATH="$IPLIB" "$IP3/usr/bin/iperf3" -s -B 127.0.0.1 -p "$IPORT" --logfile "$W/iperf3_server.log" &
    PIDS+=($!)
fi
# TCP peer: QEMU user-net maps the guest's 10.0.2.2 to 127.0.0.1
PORT=$(free_port)
python3 -I "$H/harness/bulk_peer.py" "$PORT" "$W/bulk_peer.log" &
PIDS+=($!)
: >"$LOG"
if [[ $DRIVER = r8169 ]]; then   # cable pulls and wake keys requested by the guest
    python3 -I "$H/rtl8125/harness/hostctl.py" "$LOG" "$QS" n0 "$W/hostctl.log" &
    PIDS+=($!)
fi

cp "$H/oracle_guest.sh" "$I/bin/oracle_guest.sh"
cp "$STEPS" "$I/bin/steps.sh"
cp "$H/rtl8125/harness/udhcpc.script" "$I/bin/udhcpc.script"
cat >"$I/init" <<EOF
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp
export DRIVER=$DRIVER PCI_ID=$PCI_ID WANT_MAC=$MAC WANT_IRQ=$IRQ MODS="$MODS" TESTS="$TESTS"
export PORT=$PORT IPORT=$IPORT IPERF_S=${IPERF_S:-3} BULK_MB=${BULK_MB:-8} SOAK_S=${SOAK_S:-60} HOSTCTL=1
export R8169_KO=/mods/r8169.ko IGC_KO=/mods/igc.ko
sh /bin/oracle_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
sleep 2
echo b >/proc/sysrq-trigger
sleep 30
EOF
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz") || exit 3
rm -rf "$I"

LOCK=(flock "$QEMU_LOCK"); [[ "$QEMU_LOCK" = held ]] && LOCK=()
"${LOCK[@]}" bash -c 'date +%s.%N >"$0"; exec timeout "$@"' "$W/started" "${TIMEOUT}s" "${CMD[@]}" \
    </dev/null >"$W/qemu.stdout" 2>"$W/qemu.stderr"
qrc=$?
elapsed=$(awk -v a="$(cat "$W/started")" -v b="$(date +%s.%N)" 'BEGIN{printf "%.1f", b-a}')
echo "workdir=$W chip=$CHIP machine=$MACHINE smp=$SMP irq=$IRQ icount=${ICOUNT:-off} qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/oracle_verdict.py" "$W" --chip "$CHIP" --kver "$KVER" --mac "$MAC" --irq "$IRQ" --machine "$MACHINE" \
    --tests "$TESTS" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
[[ $qrc -eq 0 ]] || { echo "FAIL  qemu exit status $qrc (124 = timeout)" | tee -a "$W/verdict.txt"; rc=1; }
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc qemu_rc=$qrc elapsed=$elapsed" >"$W/result.txt"
exit $rc
