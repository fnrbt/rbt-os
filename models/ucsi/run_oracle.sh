#!/usr/bin/env bash
# Linux oracle for the UCSI PPM model (models/ucsi): boots an unmodified
# Ubuntu kernel with its stock modules (typec, typec_ucsi, ucsi_acpi,
# typec_displayport) against the model in fsc-platform-model, described by
# the SSDT of harness/gen_ssdt_ucsi.py (PNP0CA0, _DSM mailbox, GPE + Notify).
# Runs on vst only; do NOT start QEMU on other hosts.
#
# Env:
#   UCSI_VERSION  0x0200 (default) | 0x0120
#   MACHINE     q35 (default, OVMF) | pc (SeaBIOS)
#   TESTS       space list of plug roles partner-reset dp reset faults replug
#               unplug reload suspend; run in this order.  Default: all but the
#               opt-in partner-reset.  "plug" is needed by the later ones.
#   ACCEL       tcg (default) | kvm (needs /dev/kvm; ICOUNT is ignored)
#   MODEL_SO    default Native/out/libfakeucsi.so
#   KVER        guest kernel (default 7.0.0-38-generic)
#   ICOUNT      default shift=1,sleep=off; off = none
#   APPEND      extra kernel command line
#   TIMEOUT     QEMU limit in s once it holds the lock (default 300)
#   NAME, WORKDIR   run dir (default runs/oracle-VERSION-MACHINE, plus -kvm)
#   VST_LOCK    lock file (default /tmp/vst-qemu.lock)
#   DRY_RUN     1 = print the QEMU command and exit
# Exit status = verdict (0 = PASS), 3 = setup error.
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../.." && pwd)"
die() { echo "run_oracle: $*" >&2; exit 3; }

export KVER="${KVER:-7.0.0-38-generic}"
source "$ROOT/scripts/hostfiles.sh"
UCSI_VERSION="${UCSI_VERSION:-0x0200}"
MACHINE="${MACHINE:-q35}"
TESTS="${TESTS:-plug roles dp reset faults replug unplug reload suspend}"
read -r -d '' -a tokens <<<"$TESTS"
[[ ${#tokens[@]} -gt 0 ]] || die "TESTS is empty"
for t in "${tokens[@]}"; do
    case "$t" in
        plug|roles|partner-reset|dp|reset|faults|replug|unplug|reload|suspend) ;;
        *) die "unknown test in TESTS: $t" ;;
    esac
done
TESTS="${tokens[*]}"
[[ " $TESTS " != *" partner-reset "* || " $TESTS " = *" plug "* ]] || die "partner-reset needs plug"
ACCEL="${ACCEL:-tcg}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
SUFFIX=""
case "$ACCEL" in
    tcg) ;;
    kvm) # icount is TCG only
        ICOUNT=""; SUFFIX="-kvm"
        [[ "${DRY_RUN:-0}" = 1 || ( -r /dev/kvm && -w /dev/kvm ) ]] || die "ACCEL=kvm: no access to /dev/kvm" ;;
    *) die "ACCEL=tcg|kvm" ;;
esac
TIMEOUT="${TIMEOUT:-300}"
NAME="${NAME:-oracle-$UCSI_VERSION-$MACHINE$SUFFIX}"
MODEL_SO="${MODEL_SO:-$H/Native/out/libfakeucsi.so}"
case "$UCSI_VERSION" in 0x0120|0x0200) ;; *) die "UCSI_VERSION=0x0120|0x0200" ;; esac
# a free GPE0 bit: ICH9 has 64, PIIX4 16; QEMU uses 1-6
case "$MACHINE" in q35) GPE=24 ;; pc) GPE=10 ;; *) die "MACHINE=q35|pc" ;; esac
QEMU="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
[[ -x "$QEMU" ]] || QEMU="$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64"
KC="${VMLINUZ:-/boot/vmlinuz-$KVER}"
[[ -x "$QEMU" ]] || die "missing QEMU: $QEMU"
[[ -r "$KC" ]] || die "missing guest kernel: $KC"
[[ -r "$MODEL_SO" ]] || die "missing model: $MODEL_SO (dotnet publish models/ucsi/Native/FakeUcsi.Native.fsproj -c Release -r linux-x64 -o models/ucsi/Native/out)"
MODEL_SO="$(realpath "$MODEL_SO")"

# The OPM mailbox: the last MiB of the guest's 1 GiB, reserved in E820.
MAILBOX=0x3ff00000
PPM=0xfed50000
PORT=0x0ef4

W="${WORKDIR:-$H/runs/$NAME}"
mkdir -p "$W" && cd "$W" || die "no run dir"
W="$PWD"
# only this script's own outputs, by relative path
rm -rf ./initrd
rm -f ./serial.log ./dmesg.raw ./model.log ./qemu-stderr.log ./verdict.json ./verdict.txt ./result.txt ./cmdline.txt ./initrd.cpio.gz
export TMPDIR="$W"
python3 -I "$H/harness/gen_ssdt_ucsi.py" --gpe "$GPE" --mailbox "$MAILBOX" --ppm "$PPM" --ucsi-version "$UCSI_VERSION" \
    --connectors 2 --out "$W" >/dev/null || die "SSDT"

# ---- initrd: busybox, stock modules in dependency order, guest script
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods}
cp "${BUSYBOX:-/usr/bin/busybox}" "$I/bin/busybox" && ln -s busybox "$I/bin/sh"
declare -A seen=()
: >"$I/mods/order"
MODP=(modprobe); [[ -n "${MODROOT:-}" ]] && MODP+=(-d "$MODROOT")
# the altmode driver first: typec only autoloads it through udev
for mod in typec_displayport ucsi_acpi; do
    deps=$("${MODP[@]}" --show-depends -S "$KVER" "$mod") || die "module $mod not found for $KVER"
    while read -r kind path _; do
        [[ "$kind" = insmod ]] || continue
        base=$(basename "$path"); base=${base%.zst}
        [[ -n "${seen[$base]:-}" ]] && continue
        seen[$base]=1
        case "$path" in *.zst) zstd -dqc "$path" >"$I/mods/$base" ;; *) cp "$path" "$I/mods/$base" ;; esac || die "unpack $path"
        echo "$base" >>"$I/mods/order"
    done <<<"$deps"
done
cp "$H/oracle_guest.sh" "$I/bin/oracle_guest.sh"
cat >"$I/init" <<EOI
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp; mount -t debugfs debugfs /sys/kernel/debug
echo "[oracle] start \$(uname -r)"
export TESTS="$TESTS" UCSI_VERSION=$UCSI_VERSION HARNESS_PORT=$PORT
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
      -acpitable "file=$W/fakeucsi-ssdt.aml"
      -device "fsc-platform-model,id=ucsi0,model=$MODEL_SO,log=$W/model.log,args=--ucsi-version $UCSI_VERSION --connectors 2 --ppm-base $PPM --harness-port $PORT,aux-gpe=$GPE,stolen-base=$MAILBOX,stolen-size=1M"
      -vga none -net none -display none -monitor none -serial stdio -no-reboot)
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

echo "workdir=$W ucsi=$UCSI_VERSION machine=$MACHINE kver=$KVER accel=$ACCEL icount=${ICOUNT:-off} qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/oracle_verdict.py" "$W" --kver "$KVER" --ucsi-version "$UCSI_VERSION" --tests "$TESTS" --qemu-rc "$qrc" \
    --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
exit "$rc"
