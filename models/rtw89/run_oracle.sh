#!/usr/bin/env bash
# Linux oracle probe for the fakertw89 RTL8852AE (10ec:8852) model.
# Intended to run on vst (do NOT run QEMU locally on constrained hosts).
#
# Boots a busybox initrd guest with the host's rtw89_core / rtw89_pci /
# rtw89_8852a / rtw89_8852ae stack attached to `fsc-pci-model` loading
# models/rtw89/Native/out/libfakertw89.so, executes oracle_guest.sh, and judges
# serial.log + dmesg with oracle_verdict.py.
#
# Env:
#   NAME        run dir models/rtw89/runs/<NAME> (default rtw89-<pid>)
#   MACHINE     pc (default) | q35
#   SMP         guest CPUs (default 2)
#   APPEND      extra kernel cmdline (e.g. pci=nomsi for INTx)
#   ICOUNT      default shift=1,sleep=off; off = none
#   TESTS       space list (default "pci probe reload")
#   MODEL_SO    path to libfakertw89.so
#   MAC         EFUSE MAC the driver must report (default 02:e0:4c:88:52:ae)
#   MODEL_ARGS  extra model args (e.g. "loopback=1")
#   TIMEOUT     VM slot watchdog budget in seconds (default 600)
#   DRY_RUN     if 1, build command line and exit 0 without starting QEMU
#
# Never uses /tmp or a display. Exit status = verdict (0 = PASS).
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../.." && pwd)"
export TMPDIR="${TMPDIR:-$H/runs/.tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

source "$ROOT/scripts/hostfiles.sh"
NAME="${NAME:-rtw89-$$}"
MACHINE="${MACHINE:-pc}"
SMP="${SMP:-2}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
TESTS="${TESTS:-pci probe reload}"
TIMEOUT="${TIMEOUT:-600}"
source "$ROOT/scripts/timescale.sh"
ts_scale TIMEOUT
MODEL_SO="${MODEL_SO:-$H/Native/out/libfakertw89.so}"
QEMU="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
W="${WORKDIR:-$H/runs/$NAME}"
mkdir -p "$W" && find "$W" -mindepth 1 -maxdepth 1 ! -name 'pins.*' -exec rm -rf {} +
W="$(cd "$W" && pwd)"
LOG="$W/serial.log"
MON="$(sock_dir "$W")/monitor.sock"
MAC="${MAC:-02:e0:4c:88:52:ae}"

DEVPROPS="model=$W/model.so,netdev=n0,mac=$MAC,log=$W/model.log,addr=03.0,id=wifi0"
FW=()
if [[ "$MACHINE" = q35 ]]; then
    FW=(-bios "$OVMF_FD")
    DEVPROPS="${DEVPROPS/addr=03.0/addr=05.0}"
fi
ARGS="${MODEL_ARGS:-}"
if [[ -n "$ARGS" ]]; then
    DEVPROPS="$DEVPROPS,args=$ARGS"
fi
ICARGS=(); [[ -n "$ICOUNT" ]] && ICARGS=(-icount "$ICOUNT")
KC="${VMLINUZ:-/boot/vmlinuz-$KVER}"

CMD=("$QEMU" -machine "$MACHINE" -accel tcg "${ICARGS[@]}" "${FW[@]}" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 log_buf_len=8M panic=-1 rdinit=/init ${APPEND:-}"
     -netdev user,id=n0
     -device "fsc-pci-model,$DEVPROPS"
     -smp "$SMP" -m 1024 -vga none -display none -serial stdio -no-reboot
     -monitor "unix:$MON,server=on,wait=off")

if [[ "${DRY_RUN:-0}" = 1 ]]; then
    printf '%q ' "${CMD[@]}"; echo
    exit 0
fi

[[ -r "$KC" ]] || { echo "unreadable Linux kernel: $KC (run on vst through tools/build/b run)" >&2; exit 3; }
[[ -r "$MODEL_SO" ]] || { echo "model .so missing: $MODEL_SO (run dotnet publish models/rtw89/Native)" >&2; exit 3; }
cp "$MODEL_SO" "$W/model.so"

# ---- initrd: busybox + rtw89 module stack + firmware
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,run,var/run,etc,lib/firmware/rtw89}
cp "${BUSYBOX:-/usr/bin/busybox}" "$I/bin/busybox"
ln -s busybox "$I/bin/sh"
MD="$MOD_DIR/kernel"
for m in lib/crypto/libarc4 net/wireless/cfg80211 net/mac80211/mac80211 \
         drivers/net/wireless/realtek/rtw89/rtw89_core \
         drivers/net/wireless/realtek/rtw89/rtw89_pci \
         drivers/net/wireless/realtek/rtw89/rtw89_8852a \
         drivers/net/wireless/realtek/rtw89/rtw89_8852ae; do
    f="$MD/$m.ko.zst"
    if [[ -r "$f" ]]; then
        zstd -q -d -c "$f" >"$I/mods/$(basename "$m").ko"
    elif [[ -r "$MD/$m.ko" ]]; then
        cp "$MD/$m.ko" "$I/mods/$(basename "$m").ko"
    else
        echo "missing module $m (.ko or .ko.zst) under $MD" >&2
        exit 3
    fi
done
for fw in rtw8852a_fw.bin; do
    if [[ -r "$FW_DIR/rtw89/$fw.zst" ]]; then
        zstd -q -d -c "$FW_DIR/rtw89/$fw.zst" >"$I/lib/firmware/rtw89/$fw"
    elif [[ -r "$FW_DIR/rtw89/$fw" ]]; then
        cp "$FW_DIR/rtw89/$fw" "$I/lib/firmware/rtw89/$fw"
    fi
done
cp "$FW_DIR/regulatory.db" "$FW_DIR/regulatory.db.p7s" "$I/lib/firmware/" 2>/dev/null || true
cp "$H/oracle_guest.sh" "$I/bin/oracle_guest.sh"
cat >"$I/init" <<EOF
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp; mount -t tmpfs tmpfs /run
echo "[rtw89] start \$(uname -r)"
TESTS="$TESTS" sh /bin/oracle_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
sleep 1
echo b >/proc/sysrq-trigger
sleep 30
EOF
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz")
rm -rf "$I"

printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
start=$(date +%s.%N)
: >"$LOG"
"$ROOT/tools/build/b" vm --max "$TIMEOUT" --tag "fakertw89 $NAME" -- "${CMD[@]}" </dev/null >"$LOG" 2>"$W/qemu.stderr"
qrc=$?
end=$(date +%s.%N)
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')
echo "workdir=$W machine=$MACHINE smp=$SMP icount=${ICOUNT:-off} append='${APPEND:-}' qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/oracle_verdict.py" "$W" --tests "$TESTS" --mac "$MAC" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
rm -f "$W/initrd.cpio.gz" "$W/model.so" "$MON"
exit $rc
