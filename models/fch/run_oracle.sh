#!/usr/bin/env bash
# Linux oracle for the AMD FCH model (models/fch): boots an unmodified Ubuntu
# kernel with its stock drivers against the model in fsc-platform-model:
#   AMDI0030  pinctrl-amd (GPIO bank)          AMDI0010  i2c-designware-platform
#   PNP0C50   i2c-hid-acpi + hid-multitouch    AMDI0005/6  amd_pmc (q35 only)
# Runs on vst only; do NOT start QEMU on other hosts.
#
# The device description (SSDT, QEMU arguments, modules, base checks) comes
# from multi/amdfch/{host,guest}.sh and harness/verdict_fch.py.
# oracle_guest.sh adds GPIO pad, module reload and device suspend checks, and
# runs them before the base script, so the input checks judge the device after.
#
# Env:
#   PROFILE     picasso (default) | cezanne
#   MACHINE     q35 (default, OVMF, with the PMC) | pc (SeaBIOS, no PMC)
#   I2C_COUNT   controllers to describe (default: the profile's; cezanne on q35
#               needs 2, there are only 3 free GSIs)
#   TESTS       space list (default "gpio reload suspend base")
#   MODEL_SO    default Native/out/libfakefch_model.so
#   KVER        guest kernel (default 7.0.0-38-generic)
#   ICOUNT      default shift=1,sleep=off; off = none
#   APPEND      extra kernel command line
#   TIMEOUT     QEMU limit in s once it holds the lock (default 300)
#   NAME, WORKDIR   run dir (default runs/oracle-PROFILE-MACHINE)
#   VST_LOCK    lock file (default /tmp/vst-qemu.lock)
#   DRY_RUN     1 = print the QEMU command and exit
# Exit status = verdict (0 = PASS), 3 = setup error.
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export ROOT="$(cd "$H/../.." && pwd)"
die() { echo "run_oracle: $*" >&2; exit 3; }

export KVER="${KVER:-7.0.0-38-generic}"
source "$ROOT/scripts/hostfiles.sh"
PROFILE="${PROFILE:-picasso}"
export MACHINE="${MACHINE:-q35}"
TESTS="${TESTS:-gpio reload suspend base}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
TIMEOUT="${TIMEOUT:-300}"
NAME="${NAME:-oracle-$PROFILE-$MACHINE}"
case "$MACHINE" in q35|pc) ;; *) die "MACHINE=q35|pc" ;; esac
case "$PROFILE" in picasso|cezanne) ;; *) die "PROFILE=picasso|cezanne" ;; esac
[[ "$PROFILE$MACHINE" = cezanneq35 ]] && I2C_COUNT="${I2C_COUNT:-2}"
export FAKEFCH_SO="${MODEL_SO:-$H/Native/out/libfakefch_model.so}"
QEMU="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
[[ -x "$QEMU" ]] || QEMU="$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64"
KC="${VMLINUZ:-/boot/vmlinuz-$KVER}"
[[ -x "$QEMU" ]] || die "missing QEMU: $QEMU"
[[ -r "$KC" ]] || die "missing guest kernel: $KC"

W="${WORKDIR:-$H/runs/$NAME}"
mkdir -p "$W" && cd "$W" || die "no run dir"
W="$PWD"
# only this script's own outputs, by relative path
rm -rf ./initrd ./hook
rm -f ./serial.log ./dmesg.raw ./dmesg.txt ./qemu-stderr.log ./verdict.json ./verdict.txt ./result.txt ./cmdline.txt ./initrd.cpio.gz
export TMPDIR="$W"

# ---- the device hook
DEV_ARG="$PROFILE,separate${I2C_COUNT:+,i2c=$I2C_COUNT}"
export DEV=amdfch DEV_ARG DEV_HOOK_DIR="$H/multi/amdfch" MODE=linux ICOUNT
export DEV_DIR="$W/hook" SERIAL_LOG="$W/serial.log" QEMU_STDERR="$W/qemu-stderr.log"
export DMESG="$W/dmesg.txt" DEV_GUEST_LOG="$W/serial.log"
mkdir -p "$DEV_DIR"
set +u
source "$DEV_HOOK_DIR/host.sh"
dev_check_available || die "device not available"
dev_prepare >"$DEV_DIR/prepare.log" 2>&1 || { cat "$DEV_DIR/prepare.log" >&2; die "dev_prepare failed"; }
mapfile -t DEVARGS < <(dev_qemu_args)

# ---- initrd: busybox, stock modules in dependency order, guest scripts
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods}
cp "${BUSYBOX:-/usr/bin/busybox}" "$I/bin/busybox" && ln -s busybox "$I/bin/sh"
while read -r src dst; do
    [[ -n "$src" ]] && { mkdir -p "$I/$(dirname "$dst")"; cp -L "$src" "$I/$dst" || die "copy $src"; }
done < <(dev_files)
declare -A margs=() seen=()
while read -r m a; do [[ -n "$m" ]] && margs[${m//-/_}]=$a; done < <(dev_kmod_args)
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
mount -t tmpfs tmpfs /tmp; mount -t debugfs debugfs /sys/kernel/debug
echo "[oracle] start \$(uname -r)"
export DEV_ARG=$DEV_ARG TESTS="$TESTS"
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

CMD=("$QEMU" -machine "$MACHINE" -accel tcg)
[[ -n "$ICOUNT" ]] && CMD+=(-icount "$ICOUNT")
[[ "$MACHINE" = q35 ]] && CMD+=(-bios "$OVMF_FD")
CMD+=(-smp 1 -m 1024 -kernel "$KC" -initrd "$W/initrd.cpio.gz"
      -append "console=ttyS0 loglevel=7 log_buf_len=8M panic=-1 no_console_suspend rdinit=/init ${APPEND:-}"
      "${DEVARGS[@]}" -vga none -net none -display none -monitor none -serial stdio -no-reboot)
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
[[ "${DRY_RUN:-0}" = 1 ]] && { cat "$W/cmdline.txt"; exit 0; }

# the clock starts once the lock is held
flock "${VST_LOCK:-/tmp/vst-qemu.lock}" bash -c 'date +%s.%N >"$1/start"; t=$2; shift 2; exec timeout "$t" "$@"' _ "$W" "$TIMEOUT" "${CMD[@]}" \
    </dev/null >"$W/serial.raw" 2>"$W/qemu-stderr.log"
qrc=$?
elapsed=$(awk -v a="$(cat "$W/start")" -v b="$(date +%s.%N)" 'BEGIN{printf "%.1f", b-a}')
tr -d '\r' <"$W/serial.raw" >"$W/serial.log"
rm -f ./serial.raw ./start ./initrd.cpio.gz
sed -n '/^\[probe\] dmesg-begin/,/^\[probe\] dmesg-end/{/^\[probe\]/d;p}' "$W/serial.log" >"$W/dmesg.raw"
sed 's/^<[0-9]*>//' "$W/dmesg.raw" >"$W/dmesg.txt"

echo "workdir=$W profile=$PROFILE machine=$MACHINE kver=$KVER icount=${ICOUNT:-off} qemu_rc=$qrc elapsed=${elapsed}s"
base_rc=skip
if [[ " $TESTS " = *" base "* ]]; then dev_linux_check >"$DEV_DIR/check.log" 2>&1; base_rc=$?; fi
python3 -I "$H/oracle_verdict.py" "$W" --kver "$KVER" --tests "$TESTS" --qemu-rc "$qrc" \
    --base-rc "$base_rc" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
exit "$rc"
