#!/usr/bin/env bash
# Canonical Linux i915 probe (models/gpu/harness/run_linux_probe.sh) against the
# in-process model: QEMU's fsc-intel-gpu device (models/gpu/qemu) dlopens
# libfakegpu_model.so.  Same guest initrd, kernel, module args and model flags
# as the vfio-user harness; the vfio-user socket/backend process are gone.
#
# Env:
#   WORKDIR      run dir (default models/gpu/runs/N-probe-<pid>); never /tmp
#   MODEL        model .so (default: the NativeAOT publish output)
#   KVER         guest kernel (default 7.0.0-48-generic, as the reference)
#   TRACE_JSONL / DMA_SNAPSHOT_DIR   optional, passed to the model
#   TIMEOUT      safety limit (default 900: TCG without /dev/kvm is slow)
#   ACCEL        kvm | tcg (default: kvm if /dev/kvm is usable)
#   VERDICT      strict (default) | lenient
#   EXTRA_MODEL_ARGS  extra model flags appended to args= (e.g. "--seed-state F
#                --stolen-mb 64 --hw-lint --frame-dump-dir D")
#   KERNEL_APPEND  extra guest kernel command line.
#                With --stolen-mb N and no --stolen-base, --stolen-base is set to
#                the top of below-4G RAM - N MiB (QEMU reserves it in e820).
#                STOLEN_MEMMAP=1 additionally appends "memmap=NM\$0x20000000".
#   ICOUNT / QEMU_RTC  passed as -icount / -rtc (e.g. shift=1,sleep=off)
# Writes WORKDIR/{qemu.log (guest serial), backend.log (model stderr),
# verdict.txt, result.txt}.  Exit status = linux_verdict.py's.
set -uo pipefail
N="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$N/../../.." && pwd)"
export TMPDIR="${TMPDIR:-/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackN}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

KVER="${KVER:-7.0.0-48-generic}"
RUNS="$ROOT/models/gpu/runs"
WORKDIR="${WORKDIR:-$RUNS/N-probe-$$}"
mkdir -p "$WORKDIR"; WORKDIR="$(cd "$WORKDIR" && pwd)"
MODEL="${MODEL:-$N/bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so}"
QEMU="${QEMU:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
TIMEOUT="${TIMEOUT:-900}"
source "$ROOT/scripts/timescale.sh"
ts_scale TIMEOUT
VERDICT="${VERDICT:-strict}"
HOLD_WAIT="${HOLD_WAIT:-600}"
if [[ -z "${ACCEL:-}" ]]; then
    if [[ -r /dev/kvm && -w /dev/kvm ]]; then ACCEL=kvm; else ACCEL=tcg; fi
fi
DRIVER=i915
# i915 module options.  Default: none -- i915 runs fully at its defaults
# (GuC submission + SLPC, DMC, DC states, PSR, FBC, SAGV, reset policy as on
# real hardware).  I915_ARGS_MODE=legacy restores the old workaround set
# (no GuC/DMC/DC/PSR/FBC/SAGV, reset=0); I915_ARGS overrides both.
I915_ARGS_DEFAULT=''
I915_ARGS_LEGACY='enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0'
if [[ -z "${I915_ARGS+x}" ]]; then
    if [[ "${I915_ARGS_MODE:-default}" = legacy ]]; then I915_ARGS="$I915_ARGS_LEGACY"; else I915_ARGS="$I915_ARGS_DEFAULT"; fi
fi
MODULE_ARGS="$I915_ARGS"

[[ -r "$MODEL" ]] || { echo "model not found: $MODEL (dotnet publish -c Release -r linux-x64 in $N)" >&2; exit 3; }
[[ -x "$QEMU" ]] || { echo "qemu not found: $QEMU (models/gpu/qemu/build.sh)" >&2; exit 3; }

KC="$RUNS/.kernel/vmlinuz-$KVER"
if [[ ! -r "$KC" ]]; then
    mkdir -p "$RUNS/.kernel"
    sudo -n cp "/boot/vmlinuz-$KVER" "$KC" && sudo -n chown "$(id -u):$(id -g)" "$KC" || {
        echo "cannot copy /boot/vmlinuz-$KVER" >&2; exit 3; }
fi

# ---- initrd: identical to scripts/probe_linux_gpu_vfio_user.sh with
#      KMS_PROBE=1 WRITE_FB0=1 DUMP_FB_INFO=1 DUMP_DMESG=0 HOLD_DISPLAY=1 DUMP_DMESG_END=1
WORK="$WORKDIR/initrd"
INITRD="$WORKDIR/initrd.cpio.gz"
rm -rf "$WORK"
mkdir -p "$WORK/bin" "$WORK/dev" "$WORK/proc" "$WORK/sys" "$WORK/tmp" "$WORK/mods" "$WORK/lib/firmware"
cp /usr/bin/busybox "$WORK/bin/busybox"
ln -s busybox "$WORK/bin/sh"
gcc -O2 -Wall -Wextra -static -I/usr/include -o "$WORK/bin/drm_kms_probe" "$ROOT/scripts/drm_kms_probe.c" || exit 3
mapfile -t MODULE_PATHS < <(modprobe --show-depends -S "$KVER" "$DRIVER" | awk '/^insmod / {print $2}')
[[ "${#MODULE_PATHS[@]}" -gt 0 ]] || { echo "no module list for $DRIVER on $KVER" >&2; exit 3; }
INIT_LINES=()
for module_path in "${MODULE_PATHS[@]}"; do
    base="$(basename "$module_path")"
    cp "$module_path" "$WORK/mods/$base"
    while IFS= read -r fw; do
        [[ -n "$fw" ]] || continue
        mkdir -p "$(dirname "$WORK/lib/firmware/$fw")"
        if [[ -r "/lib/firmware/$fw" ]]; then cp -L "/lib/firmware/$fw" "$WORK/lib/firmware/$fw"
        elif [[ -r "/lib/firmware/$fw.zst" ]]; then zstd -dqf -c "/lib/firmware/$fw.zst" >"$WORK/lib/firmware/$fw"; fi
    done < <(modinfo -F firmware "$module_path" 2>/dev/null || true)
    if [[ "$base" = "$DRIVER.ko.zst" ]]; then INIT_LINES+=("insmod /mods/$base $MODULE_ARGS || true")
    else INIT_LINES+=("insmod /mods/$base || true"); fi
done
cat >"$WORK/init" <<EOF_INIT
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev 2>/dev/null || true
echo "[probe] Linux gpu probe start"
echo "[probe] cmdline: \$(cat /proc/cmdline)"
echo "[probe] pci devices:"
for d in /sys/bus/pci/devices/*; do
    if [ -f "\$d/vendor" ]; then
        echo "[probe] \$(basename "\$d") vendor=\$(cat "\$d/vendor") device=\$(cat "\$d/device") class=\$(cat "\$d/class")"
    fi
done
echo "[probe] loading $DRIVER"
$(printf '%s\n' "${INIT_LINES[@]}")
sleep 4
echo "[probe] drm nodes:"
ls -l /dev/dri 2>/dev/null || true
echo "[probe] fb nodes:"
ls -l /dev/fb* 2>/dev/null || true
if [ -x /bin/drm_kms_probe ] && [ -e /dev/dri/card0 ]; then
    echo "[probe] starting kms probe"
    /bin/drm_kms_probe /dev/dri/card0 -1 &
    KMS_PID=\$!
else
    echo "[probe] no kms probe target"
    KMS_PID=
fi
if [ -e /dev/fb0 ]; then
    echo "[probe] fb0 sysfs:"
    for f in /sys/class/graphics/fb0/name /sys/class/graphics/fb0/bits_per_pixel /sys/class/graphics/fb0/stride /sys/class/graphics/fb0/virtual_size /sys/class/graphics/fb0/mode /sys/class/graphics/fb0/modes; do
        [ -r "\$f" ] && echo "[probe] \$(basename "\$f")=\$(cat "\$f" 2>/dev/null)"
    done
fi
mount -t debugfs debugfs /sys/kernel/debug 2>/dev/null || true
if [ -d /sys/kernel/debug/dri/0 ]; then
    echo "[probe] dri debugfs files:"
    ls /sys/kernel/debug/dri/0 2>/dev/null || true
    for f in /sys/kernel/debug/dri/0/i915_pri_wm_latency /sys/kernel/debug/dri/0/i915_sseu_status /sys/kernel/debug/dri/0/state /sys/kernel/debug/dri/0/i915_display_info /sys/kernel/debug/dri/0/i915_gem_framebuffer /sys/kernel/debug/dri/0/framebuffer /sys/kernel/debug/dri/0/i915_gem_objects /sys/kernel/debug/dri/0/i915_gem_gtt; do
        if [ -r "\$f" ]; then echo "[probe] debug \$(basename "\$f"):"; head -n 120 "\$f" 2>/dev/null || true; fi
    done
fi
if [ -e /dev/fb0 ]; then
    echo "[probe] writing /dev/fb0 signature"
    { printf 'FSC-I915-FB0-'; printf 'PROBE-20260511\n'; } >/dev/fb0 || true
    if { printf 'FSC-I915-FB0-'; printf 'PAGE1-20260511\n'; } | dd of=/dev/fb0 bs=4096 seek=1 conv=notrunc 2>/dev/null; then
        echo "[probe] fb0 page1 signature write ok"
    else
        echo "[probe] fb0 page1 signature write failed"
    fi
    echo "[probe] fb0 readback:"
    dd if=/dev/fb0 bs=64 count=1 2>/dev/null | hexdump -C || true
    echo "[probe] fb0 page1 readback:"
    dd if=/dev/fb0 bs=4096 skip=1 count=1 2>/dev/null | head -c 64 | hexdump -C || true
else
    echo "[probe] no /dev/fb0"
fi
echo "[probe] dmesg: skipped"
if [ -n "\$KMS_PID" ]; then
    n=0
    while [ ! -e /kms_ready ] && kill -0 "\$KMS_PID" 2>/dev/null && [ "\$n" -lt $HOLD_WAIT ]; do
        sleep 1
        n=\$((n + 1))
    done
    if [ -e /kms_ready ]; then echo "[probe] kms ready: \$(cat /kms_ready) after \${n}s"
    else echo "[probe] kms not ready after \${n}s"; fi
fi
echo "[probe] dmesg-begin"
dmesg
echo "[probe] dmesg-end"
echo "[probe] done"
sleep 1
echo b >/proc/sysrq-trigger
echo o >/proc/sysrq-trigger
sleep 10
EOF_INIT
chmod +x "$WORK/init"
(cd "$WORK" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -9 >"$INITRD")
rm -rf "$WORK"

# ---- model flags: the harness's backend argv minus the vfio-user-only ones
ARGS="--width 320 --height 200 --size 0x1000000 --bar2-size 0x10000000 --vendor 0x8086 --device 0x4680"
ARGS+=" --trace-access --trace-bar-all --probe-no-fb --trace-limit 5000"
ARGS+=" --i915-ack-forcewake --i915-virtual-edp --i915-scanout-sniff --pci-msi-cap"
EXTRA_MODEL_ARGS="${EXTRA_MODEL_ARGS:-}"
KERNEL_APPEND="${KERNEL_APPEND:-}"
MEMORY="${MEMORY:-768}"
if [[ " $EXTRA_MODEL_ARGS " =~ \ --stolen-mb\ +([0-9]+) ]]; then
    STOLEN_MB="${BASH_REMATCH[1]}"
    [[ "${STOLEN_MEMMAP:-0}" = "1" ]] && KERNEL_APPEND="$KERNEL_APPEND memmap=${STOLEN_MB}M\$0x20000000"
    if [[ ! " $EXTRA_MODEL_ARGS " =~ \ --stolen-base\  ]]; then
        low_mb=$MEMORY; (( MEMORY >= 3584 )) && low_mb=3072   # pc: 3G split at >= 3.5G
        EXTRA_MODEL_ARGS="$EXTRA_MODEL_ARGS --stolen-base $(printf '0x%x' $(( (low_mb - STOLEN_MB) * 1024 * 1024 )))"
    fi
fi
[[ -n "$EXTRA_MODEL_ARGS" ]] && ARGS+=" $EXTRA_MODEL_ARGS"
QEXTRA=()
[[ -n "${ICOUNT:-}" ]] && QEXTRA+=(-icount "$ICOUNT")
[[ -n "${QEMU_RTC:-}" ]] && QEXTRA+=(-rtc "$QEMU_RTC")
[[ -n "${TRACE_JSONL:-}" ]] && ARGS+=" --trace-jsonl $TRACE_JSONL"
[[ -n "${DMA_SNAPSHOT_DIR:-}" ]] && ARGS+=" --dma-snapshot-dir $DMA_SNAPSHOT_DIR"
[[ -n "${PROOF:-}" ]] && ARGS+=" --proof $PROOF"
MEMORY="${MEMORY:-768}"
DEVJSON=$(python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-intel-gpu","model":sys.argv[1],"args":sys.argv[2]}))' "$MODEL" "$ARGS")

QEMU_LOG="$WORKDIR/qemu.log"
BACKEND_LOG="$WORKDIR/backend.log"
CMD=("$QEMU" -accel "$ACCEL" "${QEXTRA[@]}" -kernel "$KC" -initrd "$INITRD"
     -append "console=ttyS0 earlycon=uart,io,0x3f8,115200 loglevel=8 panic=-1 rdinit=/init $KERNEL_APPEND"
     -device "$DEVJSON" -smp 1
     -object "memory-backend-memfd,id=fscmem,size=${MEMORY}M,share=on" -machine memory-backend=fscmem -m "$MEMORY"
     -vga none -net none -display none -monitor none -serial stdio -no-reboot)
printf '%q ' "${CMD[@]}" >"$WORKDIR/cmdline.txt"; echo >>"$WORKDIR/cmdline.txt"

start=$(date +%s.%N)
# Host-wide VM run slot: wait here (before any timer starts) until one of the
# shared slots is free; held until this shell exits.  `tools/build/b status --vm`.
if [[ -x "$ROOT/tools/build/b" ]]; then "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --mem "${MEMORY:-1024}" --max "$TIMEOUT" --tag "native run_linux_probe $WORKDIR" || true; fi
timeout "${TIMEOUT}s" "${CMD[@]}" </dev/null >"$QEMU_LOG" 2>"$BACKEND_LOG"
qemu_rc=$?
end=$(date +%s.%N)
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')
echo "workdir=$WORKDIR kver=$KVER accel=$ACCEL elapsed=${elapsed}s qemu_rc=$qemu_rc"
VARGS=(); [[ "$VERDICT" = "lenient" ]] && VARGS+=(--lenient)
python3 "$ROOT/models/gpu/harness/linux_verdict.py" "$WORKDIR" "${VARGS[@]}" --json "$WORKDIR/verdict.json" | tee "$WORKDIR/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) (verdict=$VERDICT, ${elapsed}s, accel=$ACCEL)"
{
    echo "rc=$rc"; echo "elapsed=$elapsed"; echo "kver=$KVER"; echo "accel=$ACCEL"; echo "backend=in-process $MODEL"
    grep -oE '\[vfio-fakegpu\] (PASS|FAIL) .*' "$BACKEND_LOG" 2>/dev/null | tail -n1
} >"$WORKDIR/result.txt"
rm -f "$INITRD"
exit $rc
