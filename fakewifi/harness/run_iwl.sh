#!/usr/bin/env bash
# Linux oracle for Intel AC 8260/8265 INIT and AX200/210/211 stations: boot a guest with
# the host's iwlwifi/iwlmvm (+ cfg80211/mac80211, iw, wpa_supplicant) on the
# fsc-pci-model device (+ QEMU user-net as the APs' uplink), run the Wi-Fi
# acceptance sequence (iwl_guest.sh), then judge with iwl_verdict.py.
#
# Env:
#   NAME        run dir fakewifi/runs/<NAME> (default iwl-<pid>)
#   MACHINE     pc (default) | q35
#   SMP         guest CPUs (default 2)
#   IWL_PLATFORM (or PLATFORM) adl-p (51F0, default) | adl-s (7AF0) | ax210 | ax200 | 8260 | 8265
#   APPEND      extra kernel cmdline
#   ICOUNT      default shift=1,sleep=off; off = none
#   TESTS       space list (default "probe up scan"); auth-recovery tests WPA2 and WPA3
#               power tests dynamic PS, TIM delivery and RF kill/recovery (ICOUNT=off)
#   MODEL_ARGS  extra model args
#   SCAN_EXPECT SSIDs the scan must list (default: the 4 default-environment APs)
#   MODPARAMS   extra iwlwifi module params (e.g. swcrypto=1)
#   TIMEOUT     VM slot watchdog budget in seconds (default 900, plus b's grace period)
# The CNVi function sits at 00:14.3 like on the real PCH, so (as there) a
# multifunction device occupies 00:14.0 (xHCI, as on ADL) for the bus scan to see it.
# Never uses /tmp or a display.  Exit status = verdict (0 = PASS).
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="${FSC_ROOT:-$(cd "$H/../.." && pwd)}"
export TMPDIR="${TMPDIR:-$H/../runs/.tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

KVER="${KVER:-7.0.0-48-generic}"
source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF / firmware / modules (b run)
NAME="${NAME:-iwl-$$}"
MACHINE="${MACHINE:-pc}"
SMP="${SMP:-2}"
PLATFORM="${IWL_PLATFORM:-${PLATFORM:-adl-p}}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
case "$PLATFORM" in
    8260|8265) TESTS="${TESTS:-probe}" ;; # split INIT; no runtime radio yet
    *) TESTS="${TESTS:-probe up scan}" ;;
esac
TIMEOUT="${TIMEOUT:-900}"
source "$ROOT/scripts/timescale.sh"
ts_scale TIMEOUT
MODEL_SO="${MODEL_SO:-$H/../Native/out/libfakewifi_iwl.so}"
QEMU="${QEMU_BIN:-$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64}"
W="${WORKDIR:-$H/../runs/$NAME}"
mkdir -p "$W" && find "$W" -mindepth 1 -maxdepth 1 ! -name 'pins.*' -exec rm -rf {} +
W="$(cd "$W" && pwd)"
LOG="$W/serial.log"
MON="$(sock_dir "$W")/monitor.sock"
MAC="${MAC:-00:93:37:a2:11:01}"
source "$ROOT/fakewifi/harness/iwl_platform.sh"
iwl_platform "$PLATFORM" || exit 2
FWN=$WF_UCODE
PNVM=$WF_PNVM
if [[ $PLATFORM = ax200 ]]; then SCAN_EXPECT=${SCAN_EXPECT-'fsc-open fsc-wpa2 fsc-wpa3'}; fi
FWD="$FW_DIR/intel/iwlwifi"

KC="${VMLINUZ:-/boot/vmlinuz-$KVER}"
[[ -r "$KC" ]] || { echo "unreadable Linux kernel: $KC (run through tools/build/b run)" >&2; exit 3; }
[[ -r "$MODEL_SO" ]] || { echo "model .so missing: $MODEL_SO" >&2; exit 3; }
cp "$MODEL_SO" "$W/model.so"
zstd -q -d -c "$FWD/$FWN.zst" >"$W/$FWN" || { echo "no firmware $FWN" >&2; exit 3; }

# ---- host TCP peer for the bulk tests (guest reaches it as 10.0.2.2:PORT)
PORT=$(python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])')
python3 -I "$H/wifi_peer.py" "$PORT" "$W/peer.log" &
PEER=$!
trap 'kill $PEER 2>/dev/null' EXIT

# ---- initrd: busybox + iw + wpa_supplicant (+libs) + wireless modules + firmware
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,etc,lib/firmware,var/run}
cp "${BUSYBOX:-/usr/bin/busybox}" "$I/bin/busybox"
ln -s busybox "$I/bin/sh"
for b in /usr/sbin/iw /usr/sbin/wpa_supplicant /usr/sbin/wpa_cli; do
    [[ -x "$b" ]] || continue
    cp "$b" "$I/bin/"
    for lib in $(ldd "$b" | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
        mkdir -p "$I$(dirname "$lib")"; cp -L "$lib" "$I$lib"
    done
done
M="$MOD_DIR/kernel"
for m in lib/crypto/libarc4 net/wireless/cfg80211 net/mac80211/mac80211 crypto/ccm crypto/cmac \
         drivers/net/wireless/intel/iwlwifi/iwlwifi drivers/net/wireless/intel/iwlwifi/mvm/iwlmvm; do
    f="$M/$m.ko.zst"; [[ -r "$f" ]] || continue
    zstd -q -d -c "$f" >"$I/mods/$(basename "$m").ko"
done
cp "$W/$FWN" "$I/lib/firmware/$FWN"
if [[ -n $PNVM ]]; then
    zstd -q -d -c "$FWD/$PNVM.zst" >"$W/$PNVM" || { echo "no firmware $PNVM" >&2; exit 3; }
    ln "$W/$PNVM" "$I/lib/firmware/$PNVM"
fi
for r in regulatory.db regulatory.db.p7s; do [[ -r $FW_DIR/$r ]] && cp "$FW_DIR/$r" "$I/lib/firmware/"; done
cp "$H/iwl_guest.sh" "$I/bin/iwl_guest.sh"
cp "$H/auth_recovery.sh" "$I/bin/auth_recovery.sh"
cat >"$I/bin/udhcpc.script" <<'UDH'
#!/bin/sh
case "$1" in
  bound|renew)
    ip addr flush dev "$interface"
    ip addr add "$ip/${mask:-24}" dev "$interface"
    for r in $router; do ip route add default via "$r" dev "$interface"; break; done ;;
  deconfig) ip addr flush dev "$interface" ;;
esac
exit 0
UDH
chmod +x "$I/bin/udhcpc.script"
cat >"$I/init" <<INIT
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp; mount -t tmpfs tmpfs /var/run
mount -t debugfs debugfs /sys/kernel/debug 2>/dev/null
echo "[iwl] start \$(uname -r)"
TESTS="$TESTS" PORT=$PORT MODPARAMS="${MODPARAMS:-}" SCAN_EXPECT="${SCAN_EXPECT-fsc-open fsc-wpa2 fsc-wpa3 fsc-6g}" sh /bin/iwl_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
echo b >/proc/sysrq-trigger
sleep 30
INIT
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz")
rm -rf "$I"

ARGS="--fw $W/$FWN --platform $PLATFORM ${IWL_MODEL_ARGS:-${MODEL_ARGS:-}}"
[[ -n $PNVM ]] && ARGS+=" --pnvm $W/$PNVM"
# radio environment: the default four APs, plus the fsc-roam pair (strong 2.4 GHz,
# weak 5 GHz, same SSID/PSK) when the roam test runs (same spec as X2's MT7922 run)
ENV_SPEC="${ENV_SPEC:-}"
if [[ -z "$ENV_SPEC" && " $TESTS " == *" roam "* ]]; then
    ENV_SPEC="ssid=fsc-open,ch=6,sec=open,bssid=02:f5:c0:00:00:01;ssid=fsc-wpa2,ch=36,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:00:02;ssid=fsc-wpa3,ch=149,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:03;ssid=fsc-6g,ch=6g:37,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:04,pwe=1;ssid=fsc-roam,ch=1,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:01:01,power=20;ssid=fsc-roam,ch=44,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:01:02,power=12"
fi
[[ -n "$ENV_SPEC" ]] && { printf '%s\n' "$ENV_SPEC" >"$W/env.txt"; ARGS="$ARGS --env-file $W/env.txt"; }
SLOT=14.3
[[ "$PLATFORM" != adl-* ]] && SLOT=08.0
DEVPROPS="model=$W/model.so,netdev=n0,mac=$MAC,log=$W/model.log,addr=$SLOT"
FW=()
[[ "$MACHINE" = q35 ]] && FW=(-bios "$OVMF_FD")
ICARGS=(); [[ -n "$ICOUNT" ]] && ICARGS=(-icount "$ICOUNT")
CMD=("$QEMU" -machine "$MACHINE" -accel tcg "${ICARGS[@]}" "${FW[@]}" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 panic=-1 rdinit=/init ${APPEND:-}"
     -netdev "user,id=n0"
     -device qemu-xhci,addr=14.0,multifunction=on
     -device "fsc-pci-model,id=wifi0,$DEVPROPS,args=$ARGS"
     -smp "$SMP" -m 1024 -vga none -display none -monitor "unix:$MON,server=on,wait=off" -serial stdio -no-reboot)
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
start=$(date +%s.%N)
# guest "[ctl] <cmd>" lines -> model control (HMP qom-set ctl), shared with X2's harness
: >"$LOG"
WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$ROOT/fakewifi/Mt7922/harness/mt7922_ctl.py" "$LOG" "$MON" wifi0 "$W/ctl.log" 2>>"$W/ctl.log" &
ctlpid=$!
"$ROOT/tools/build/b" vm --max "$TIMEOUT" --tag "fakewifi $PLATFORM $NAME" -- "${CMD[@]}" </dev/null >"$LOG" 2>"$W/qemu.stderr"
qrc=$?
kill $ctlpid 2>/dev/null; wait $ctlpid 2>/dev/null
end=$(date +%s.%N)
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')
echo "workdir=$W machine=$MACHINE smp=$SMP platform=$PLATFORM icount=${ICOUNT:-off} qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/iwl_verdict.py" "$W" --tests "$TESTS" --firmware "$FWN" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
rm -f "$W/initrd.cpio.gz" "$W/model.so" "$W/$FWN" "$MON"
[[ -z $PNVM ]] || rm -f "$W/$PNVM"
exit $rc
