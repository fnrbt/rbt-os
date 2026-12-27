#!/usr/bin/env bash
# Linux oracle for the fakewifi models on an unmodified distro kernel: Intel
# AC 8260/8265, AX200/210/211 under iwlwifi + iwlmvm, and MediaTek MT7922 under
# mt7921e.  Runs on vst only (QEMU must not run on the dev host).
#
# Boots a busybox initrd with the distro's own signed modules, linux-firmware,
# iw and wpa_supplicant on QEMU's fsc-pci-model device.  oracle_guest.sh checks
# identity, MAC, interrupts and kernel taint around the shared acceptance steps
# (harness/iwl_guest.sh, Mt7922/harness/mt7922_guest.sh), then moves checksummed
# data in both directions; oracle_verdict.py judges the result.
#
# Env:
#   CHIP        iwl (default) | mt7922
#   PLATFORM    iwl only: adl-p (default) | adl-s | ax210 | ax200 | 8260 | 8265
#   NAME        run dir models/wifi/runs/<NAME> (default oracle-<platform>-<pid>)
#   MACHINE     pc (default) | q35 (OVMF)
#   SMP         guest CPUs (default 2)
#   IRQ         default (what the driver picks on this device) | intx (pci=nomsi)
#   TESTS       acceptance steps passed to the shared guest script
#   ICOUNT      default shift=1,sleep=off; off = none (needed by iwl's "power")
#   MODEL_SO    model library (default: this tree's published one)
#   MODEL_ARGS  extra model args
#   APPEND      extra kernel cmdline
#   KVER        guest kernel version (default 7.0.0-38-generic)
#   TIMEOUT     QEMU budget in seconds, not counting the lock wait (default 900)
#   QEMU_BIN    QEMU binary (default <root>/fakegpu/qemu/prefix/bin/...)
#   QEMU_LOCK   host-wide QEMU lock (default /tmp/vst-qemu.lock)
#
# Exit status = verdict (0 = PASS, 1 = FAIL, 2 = usage, 3 = missing prerequisite).
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../.." && pwd)"
die() { echo "run_oracle: $*" >&2; exit 3; }
usage() { echo "run_oracle: $*" >&2; exit 2; }
export TMPDIR="${TMPDIR:-$H/runs/.tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

export KVER="${KVER:-7.0.0-38-generic}"
source "$ROOT/scripts/hostfiles.sh"
source "$ROOT/scripts/timescale.sh"
source "$H/harness/iwl_platform.sh"

CHIP="${CHIP:-iwl}"
MACHINE="${MACHINE:-pc}"
SMP="${SMP:-2}"
IRQ="${IRQ:-default}"
APPEND="${APPEND:-}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
TIMEOUT="${TIMEOUT:-900}"
ts_scale TIMEOUT

BASE_ENV="ssid=fsc-open,ch=6,sec=open,bssid=02:f5:c0:00:00:01;ssid=fsc-wpa2,ch=36,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:00:02;ssid=fsc-wpa3,ch=149,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:03;ssid=fsc-6g,ch=6g:37,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:04,pwe=1"
ROAM_ENV="ssid=fsc-roam,ch=1,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:01:01,power=20;ssid=fsc-roam,ch=44,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:01:02,power=12"
FWFILES=(); SCAN_EXPECT=""; FWN=""
case "$CHIP" in
    iwl)
        PLATFORM="${PLATFORM:-adl-p}"
        iwl_platform "$PLATFORM" || exit 2
        SO=Native/out/libfakewifi_iwl.so; DRIVER=iwlwifi; MAC=00:93:37:a2:11:01
        STEPS=harness/iwl_guest.sh; SLOT=08.0; WANT_IRQ=msix
        FWN=$WF_UCODE; FWFILES=("$WF_UCODE"); [[ -n $WF_PNVM ]] && FWFILES+=("$WF_PNVM")
        SCAN_EXPECT="fsc-open fsc-wpa2 fsc-wpa3"
        STD="probe up scan open wpa2 wpa3 roam reconnect disassoc unprot ps rfkill auth-recovery reload"
        case "$PLATFORM" in
            adl-p) PCI_ID=8086:51f0; SLOT=14.3 ;;
            adl-s) PCI_ID=8086:7af0; SLOT=14.3 ;;
            ax210) PCI_ID=8086:2725 ;;
            ax200) PCI_ID=8086:2723 ;;
            7265d) PCI_ID=8086:095a; WANT_IRQ=msi ;;
            8260)  PCI_ID=8086:24f3; WANT_IRQ=msi ;;
            8265)  PCI_ID=8086:24fd; WANT_IRQ=msi ;;
        esac
        [[ "$PLATFORM" = 7265d || "$PLATFORM" = 826? ]] || STD="${STD/wpa3 /wpa3 he }"
        [[ -n $WF_PNVM ]] && { STD="${STD/he /he h2e }"; SCAN_EXPECT+=" fsc-6g"; }
        TESTS="${TESTS:-$STD}"
        ARGS="--platform $PLATFORM"
        MODS="lib/crypto/libarc4 net/wireless/cfg80211 net/mac80211/mac80211 crypto/ccm crypto/cmac
              drivers/net/wireless/intel/iwlwifi/iwlwifi drivers/net/wireless/intel/iwlwifi/mvm/iwlmvm" ;;
    mt7922)
        PLATFORM=mt7922
        SO=NativeMt7922/out/libfakewifi_mt7922.so; DRIVER=mt7921e; MAC=00:0a:f5:79:22:01
        STEPS=Mt7922/harness/mt7922_guest.sh; SLOT=03.0; WANT_IRQ=msi; PCI_ID=14c3:0616
        FWFILES=(mediatek/WIFI_MT7922_patch_mcu_1_1_hdr.bin mediatek/WIFI_RAM_CODE_MT7922_1.bin)
        TESTS="${TESTS:-probe up scan scan6g psc connect wpa2 wpa3 auth-recovery roam ps rfkill wowlan apdeauth apdisassoc reload}"
        ARGS="--hw-lint"
        T=drivers/net/wireless/mediatek/mt76
        MODS="lib/crypto/libarc4 net/wireless/cfg80211 net/mac80211/mac80211 crypto/ccm crypto/cmac
              $T/mt76 $T/mt76-connac-lib $T/mt792x-lib $T/mt7921/mt7921-common $T/mt7921/mt7921e" ;;
    *) usage "CHIP=iwl|mt7922" ;;
esac
has() { [[ " $TESTS " == *" $1 "* ]]; }
case "$IRQ" in
    default) ;;
    intx) WANT_IRQ=intx; APPEND="$APPEND pci=nomsi" ;;
    *) usage "IRQ=default|intx" ;;
esac
case "$MACHINE" in
    pc) FW=() ;;
    q35) FW=(-bios "$OVMF_FD"); [[ $CHIP = mt7922 ]] && SLOT=05.0 ;;
    *) usage "MACHINE=pc|q35" ;;
esac
NAME="${NAME:-oracle-$PLATFORM-$$}"
[[ "$NAME" =~ ^[A-Za-z0-9_-][A-Za-z0-9._-]*$ ]] || usage "bad NAME=$NAME"

[[ "$(uname -n)" = vst ]] || die "refusing to start QEMU on $(uname -n): run on vst"
QEMU="${QEMU_BIN:-$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64}"
[[ -x "$QEMU" ]] || QEMU="$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64"
KC="${VMLINUZ:-/boot/vmlinuz-$KVER}"
MODEL_SO="${MODEL_SO:-$H/$SO}"
[[ -x "$QEMU" ]] || die "missing QEMU: $QEMU"
[[ -r "$KC" ]] || die "missing guest kernel: $KC"
[[ -r "$MODEL_SO" ]] || die "missing model: $MODEL_SO (dotnet publish -c Release -r linux-x64 -o out)"

W="$H/runs/$NAME"
mkdir -p "$W" && find "${W:?}" -mindepth 1 -maxdepth 1 -exec rm -rf {} +
LOG="$W/serial.log"
MON="$(sock_dir "$W")/monitor.sock"
cp "$MODEL_SO" "$W/model.so" || exit 3
sha256sum "$MODEL_SO" "$KC" >"$W/inputs.sha256"

# ---- initrd: busybox, iw, wpa_supplicant, the distro's modules and firmware
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,run,var/run,etc,lib/firmware/mediatek}
cp "${BUSYBOX:-/usr/bin/busybox}" "$I/bin/busybox" && ln -s busybox "$I/bin/sh" || exit 3
for b in /usr/sbin/iw /usr/sbin/wpa_supplicant /usr/sbin/wpa_cli; do
    cp "$b" "$I/bin/" || exit 3
    for lib in $(ldd "$b" | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
        mkdir -p "$I$(dirname "$lib")"; [[ -e "$I$lib" ]] || cp -L "$lib" "$I$lib" || exit 3
    done
done
for m in $MODS; do
    zstd -q -d -c "$MOD_DIR/kernel/$m.ko.zst" >"$I/mods/$(basename "$m").ko" || die "missing module $m for $KVER"
done
for f in "${FWFILES[@]}"; do
    src="$FW_DIR/$f.zst"; [[ -r "$src" ]] || src="$FW_DIR/intel/iwlwifi/$f.zst"
    zstd -q -d -c "$src" >"$I/lib/firmware/$f" || die "missing firmware $f"
done
cp -L "$FW_DIR/regulatory.db" "$FW_DIR/regulatory.db.p7s" "$I/lib/firmware/" || die "missing regulatory.db"
(cd "$I" && sha256sum mods/*.ko "${FWFILES[@]/#/lib/firmware/}") >>"$W/inputs.sha256"
if [[ $CHIP = iwl ]]; then   # the model checks the driver's upload against the same image
    for f in "${FWFILES[@]}"; do cp "$I/lib/firmware/$f" "$W/$f" || exit 3; done
    ARGS+=" --fw $W/$WF_UCODE"
    [[ -n $WF_PNVM ]] && ARGS+=" --pnvm $W/$WF_PNVM"
fi
SPEC="$BASE_ENV"
has roam && SPEC+=";$ROAM_ENV"
has psc && SPEC+=";ssid=fsc-6g-np,ch=6g:9,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:05,pwe=1"
printf '%s\n' "$SPEC" >"$W/env.txt"
ARGS+=" --env-file $W/env.txt ${MODEL_ARGS:-}"

# TCP peer: QEMU user-net maps the guest's 10.0.2.2 to 127.0.0.1
PIDS=()
cleanup() {
    kill "${PIDS[@]}" 2>/dev/null
    rm -f "${W:?}/initrd.cpio.gz" "${W:?}/model.so" "${MON:?}"
    if [[ $CHIP = iwl ]]; then rm -f "${FWFILES[@]/#/${W:?}/}"; fi
}
trap cleanup EXIT
PORT=$(python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])')
python3 -I "$H/harness/wifi_peer.py" "$PORT" "$W/peer.log" 2>"$W/peer.stderr" &
PIDS+=($!)

cp "$H/oracle_guest.sh" "$H/harness/auth_recovery.sh" "$I/bin/" && cp "$H/$STEPS" "$I/bin/steps.sh" || exit 3
cat >"$I/bin/udhcpc.script" <<'EOS'
#!/bin/sh
case "$1" in
  bound|renew)
    ip addr flush dev "$interface"
    ip addr add "$ip/${mask:-24}" dev "$interface"
    for r in $router; do ip route add default via "$r" dev "$interface"; break; done ;;
  deconfig) ip addr flush dev "$interface" ;;
esac
exit 0
EOS
cat >"$I/init" <<EOF
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp; mount -t tmpfs tmpfs /run; mount -t tmpfs tmpfs /var/run
mount -t debugfs debugfs /sys/kernel/debug 2>/dev/null
export DRIVER=$DRIVER PCI_ID=$PCI_ID TESTS="$TESTS" PORT=$PORT SCAN_EXPECT="$SCAN_EXPECT" MODPARAMS=
sh /bin/oracle_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
sleep 1
echo b >/proc/sysrq-trigger
sleep 30
EOF
chmod +x "$I/init" "$I/bin/udhcpc.script"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz") || die "initrd"
rm -rf "${W:?}/initrd"

# A CNVi function sits at 00:14.3 behind the PCH's multifunction xHCI at 00:14.0.
XHCI=(); [[ $SLOT = 14.3 ]] && XHCI=(-device qemu-xhci,addr=14.0,multifunction=on)
ICARGS=(); [[ -n "$ICOUNT" ]] && ICARGS=(-icount "$ICOUNT")
CMD=("$QEMU" -machine "$MACHINE" -accel tcg "${ICARGS[@]}" "${FW[@]}" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 log_buf_len=8M panic=-1 rdinit=/init $APPEND"
     -netdev user,id=n0 "${XHCI[@]}"
     -device "fsc-pci-model,id=wifi0,model=$W/model.so,netdev=n0,mac=$MAC,log=$W/model.log,addr=$SLOT,args=$ARGS"
     -smp "$SMP" -m 1024 -vga none -display none -serial stdio -no-reboot
     -monitor "unix:$MON,server=on,wait=off")
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"

# guest "[ctl] <cmd>" lines -> model control (AP faults, RF kill, wake frames)
: >"$LOG"
WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$H/Mt7922/harness/mt7922_ctl.py" "$LOG" "$MON" wifi0 "$W/ctl.log" "$W/model.log" \
    2>"$W/ctl.stderr" &
PIDS+=($!)
# The time budget starts once the lock is held.
flock "${QEMU_LOCK:-/tmp/vst-qemu.lock}" bash -c 'date +%s.%N >"$0"; exec timeout "$@"' "$W/started" "${TIMEOUT}s" "${CMD[@]}" \
    </dev/null >"$LOG" 2>"$W/qemu.stderr"
qrc=$?
elapsed=$(awk -v a="$(cat "$W/started")" -v b="$(date +%s.%N)" 'BEGIN{printf "%.1f", b-a}')
echo "workdir=$W chip=$CHIP platform=$PLATFORM machine=$MACHINE smp=$SMP irq=$IRQ kver=$KVER icount=${ICOUNT:-off} qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/oracle_verdict.py" "$W" --chip "$CHIP" --kver "$KVER" --mac "$MAC" --pci "$PCI_ID" --irq "$WANT_IRQ" \
    --tests "$TESTS" --firmware "$FWN" --qemu-rc "$qrc" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc qemu_rc=$qrc elapsed=$elapsed" >"$W/result.txt"
exit "$rc"
