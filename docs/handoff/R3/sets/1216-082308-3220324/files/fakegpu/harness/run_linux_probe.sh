#!/usr/bin/env bash
# Run the canonical Linux i915 probe (docs/intel_roadmap.md) against a
# vfio-user fake-GPU backend, isolated in WORKDIR, and report PASS/FAIL.
#
# Env:
#   BACKEND_CMD   backend executable (empty = python scripts/fake_gpu_vfio_user.py)
#   WORKDIR       run directory (default fakegpu/runs/D-<pid>); all files
#                 (socket, initrd, kernel copy, logs) go under it.  Never /tmp.
#   KVER          guest kernel (default: the kernel the reference used)
#   TRACE_JSONL   optional lossless trace output path
#   DMA_SNAPSHOT_DIR optional scanout DMA snapshot dir
#   VERDICT       strict (default) | lenient -- see linux_verdict.py
#   TIMEOUT       safety limit only, default 400.  The guest holds the display
#                 (HOLD_DISPLAY=1) and ends the VM itself once the KMS probe
#                 has its framebuffer up, so the result no longer depends on
#                 when the run ends.  HOLD_DISPLAY=0 restores the old
#                 behaviour (then TIMEOUT must land in the ~99-137 s window).
#   KEEP_INITRD=1 keep the initrd tree/cpio (default: removed after the run)
#   BACKEND_MODE  vfio-user (default) | inqemu: QEMU from fakegpu/qemu/prefix with
#                 the in-process fsc-intel-gpu device loading MODEL_SO (default:
#                 Track N's published .so); backend.log = QEMU's stderr
#   ICOUNT        inqemu default "shift=1,sleep=off": guest time follows the
#                 instruction count, so host-side model cost is invisible to the
#                 guest (as on real HW).  ICOUNT=off opts out (guest time = host
#                 time; ~7% "Atomic update failure" flakes).  vfio-user default: off.
#   HW_LINT       inqemu default 1 (model --hw-lint; HWLINT lines fail strict);
#                 HW_LINT=0 opts out.  vfio-user default 0 (Python has no lint).
#   EXTRA_MODEL_ARGS / KERNEL_APPEND / FRAME_DUMP_DIR  passed through; with
#                 --stolen-mb N (inqemu), --stolen-base = top of low RAM - N MiB is
#                 added (QEMU reserves it in e820); STOLEN_MEMMAP=1 = old memmap= workaround
#   SEED_STATE / DUMP_STATE  model --seed-state / --dump-state FILE
#   INQEMU_ARGS_OVERRIDE     replace the model args (e.g. for the stub model)
#   MACHINE       pc (default) | q35 (+ pci-hole64-size=64G + OVMF_FD firmware,
#                 default /usr/share/ovmf/OVMF.fd; kernel via -kernel/fw_cfg)
#   EXTRA_QEMU_ARGS extra QEMU arguments;  GPU_ADDR (default 02.0; romfile="")
# Exit status = linux_verdict.py's (0 = PASS).
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
REF_KVER_DEFAULT="6.17.0-22-generic"
if [[ -z "${KVER:-}" ]]; then
    if [[ -e "/boot/vmlinuz-$REF_KVER_DEFAULT" || -r "$ROOT/fakegpu/runs/.kernel/vmlinuz-$REF_KVER_DEFAULT" ]]; then
        KVER="$REF_KVER_DEFAULT"
    else
        # 6.17.0-22 (roadmap kernel) is no longer installed on this host; the
        # reference in fakegpu/harness/reference was captured with this one.
        KVER="7.0.0-48-generic"
    fi
fi
export KVER
RUNS="$ROOT/fakegpu/runs"
export WORKDIR="${WORKDIR:-$RUNS/D-$$}"
mkdir -p "$WORKDIR"
WORKDIR="$(cd "$WORKDIR" && pwd)"
export TIMEOUT="${TIMEOUT:-400}"
source "$(dirname "${BASH_SOURCE[0]}")/../../scripts/timescale.sh" && ts_scale TIMEOUT   # load factor (b run B_TIME_SCALE)
export HOLD_DISPLAY="${HOLD_DISPLAY:-1}"
export DUMP_DMESG_END="${DUMP_DMESG_END:-1}"
VERDICT="${VERDICT:-strict}"
if [[ "${BACKEND_MODE:-vfio-user}" = "inqemu" ]]; then
    ICOUNT="${ICOUNT-shift=1,sleep=off}"
    HW_LINT="${HW_LINT:-1}"
fi
[[ "${ICOUNT:-}" = "off" ]] && ICOUNT=""
export ICOUNT="${ICOUNT:-}" HW_LINT="${HW_LINT:-0}"

# Kernel image cache: one sudo copy into fakegpu/runs/.kernel, then
# hard-linked (or copied) into each WORKDIR.
KCACHE="$RUNS/.kernel/vmlinuz-$KVER"
if [[ ! -r "$KCACHE" ]]; then
    mkdir -p "$RUNS/.kernel"
    sudo -n cp "/boot/vmlinuz-$KVER" "$KCACHE" && sudo -n chown "$(id -u):$(id -g)" "$KCACHE" || {
        echo "cannot copy /boot/vmlinuz-$KVER (sudo needs a password?)" >&2; exit 3; }
fi
if [[ ! -r "$WORKDIR/vmlinuz-$KVER" ]]; then
    ln "$KCACHE" "$WORKDIR/vmlinuz-$KVER" 2>/dev/null || cp "$KCACHE" "$WORKDIR/vmlinuz-$KVER"
fi

# i915 module options.  Default: none -- i915 runs fully at its defaults
# (GuC submission + SLPC, DMC, DC states, PSR, FBC, SAGV, reset policy as on
# real hardware).  I915_ARGS_MODE=legacy restores the old workaround set
# (no GuC/DMC/DC/PSR/FBC/SAGV, reset=0); I915_ARGS overrides both.
I915_ARGS_DEFAULT=''
I915_ARGS_LEGACY='enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0'
if [[ -z "${I915_ARGS+x}" ]]; then
    if [[ "${I915_ARGS_MODE:-default}" = legacy ]]; then I915_ARGS="$I915_ARGS_LEGACY"; else I915_ARGS="$I915_ARGS_DEFAULT"; fi
fi
LOG="$WORKDIR/probe.out"
start=$(date +%s.%N)
(
    cd "$ROOT"
    SHARED_MEMORY=1 DRIVER=i915 VENDOR=0x8086 DEVICE=0x4680 CLASS=0x030000 \
    MODULE_ARGS="$I915_ARGS" \
    I915_ACK_FORCEWAKE=1 I915_VIRTUAL_EDP=1 I915_SCANOUT_SNIFF=1 \
    BAR2_SIZE=0x10000000 PCI_MSI_CAP=1 IRQ_MSI_COUNT=1 \
    TRACE_LIMIT=5000 WRITE_FB0=1 DUMP_FB_INFO=1 KMS_PROBE=1 \
    DUMP_DMESG=0 scripts/probe_linux_gpu_vfio_user.sh
) >"$LOG" 2>&1 </dev/null
probe_rc=$?
end=$(date +%s.%N)
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')

BACKEND_LOG="$WORKDIR/backend.log"
QEMU_LOG="$WORKDIR/qemu.log"
if [[ "${BACKEND_MODE:-vfio-user}" = "inqemu" ]]; then
    BACKEND_DESC="inqemu model=$(python3 -I -c 'import json,sys;print(json.load(open(sys.argv[1]))["model"])' "$WORKDIR/device.json" 2>/dev/null || echo '?')"
else
    BACKEND_DESC="${BACKEND_CMD:-python}"
fi
echo "workdir=$WORKDIR kver=$KVER backend=$BACKEND_DESC icount=${ICOUNT:-off} hw_lint=$HW_LINT elapsed=${elapsed}s probe_rc=$probe_rc"
echo "probe_out=$LOG backend_log=$BACKEND_LOG qemu_log=$QEMU_LOG"
VERDICT_ARGS=()
if [[ "$VERDICT" = "lenient" ]]; then
    VERDICT_ARGS+=(--lenient)
fi
python3 "$ROOT/fakegpu/harness/linux_verdict.py" "$WORKDIR" "${VERDICT_ARGS[@]}" \
    --json "$WORKDIR/verdict.json" | tee "$WORKDIR/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) (verdict=$VERDICT, ${elapsed}s)"

{
    echo "rc=$rc"; echo "elapsed=$elapsed"; echo "kver=$KVER"; echo "backend=$BACKEND_DESC"
    grep -oE '\[vfio-fakegpu\] (PASS|FAIL) .*' "$BACKEND_LOG" 2>/dev/null | tail -n1
} >"$WORKDIR/result.txt"
if [[ "${KEEP_INITRD:-0}" != "1" ]]; then
    rm -rf "$WORKDIR/initrd" "$WORKDIR/initrd.cpio.gz"
fi
rm -f "$WORKDIR/vmlinuz-$KVER" "$WORKDIR/vfio.sock"
# Retention: on PASS drop dumps/frames (KEEP_ARTIFACTS=1 / KEEP_INITRD=1 keep them).
if [[ $rc -eq 0 && "${KEEP_INITRD:-0}" != "1" && -x "$ROOT/tools/build/b" ]]; then
    "$ROOT/tools/build/b" slim "$WORKDIR" --pass >/dev/null 2>&1
fi
exit $rc
