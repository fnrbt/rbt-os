#!/usr/bin/env bash
# Linux oracle for the fakenic I226-V model: boot a busybox initrd guest with
# the host's igc.ko on Q's fsc-pci-model device (+ QEMU user-net), run the
# NIC acceptance sequence, then judge with igc_verdict.py (strict).
#
# Env:
#   NAME        run dir models/nic/runs/<NAME> (default igc-<pid>)
#   MACHINE     pc (default) | q35 (PCIe: extended caps, AER/DSN/LTR/PTM/L1SS)
#   SMP         guest CPUs (default 2): igc uses min(4,cpus) queues -> MSI-X
#               vectors = queue vectors + 1 ("other")
#   APPEND      extra kernel cmdline (pci=nomsi -> legacy INTx; igc has no
#               MSI-only knob, so the MSI path is MSIX=0, see below)
#   MSIX        1 (default) | 0: model --no-msix (no MSI-X capability), igc
#               falls back to MSI
#   ICOUNT      default shift=1,sleep=off (deterministic guest time); off = none
#   TESTS       space list (default "probe link ethtool net bulk offload rss selftest stats soak reload");
#               offload/rss use iperf3 (pinned debs, models/nic/harness/get_iperf3.sh)
#   IPERF_S     seconds per iperf3 run (default 5)
#   SOAK_S      soak seconds of guest time (default 120)
#   BULK_MB     TCP bulk size per direction (default 8)
#   MODEL_ARGS  extra model args (e.g. --link-speed 1000, --hw-lint is always on)
#   LINK_DELAY  model autoneg ms (default model's)
#   TIMEOUT     host safety timeout seconds (default 1500)
# Never uses /tmp or a display.  Exit status = verdict (0 = PASS).
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../../.." && pwd)"
export TMPDIR="${TMPDIR_TRACKI:-$ROOT/models/nic/runs/.tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

KVER="${KVER:-7.0.0-48-generic}"
source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF / firmware / modules (b run)
NAME="${NAME:-igc-$$}"
MACHINE="${MACHINE:-pc}"
SMP="${SMP:-2}"
MSIX="${MSIX:-1}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
TESTS="${TESTS:-link ethtool net bulk offload rss selftest stats soak reload}"
SOAK_S="${SOAK_S:-120}"
BULK_MB="${BULK_MB:-8}"
TIMEOUT="${TIMEOUT:-1500}"
source "$ROOT/scripts/timescale.sh"
ts_scale TIMEOUT
MODEL_SO="${MODEL_SO:-$ROOT/models/nic/Native/out/libfakenic_igc.so}"
QEMU="$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64"
W="${WORKDIR:-$ROOT/models/nic/runs/$NAME}"
mkdir -p "$W" && find "$W" -mindepth 1 -maxdepth 1 ! -name 'pins.*' -exec rm -rf {} +
W="$(cd "$W" && pwd)"
LOG="$W/serial.log"
MAC="${MAC:-52:54:00:12:26:01}"

KC="$ROOT/models/gpu/runs/.kernel/vmlinuz-$KVER"
if [[ ! -r "$KC" ]]; then
    mkdir -p "$(dirname "$KC")"
    sudo -n cp "/boot/vmlinuz-$KVER" "$KC" && sudo -n chown "$(id -u):$(id -g)" "$KC" || {
        echo "cannot copy /boot/vmlinuz-$KVER" >&2; exit 3; }
fi
[[ -r "$MODEL_SO" ]] || { echo "model .so missing: $MODEL_SO" >&2; exit 3; }
# Private copy: a rebuild of the .so while QEMU runs must not swap code under it.
cp "$MODEL_SO" "$W/model.so"

# ---- TCP peer on the host (QEMU user-net maps 10.0.2.2 -> 127.0.0.1)
PORT=$(python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])')
python3 -I "$H/bulk_peer.py" "$PORT" "$W/bulk_peer.log" &
PEER=$!
IPERF=; IPORT=
case " $TESTS " in *" offload "*|*" rss "*)
    IP3=$("$H/get_iperf3.sh") || { echo "iperf3 unavailable" >&2; exit 3; }
    IPLIB=$IP3/usr/lib/x86_64-linux-gnu
    IPORT=$(python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])')
    LD_LIBRARY_PATH=$IPLIB "$IP3/usr/bin/iperf3" -s -B 127.0.0.1 -p "$IPORT" --logfile "$W/iperf3_server.log" &
    IPERF=$!
esac
trap 'kill $PEER $IPERF 2>/dev/null' EXIT

# ---- initrd: busybox + ethtool (+libs) + igc.ko
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,lib64,lib/x86_64-linux-gnu,etc}
cp /usr/bin/busybox "$I/bin/"
ln -s busybox "$I/bin/sh"
cp /usr/sbin/ethtool "$I/bin/ethtool"
for lib in $(ldd /usr/sbin/ethtool | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
    mkdir -p "$I$(dirname "$lib")"; cp -L "$lib" "$I$lib"
done
if [[ -n $IPORT ]]; then
    cp "$IP3/usr/bin/iperf3" "$I/bin/iperf3"
    for lib in $(LD_LIBRARY_PATH=$IPLIB ldd "$IP3/usr/bin/iperf3" | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
        case $lib in "$IP3"/*) dst=/usr/lib/x86_64-linux-gnu/$(basename "$lib");; *) dst=$lib;; esac
        mkdir -p "$I$(dirname "$dst")"; cp -L "$lib" "$I$dst"
    done
    # glibc dlopens libgcc_s for pthread_cancel (iperf3 -t ends its threads that way)
    g=$(ldconfig -p | awk '/libgcc_s.so.1 .*x86-64/ {print $NF; exit}')
    [[ -n $g ]] && { mkdir -p "$I$(dirname "$g")"; cp -L "$g" "$I$g"; }
fi
zstd -q -d -c "$MOD_DIR/kernel/drivers/net/ethernet/intel/igc/igc.ko.zst" >"$I/mods/igc.ko"
cp "$H/igc_guest.sh" "$I/bin/igc_guest.sh"
cat >"$I/init" <<EOF
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp
echo "[igc] start \$(uname -r)"
insmod /mods/igc.ko
sleep 2
TESTS="$TESTS" SOAK_S=$SOAK_S BULK_MB=$BULK_MB PORT=$PORT IPORT=$IPORT IPERF_S=${IPERF_S:-5} IGC_KO=/mods/igc.ko sh /bin/igc_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
echo b >/proc/sysrq-trigger
sleep 30
EOF
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz")
rm -rf "$I"

DEVPROPS="model=$W/model.so,netdev=n0,mac=$MAC,log=$W/model.log,addr=03.0"
ARGS="--hw-lint ${MODEL_ARGS:-}"
[[ "$MSIX" = "0" ]] && ARGS="$ARGS --no-msix"
FW=()
if [[ "$MACHINE" = q35 ]]; then
    FW=(-bios "$OVMF_FD")
    DEVPROPS="${DEVPROPS/addr=03.0/addr=05.0}"
fi
ICARGS=(); [[ -n "$ICOUNT" ]] && ICARGS=(-icount "$ICOUNT")
CMD=("$QEMU" -machine "$MACHINE" -accel tcg "${ICARGS[@]}" "${FW[@]}" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 panic=-1 rdinit=/init ${APPEND:-}"
     -netdev user,id=n0
     -device "fsc-pci-model,$DEVPROPS,args=$ARGS"
     -smp "$SMP" -m 1024 -vga none -display none -monitor none -serial stdio -no-reboot)
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
start=$(date +%s.%N)
# Host-wide VM run slot: wait here (before any timer starts) until one of the
# shared slots is free; held until this shell exits.  `tools/build/b status --vm`.
if [[ -x "$ROOT/tools/build/b" ]]; then "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --max "$TIMEOUT" --tag "fakenic run_igc $W" || true; fi
timeout "${TIMEOUT}s" "${CMD[@]}" </dev/null >"$LOG" 2>"$W/qemu.stderr"
qrc=$?
end=$(date +%s.%N)
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')
kill $PEER $IPERF 2>/dev/null; wait $PEER 2>/dev/null
echo "workdir=$W machine=$MACHINE smp=$SMP msix=$MSIX icount=${ICOUNT:-off} append='${APPEND:-}' qemu_rc=$qrc elapsed=${elapsed}s"
IRQ=msix; [[ "$MSIX" = 0 ]] && IRQ=msi; [[ " ${APPEND:-} " == *" pci=nomsi "* ]] && IRQ=intx
python3 -I "$H/igc_verdict.py" "$W" --irq "$IRQ" --tests "$TESTS" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
rm -f "$W/initrd.cpio.gz" "$W/model.so"
exit $rc
