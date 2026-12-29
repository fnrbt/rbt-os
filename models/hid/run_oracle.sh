#!/usr/bin/env bash
# Linux oracle for the fakehid models (models/hid): boots an unmodified Ubuntu
# kernel with its stock modules against one model and judges what the real
# drivers did.  Runs on vst only; do NOT start QEMU on other hosts.
#
#   DEVICE=touchpad  LPSS I2C (see HID_FAMILY) + I2C-HID Precision Touchpad:
#                    intel-lpss-pci, idma64, i2c-designware, i2c-hid-acpi,
#                    hid-multitouch  (Native/out/libfakehid_model.so)
#   DEVICE=elan      same controller + ELAN touchpad: elan_i2c (same .so)
#   DEVICE=ec        ACPI embedded controller: ec.c, battery, ac, button,
#                    video, intel-hid (NativeEc/out/libfakeec_model.so)
#
# The device description (SSDT, QEMU arguments, modules, base checks) comes
# from multi/$DEVICE/host.sh and guest.sh.  oracle_guest.sh first unloads and
# reloads the driver stack and suspends/resumes the devices, and only then runs
# the base guest script, so the input checks judge the device after both.
#
# Env:
#   DEVICE      touchpad (default) | elan | ec
#   IRQ_MODE    apic (default) | gpio   touchpad/elan interrupt wiring
#   HID_FAMILY  adl (default) | spt | cnp   touchpad PCH: LPSS ID, GPIO, timing
#   MACHINE     q35 (default, OVMF) | pc (SeaBIOS)
#   TESTS       space list (default "reload suspend base", for touchpad also
#               "teardown" = final rmmod of the stack; elan: "reload base",
#               because its gesture script starts at the first resume and
#               multi/elan/guest.sh does that suspend itself)
#   MODEL_ARGS  extra model flags, e.g. "--rdesc $PWD/harness/gestures/hybrid.rdesc"
#   MODEL_SO    model library (default: this tree's Native*/out)
#   KVER        guest kernel (default 7.0.0-38-generic)
#   ICOUNT      default shift=1,sleep=off; off = none
#   ACCEL       tcg (default) | kvm; kvm disables icount
#   APPEND      extra kernel command line
#   TIMEOUT     QEMU limit in s once it holds the lock (default 300)
#   NAME, WORKDIR   run dir (default runs/oracle-DEVICE-MACHINE-IRQ)
#   VST_LOCK    lock file (default /tmp/vst-qemu.lock); VST_LOCK_HELD=1 when
#               the caller already holds it
#   DRY_RUN     1 = print the QEMU command and exit
# Exit status = verdict (0 = PASS), 3 = setup error.
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../.." && pwd)"
die() { echo "run_oracle: $*" >&2; exit 3; }

export KVER="${KVER:-7.0.0-38-generic}"
source "$ROOT/scripts/hostfiles.sh"
DEVICE="${DEVICE:-touchpad}"
IRQ_MODE="${IRQ_MODE:-apic}"
export MACHINE="${MACHINE:-q35}"
case "$DEVICE" in
    touchpad) TESTS="${TESTS:-reload suspend base teardown}"
        [[ "${HID_FAMILY:-adl}" = adl ]] || NAME="${NAME:-oracle-$DEVICE-$HID_FAMILY-$MACHINE-$IRQ_MODE}" ;;
    elan) TESTS="${TESTS:-reload base}" ;;
    *) TESTS="${TESTS:-reload suspend base}" ;;
esac
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
ACCEL="${ACCEL:-tcg}"
case "$ACCEL" in tcg) ;; kvm) ICOUNT="" ;; *) die "ACCEL=tcg|kvm" ;; esac
TIMEOUT="${TIMEOUT:-300}"
case "$MACHINE" in q35|pc) ;; *) die "MACHINE=q35|pc" ;; esac
case "$DEVICE" in
    touchpad|elan) NAME="${NAME:-oracle-$DEVICE-$MACHINE-$IRQ_MODE}"; DEV_ARG="$IRQ_MODE"
        export FAKEHID_SO="${MODEL_SO:-$H/Native/out/libfakehid_model.so}" ;;
    ec) NAME="${NAME:-oracle-ec-$MACHINE}"; DEV_ARG=""
        export FAKEEC_SO="${MODEL_SO:-$H/NativeEc/out/libfakeec_model.so}" ;;
    *) die "DEVICE=touchpad|elan|ec" ;;
esac
QEMU="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
[[ -x "$QEMU" ]] || QEMU="$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64"
KC="${VMLINUZ:-/boot/vmlinuz-$KVER}"
[[ -x "$QEMU" ]] || die "missing QEMU: $QEMU"
[[ -r "$KC" ]] || die "missing guest kernel: $KC"

W="${WORKDIR:-$H/runs/$NAME}"
mkdir -p "$W" && cd "$W" || die "no run dir"
W="$PWD"
# Only this script's own outputs (WORKDIR may be the caller's directory), by
# relative path, after the cd above succeeded.
rm -rf ./initrd ./hook
rm -f ./serial.log ./dmesg.raw ./dmesg.txt ./qemu-stderr.log ./verdict.json ./verdict.txt ./result.txt ./cmdline.txt ./initrd.cpio.gz
export TMPDIR="$W"

# ---- the device hook
export DEV="$DEVICE" DEV_ARG DEV_HOOK_DIR="$H/multi/$DEVICE" MODE=linux
export DEV_DIR="$W/hook" SERIAL_LOG="$W/serial.log" QEMU_STDERR="$W/qemu-stderr.log"
export DMESG="$W/dmesg.txt" DEV_GUEST_LOG="$W/serial.log"
mkdir -p "$DEV_DIR"
set +u
source "$DEV_HOOK_DIR/host.sh"
export DEV_ADDR="$DEV_SLOT" DEV_PCI="0000:00:$DEV_SLOT"
dev_check_available || die "device not available"
dev_prepare >"$DEV_DIR/prepare.log" 2>&1 || { cat "$DEV_DIR/prepare.log" >&2; die "dev_prepare failed"; }
mapfile -t DEVARGS < <(dev_qemu_args)
[[ -n "${MODEL_ARGS:-}" ]] && DEVARGS=("${DEVARGS[@]/\"args\": \"/\"args\": \"$MODEL_ARGS }")

# ---- initrd: busybox, stock modules in dependency order, guest scripts
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods}
cp "${BUSYBOX:-/usr/bin/busybox}" "$I/bin/busybox" && ln -s busybox "$I/bin/sh"
while read -r src dst; do
    [[ -n "$src" ]] && { mkdir -p "$I/$(dirname "$dst")"; cp -L "$src" "$I/$dst" || die "copy $src"; }
done < <(dev_files)
declare -A margs=() seen=()
if declare -F dev_kmod_args >/dev/null; then
    while read -r m a; do [[ -n "$m" ]] && margs[${m//-/_}]=$a; done < <(dev_kmod_args)
fi
: >"$I/mods/order"
MODP=(modprobe); [[ -n "${MODROOT:-}" ]] && MODP+=(-d "$MODROOT")
for mod in evdev $(dev_kmods); do
    deps=$("${MODP[@]}" --show-depends -S "$KVER" "$mod") || die "module $mod not found for $KVER"
    while read -r kind path _; do
        [[ "$kind" = insmod ]] || continue
        base=$(basename "$path"); base=${base%.zst}
        [[ -n "${seen[$base]:-}" ]] && continue
        seen[$base]=1
        case "$path" in *.zst) zstd -dqc "$path" >"$I/mods/$base" ;; *) cp "$path" "$I/mods/$base" ;; esac || die "unpack $path"
        key=${base%.ko}
        echo "$base ${margs[${key//-/_}]:-}" >>"$I/mods/order"
    done <<<"$deps"
done
cp "$DEV_HOOK_DIR/guest.sh" "$I/bin/base_guest.sh"
cp "$H/oracle_guest.sh" "$I/bin/oracle_guest.sh"
cat >"$I/init" <<EOI
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp
echo "[oracle] start \$(uname -r)"
export DEV=$DEVICE DEV_ARG=$DEV_ARG DEV_PCI=$DEV_PCI TESTS="$TESTS"
sh /bin/oracle_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
sleep 1
echo b >/proc/sysrq-trigger
sleep 30
EOI
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz") || die "initrd"
rm -rf ./initrd

CMD=("$QEMU" -machine "$MACHINE" -accel "$ACCEL")
[[ -n "$ICOUNT" ]] && CMD+=(-icount "$ICOUNT")
[[ "$MACHINE" = q35 ]] && CMD+=(-bios "$OVMF_FD")
CMD+=(-smp 1 -m 1024 -kernel "$KC" -initrd "$W/initrd.cpio.gz"
      -append "console=ttyS0 loglevel=7 log_buf_len=8M panic=-1 no_console_suspend rdinit=/init ${APPEND:-}"
      "${DEVARGS[@]}" -vga none -net none -display none -monitor none -serial stdio -no-reboot)
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
[[ "${DRY_RUN:-0}" = 1 ]] && { cat "$W/cmdline.txt"; exit 0; }

LOCK=(flock "${VST_LOCK:-/tmp/vst-qemu.lock}")
[[ "${VST_LOCK_HELD:-0}" = 1 ]] && LOCK=()
# the clock starts once the lock is held
"${LOCK[@]}" bash -c 'date +%s.%N >"$1/start"; t=$2; shift 2; exec timeout "$t" "$@"' _ "$W" "$TIMEOUT" "${CMD[@]}" \
    </dev/null >"$W/serial.raw" 2>"$W/qemu-stderr.log"
qrc=$?
elapsed=$(awk -v a="$(cat "$W/start")" -v b="$(date +%s.%N)" 'BEGIN{printf "%.1f", b-a}')
tr -d '\r' <"$W/serial.raw" >"$W/serial.log"
rm -f ./serial.raw ./start ./initrd.cpio.gz
sed -n '/^\[probe\] dmesg-begin/,/^\[probe\] dmesg-end/{/^\[probe\]/d;p}' "$W/serial.log" >"$W/dmesg.raw"
sed 's/^<[0-9]*>//' "$W/dmesg.raw" >"$W/dmesg.txt"

echo "workdir=$W device=$DEVICE machine=$MACHINE irq=$IRQ_MODE kver=$KVER accel=$ACCEL icount=${ICOUNT:-off} qemu_rc=$qrc elapsed=${elapsed}s"
# base verdict: the hook's own strict judge (verdict.py / elan_verdict.py / ec_verdict.py)
base_rc=skip
if [[ " $TESTS " = *" base "* ]]; then dev_linux_check >"$DEV_DIR/check.log" 2>&1; base_rc=$?; fi
python3 -I "$H/oracle_verdict.py" "$W" --kver "$KVER" --tests "$TESTS" --qemu-rc "$qrc" \
    --base-rc "$base_rc" --device "$DEVICE" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
exit "$rc"
