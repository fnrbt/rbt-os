#!/usr/bin/env bash
# Linux oracle for the fakewifi MT7922 (14c3:0616) model: boot a busybox initrd
# guest with the host's mt7921e.ko (+ cfg80211/mac80211/mt76 stack, firmware,
# iw, wpa_supplicant) on the fsc-pci-model device, run the Wi-Fi acceptance
# sequence, then judge with mt7922_verdict.py (strict).
#
# Env:
#   NAME        run dir fakewifi/Mt7922/runs/<NAME> (default mt-<pid>)
#   MACHINE     pc (default) | q35
#   SMP         guest CPUs (default 2)
#   APPEND      extra kernel cmdline (pci=nomsi -> INTx)
#   ICOUNT      default shift=1,sleep=off; off = none
#   TESTS       space list (default "probe up reload"); also: scan connect wpa2 wpa3 roam ps rfkill
#   ENV_SPEC    air environment (APs) passed to the model as --env
#   MODEL_ARGS  extra model args
#   TIMEOUT     host safety timeout seconds (default 900)
# Never uses /tmp or a display.  Exit status = verdict (0 = PASS).
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../../.." && pwd)"
# the repo with fakegpu/qemu and the kernel cache (ROOT itself, unless run from an overlay)
REPO="${REPO:-$ROOT}"; [[ -d "$REPO/fakegpu/qemu" ]] || REPO=/home/dave/Dev/fsc
export TMPDIR="${TMPDIR_TRACKX2:-/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackX2/tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

KVER="${KVER:-7.0.0-48-generic}"
NAME="${NAME:-mt-$$}"
MACHINE="${MACHINE:-pc}"
SMP="${SMP:-2}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
TESTS="${TESTS:-probe up reload}"
TIMEOUT="${TIMEOUT:-900}"
MODEL_SO="${MODEL_SO:-$ROOT/fakewifi/NativeMt7922/out/libfakewifi_mt7922.so}"
QEMU="${QEMU_BIN:-$REPO/fakegpu/qemu/prefix/bin/qemu-system-x86_64}"
W="${WORKDIR:-$ROOT/fakewifi/Mt7922/runs/$NAME}"
[[ "$ROOT" = "$REPO" ]] || W="${WORKDIR:-$(dirname "$ROOT")/runs/$NAME}"
mkdir -p "$W" && find "$W" -mindepth 1 -maxdepth 1 ! -name 'pins.*' -exec rm -rf {} +
W="$(cd "$W" && pwd)"
LOG="$W/serial.log"
MAC="${MAC:-00:0a:f5:79:22:01}"
ENV_SPEC="${ENV_SPEC:-}"
# The default environment (Air DefaultSpec: open/wpa2/wpa3 + a 6 GHz AP on PSC channel 37),
# extended per test: roam needs two APs of one ESS (fsc-roam on ch 1 strong, ch 44 weaker);
# psc needs a 6 GHz AP on a non-PSC channel: ch 9 (5995 MHz), not ch 1, where the idle radio
# parks (mac80211's default chandef) and would hear its beacons outside any scan.
BASE_ENV="ssid=fsc-open,ch=6,sec=open,bssid=02:f5:c0:00:00:01;ssid=fsc-wpa2,ch=36,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:00:02;ssid=fsc-wpa3,ch=149,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:03;ssid=fsc-6g,ch=6g:37,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:04,pwe=1"
if [[ -z "$ENV_SPEC" ]]; then
    EXTRA=""
    [[ " $TESTS " == *" roam "* ]] && EXTRA="$EXTRA;ssid=fsc-roam,ch=1,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:01:01,power=20;ssid=fsc-roam,ch=44,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:01:02,power=12"
    [[ " $TESTS " == *" psc "* ]] && EXTRA="$EXTRA;ssid=fsc-6g-np,ch=6g:9,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:05,pwe=1"
    [[ -n "$EXTRA" ]] && ENV_SPEC="$BASE_ENV$EXTRA"
fi

KC="$REPO/fakegpu/runs/.kernel/vmlinuz-$KVER"
if [[ ! -r "$KC" ]]; then
    mkdir -p "$(dirname "$KC")"
    sudo -n cp "/boot/vmlinuz-$KVER" "$KC" && sudo -n chown "$(id -u):$(id -g)" "$KC" || {
        echo "cannot copy /boot/vmlinuz-$KVER" >&2; exit 3; }
fi
[[ -r "$MODEL_SO" ]] || { echo "model .so missing: $MODEL_SO" >&2; exit 3; }
cp "$MODEL_SO" "$W/model.so"

# ---- initrd: busybox + iw + wpa_supplicant (+libs) + the mt7921e module stack + firmware
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,run,var/run,etc,lib/firmware/mediatek}
cp /usr/bin/busybox "$I/bin/"
ln -s busybox "$I/bin/sh"
for t in /usr/sbin/iw /usr/sbin/wpa_supplicant /usr/sbin/wpa_cli; do
    cp "$t" "$I/bin/"
    for lib in $(ldd "$t" | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
        mkdir -p "$I$(dirname "$lib")"; [[ -e "$I$lib" ]] || cp -L "$lib" "$I$lib"
    done
done
MD="/lib/modules/$KVER/kernel"
# ccm/cmac are modules on this kernel: without them mac80211's key alloc
# (crypto_alloc_aead "ccm(aes)") fails with -ENOENT and every PTK install fails.
for m in crypto/ccm crypto/cmac; do
    f="$MD/$m.ko.zst"; [[ -r "$f" ]] && zstd -q -d -c "$f" >"$I/mods/$(basename "$m").ko"
done
for m in lib/crypto/libarc4 net/wireless/cfg80211 net/mac80211/mac80211 \
         drivers/net/wireless/mediatek/mt76/mt76 drivers/net/wireless/mediatek/mt76/mt76-connac-lib \
         drivers/net/wireless/mediatek/mt76/mt792x-lib drivers/net/wireless/mediatek/mt76/mt7921/mt7921-common \
         drivers/net/wireless/mediatek/mt76/mt7921/mt7921e; do
    f="$MD/$m.ko.zst"
    [[ -r "$f" ]] || { echo "missing module $f" >&2; exit 3; }
    zstd -q -d -c "$f" >"$I/mods/$(basename "$m").ko"
done
for f in WIFI_MT7922_patch_mcu_1_1_hdr.bin WIFI_RAM_CODE_MT7922_1.bin; do
    zstd -q -d -c "/lib/firmware/mediatek/$f.zst" >"$I/lib/firmware/mediatek/$f"
done
cp /lib/firmware/regulatory.db /lib/firmware/regulatory.db.p7s "$I/lib/firmware/" 2>/dev/null || true
cp "$H/mt7922_guest.sh" "$I/bin/mt7922_guest.sh"
cat >"$I/init" <<EOF
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp; mount -t tmpfs tmpfs /run
echo "[mt] start \$(uname -r)"
TESTS="$TESTS" sh /bin/mt7922_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
# let the console tty drain first: the kernel's "sysrq: Resetting" line otherwise lands inside the marker
sleep 1
echo b >/proc/sysrq-trigger
sleep 30
EOF
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz")
rm -rf "$I"

ARGS="--hw-lint ${MODEL_ARGS:-}"
[[ -n "$ENV_SPEC" ]] && { printf '%s\n' "$ENV_SPEC" >"$W/env.txt"; ARGS="$ARGS --env-file $W/env.txt"; }
DEVPROPS="model=$W/model.so,netdev=n0,mac=$MAC,log=$W/model.log,addr=03.0,id=wifi0"
FW=()
if [[ "$MACHINE" = q35 ]]; then
    FW=(-bios "${OVMF_FD:-/usr/share/ovmf/OVMF.fd}")
    DEVPROPS="${DEVPROPS/addr=03.0/addr=05.0}"
fi
ICARGS=(); [[ -n "$ICOUNT" ]] && ICARGS=(-icount "$ICOUNT")
CMD=("$QEMU" -machine "$MACHINE" -accel tcg "${ICARGS[@]}" "${FW[@]}" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 log_buf_len=8M panic=-1 rdinit=/init ${APPEND:-}"
     -netdev user,id=n0
     -device "fsc-pci-model,$DEVPROPS,args=$ARGS"
     -smp "$SMP" -m 1024 -vga none -display none -serial stdio -no-reboot
     -monitor "unix:$W/monitor.sock,server,nowait")
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
start=$(date +%s.%N)
if [[ -x "$REPO/tools/build/b" ]]; then "$REPO/tools/build/b" vm hold --pid "$BASHPID" --max "$TIMEOUT" --tag "fakewifi mt7922 $W" || true; fi
: >"$LOG"
python3 -I "$H/mt7922_ctl.py" "$LOG" "$W/monitor.sock" wifi0 "$W/ctl.log" "$W/model.log" 2>>"$W/ctl.log" &
ctlpid=$!
timeout "${TIMEOUT}s" "${CMD[@]}" </dev/null >"$LOG" 2>"$W/qemu.stderr"
qrc=$?
kill $ctlpid 2>/dev/null; wait $ctlpid 2>/dev/null
end=$(date +%s.%N)
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')
echo "workdir=$W machine=$MACHINE smp=$SMP icount=${ICOUNT:-off} append='${APPEND:-}' qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/mt7922_verdict.py" "$W" --tests "$TESTS" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
rm -f "$W/initrd.cpio.gz" "$W/model.so" "$W/monitor.sock"
exit $rc
