#!/usr/bin/env bash
# Linux oracle for the fakeamd model: boots an unmodified Ubuntu kernel with its
# stock amdgpu.ko against Native/out/libfakeamd.so (fakegpu_* ABI) and judges
# what the real driver did.  Runs on vst only; never start QEMU on other hosts.
#
# Env:
#   CHIP        raven (default, 1002:15dd) | picasso (1002:15d8) | navi22 (1002:73df)
#   TESTS       raven/picasso: space list, run in this order (default all):
#                 pci probe    enumeration, amdgpu bind, render node
#                 rebind       sysfs unbind/bind
#                 reload       rmmod + insmod amdgpu
#                 suspend      pm_test=devices suspend/resume of all devices
#                 s3           real ACPI S3 + RTC wake (QEMU resets the device)
#                 hang         a GFX and a compute IB that never finish; Linux must
#                              time out and reset each queue, not the ASIC
#                 recover      amdgpu_gpu_recover (ASIC reset through the SMU)
#               After probe and after every later test the guest runs
#               amdgpu_test_ib, compares emitted and signalled fences per ring,
#               and submits the SDMA/GFX/compute jobs of
#               multi/vega-native/cross_engine.c through the render node.
#               navi22: ignored, STAGE selects the check.
#   STAGE       navi22 only: aperture (default) | discovery | rom
#   MACHINE     pc (default, SeaBIOS) | q35 (OVMF)
#   SMP         guest CPUs (default 2)
#   APPEND      extra kernel command line (e.g. pci=nomsi for INTx)
#   ICOUNT      default shift=1,sleep=off; off = none
#   MODEL_SO    model library (default Native/out/libfakeamd.so)
#   MODEL_ARGS  extra model arguments (e.g. --trace-regs)
#   KVER        guest kernel (default 7.0.0-38-generic)
#   TIMEOUT     QEMU limit in s, counted once the lock is held (default 300)
#   NAME, WORKDIR   run dir (default runs/oracle-CHIP-...)
#   QEMU_LOCK   default /tmp/vst-qemu.lock; "held" = the caller holds it
#   DRY_RUN     1 = print the QEMU command and exit
# Exit status = verdict (0 = PASS), 3 = setup error.
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../.." && pwd)"
die() { echo "run_oracle: $*" >&2; exit 3; }

export KVER="${KVER:-7.0.0-38-generic}"
source "$ROOT/scripts/hostfiles.sh"
CHIP="${CHIP:-raven}"
export MACHINE="${MACHINE:-pc}"
SMP="${SMP:-2}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
TIMEOUT="${TIMEOUT:-300}"
STAGE="${STAGE:-aperture}"
case "$MACHINE" in pc|q35) ;; *) die "MACHINE=pc|q35" ;; esac
case "$CHIP" in
    raven|picasso) DEV=vega; TESTS="${TESTS:-pci probe rebind reload suspend s3 hang recover}"
        NAME="${NAME:-oracle-$CHIP-$MACHINE}" ;;
    navi22) DEV=navi22; TESTS="navi22"; export NAVI22_STAGE="$STAGE"
        case "$STAGE" in aperture|discovery|rom) ;; *) die "STAGE=aperture|discovery|rom" ;; esac
        NAME="${NAME:-oracle-navi22-$STAGE-$MACHINE}" ;;
    *) die "CHIP=raven|picasso|navi22" ;;
esac
QEMU="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
[[ -x "$QEMU" ]] || QEMU="$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64"
KC="${VMLINUZ:-/boot/vmlinuz-$KVER}"
[[ -x "$QEMU" ]] || die "missing QEMU: $QEMU"
[[ -r "$KC" ]] || die "unreadable guest kernel: $KC (run on vst)"
export FAKEAMD_SO="${MODEL_SO:-$H/Native/out/libfakeamd.so}"

W="${WORKDIR:-$H/runs/$NAME}"
mkdir -p "$W" && cd "$W" || die "no run dir"
W="$PWD"
# Only this script's own outputs: WORKDIR may be the caller's directory.
rm -rf ./initrd ./hook
rm -f ./serial.raw ./serial.log ./guest.log ./dmesg.raw ./dmesg.txt ./qemu-stderr.log \
      ./verdict.json ./verdict.txt ./result.txt ./cmdline.txt ./initrd.cpio.gz ./start
export TMPDIR="$W"

# ---- the device hook shared with harness/multi
export DEV DEV_ARG="$CHIP" DEV_HOOK_DIR="$H/multi/$DEV" MODE=linux
export DEV_DIR="$W/hook" DMESG="$W/dmesg.txt" DEV_GUEST_LOG="$W/guest.log"
mkdir -p "$DEV_DIR"
set +u
source "$DEV_HOOK_DIR/host.sh"
DEV_ADDR="$DEV_SLOT"; DEV_PCI="0000:00:$DEV_SLOT"
MEMORY=$(dev_memory); LOW_RAM_MB=$MEMORY
export DEV_ADDR DEV_PCI MEMORY LOW_RAM_MB
dev_check_available || die "device not available"
dev_prepare >"$DEV_DIR/prepare.log" 2>&1 || { cat "$DEV_DIR/prepare.log" >&2; die "dev_prepare failed"; }
if [[ "$DEV" = vega ]]; then
    gcc -O2 -Wall -Wextra -Werror -static -o "$DEV_DIR/vega-cross-engine" \
        "$H/multi/vega-native/cross_engine.c" || die "cross_engine.c"
fi
mapfile -t DEVARGS < <(dev_qemu_args)
[[ -n "${MODEL_ARGS:-}" ]] && DEVARGS=("${DEVARGS[@]/\"args\": \"/\"args\": \"$MODEL_ARGS }")

# ---- initrd: busybox, stock modules in dependency order, this chip's firmware
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,lib/firmware}
cp "${BUSYBOX:-/usr/bin/busybox}" "$I/bin/busybox" && ln -s busybox "$I/bin/sh" || die "busybox"
: >"$I/mods/order"
MODP=(modprobe); MODI=(modinfo)
[[ -n "${MODROOT:-}" ]] && { MODP+=(-d "$MODROOT"); MODI+=(-b "$MODROOT"); }
for mod in $(dev_kmods); do
    deps=$("${MODP[@]}" --show-depends -S "$KVER" "$mod") || die "module $mod not found for $KVER"
    while read -r kind path _; do
        [[ "$kind" = insmod ]] || continue
        base=$(basename "$path"); base=${base%.zst}
        case "$path" in *.zst) zstd -dqc "$path" >"$I/mods/$base" ;; *) cp "$path" "$I/mods/$base" ;; esac || die "unpack $path"
        echo "$base" >>"$I/mods/order"
    done <<<"$deps"
    read -r _ fwre < <(dev_fw_filter)
    while read -r fw; do
        mkdir -p "$I/lib/firmware/$(dirname "$fw")"
        if [[ -r "$FW_DIR/$fw" ]]; then cp -L "$FW_DIR/$fw" "$I/lib/firmware/$fw"
        elif [[ -r "$FW_DIR/$fw.zst" ]]; then zstd -dqc <"$FW_DIR/$fw.zst" >"$I/lib/firmware/$fw"; fi
    done < <("${MODI[@]}" -k "$KVER" -F firmware "$mod" | grep -E "$fwre")
done
if [[ "$DEV" = vega ]]; then
    cp "$DEV_DIR/vega-cross-engine" "$I/bin/"
else
    cp "$DEV_HOOK_DIR/guest.sh" "$I/bin/navi22_guest.sh"
    while read -r src dst; do [[ -z "$src" ]] || cp "$src" "$I/$dst" || die "copy $src"; done < <(dev_files)
fi
cp "$H/oracle_guest.sh" "$I/bin/oracle_guest.sh"
cat >"$I/init" <<EOI
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp; mount -t debugfs debugfs /sys/kernel/debug
export DEV_PCI=$DEV_PCI TESTS="$TESTS"
finish() {
    echo "[probe] guest-begin"; cat /tmp/guest.log; echo "[probe] guest-end"
    echo "[probe] dmesg-begin"; dmesg -r; echo "[probe] dmesg-end"
    sleep 1; echo b >/proc/sysrq-trigger; sleep 30
}
# A wedged driver must still leave its evidence on the serial port.
(sleep 200; echo "[t] watchdog FAIL guest script still running after 200 s" | tee -a /tmp/guest.log
 echo w >/proc/sysrq-trigger; sleep 1; finish) &
sh /bin/oracle_guest.sh 2>&1 | tee /tmp/guest.log
finish
EOI
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz") || die "initrd"
rm -rf ./initrd

CMD=("$QEMU" -machine "$MACHINE" -accel tcg)
[[ -n "$ICOUNT" ]] && CMD+=(-icount "$ICOUNT")
[[ "$MACHINE" = q35 ]] && CMD+=(-bios "$OVMF_FD")
# loglevel=4: errors stay live on the console; the full log is dumped at the end.
CMD+=(-smp "$SMP" -m "$MEMORY" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
      -append "console=ttyS0 loglevel=4 log_buf_len=8M panic=-1 rdinit=/init $(dev_kernel_append) ${APPEND:-}"
      "${DEVARGS[@]}" -vga none -net none -display none -monitor none -serial stdio -no-reboot)
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
[[ "${DRY_RUN:-0}" = 1 ]] && { cat "$W/cmdline.txt"; exit 0; }

QEMU_LOCK="${QEMU_LOCK:-/tmp/vst-qemu.lock}"
LOCK=(flock "$QEMU_LOCK"); [[ "$QEMU_LOCK" = held ]] && LOCK=()
# the clock starts once the lock is held
"${LOCK[@]}" bash -c 'date +%s.%N >"$1/start"; t=$2; shift 2; exec timeout "$t" "$@"' _ "$W" "$TIMEOUT" "${CMD[@]}" \
    </dev/null >"$W/serial.raw" 2>"$W/qemu-stderr.log"
qrc=$?
elapsed=$(awk -v a="$(cat "$W/start")" -v b="$(date +%s.%N)" 'BEGIN{printf "%.1f", b-a}')
tr -d '\r' <"$W/serial.raw" >"$W/serial.log"
section() { sed -n "/^\[probe\] $1-begin/,/^\[probe\] $1-end/{/^\[probe\]/d;p}" "$W/serial.log"; }
section guest >"$W/guest.log"
section dmesg >"$W/dmesg.raw"
sed 's/^<[0-9]*>//' "$W/dmesg.raw" >"$W/dmesg.txt"
rm -f ./serial.raw ./start ./initrd.cpio.gz

echo "workdir=$W chip=$CHIP machine=$MACHINE smp=$SMP kver=$KVER icount=${ICOUNT:-off} append='${APPEND:-}' qemu_rc=$qrc elapsed=${elapsed}s"
hook_rc=skip
if [[ "$DEV" = navi22 ]]; then dev_linux_check >"$DEV_DIR/check.log" 2>&1; hook_rc=$?; cat "$DEV_DIR/check.log"; fi
rm -f "$DEV_DIR/model.so"
python3 -I "$H/oracle_verdict.py" "$W" --chip "$CHIP" --kver "$KVER" --tests "$TESTS" --bdf "$DEV_PCI" \
    --qemu-rc "$qrc" --hook-rc "$hook_rc" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
exit "$rc"
