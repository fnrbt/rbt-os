#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORKDIR="${WORKDIR:-$ROOT/models/gpu/runs/fsc-vfio}"
mkdir -p "$WORKDIR"
WORKDIR="$(cd "$WORKDIR" && pwd)"
EFI="$WORKDIR/fsc-fakegpu-vfio-BOOTX64.EFI"
BUILD_LOG="$WORKDIR/fsc-build.log"
PROOF="$WORKDIR/fsc-fakegpu-vfio.proof"
PPM="$WORKDIR/fsc-fakegpu-vfio.ppm"
LOG="$WORKDIR/fsc-fakegpu-vfio-qemu.log"
BACKEND_LOG="$WORKDIR/fsc-fakegpu-vfio-backend.log"

# --build-only prepares the workdir's EFI without starting a VM.
# An explicit source list builds that list, ignoring the canonical EFI pin.
# SKIP_BUILD=1 explicitly reuses the workdir's EFI.
build_only=0
if [[ "${1:-}" = --build-only ]]; then build_only=1; shift; fi
if [[ "${1:-}" = --files-from && $# -eq 2 ]]; then
    set -- --files-from "$(realpath -m -- "$2")"
elif ! (( $# == 0 )) && [[ "${1:-}" != --files || $# -lt 2 ]]; then
    echo "usage: $0 [--build-only] [--files SOURCE... | --files-from MANIFEST]" >&2
    exit 2
fi

prepare_efi() {
    local image pin=${B_PIN_EFI:-} pin_compiler=${B_PIN_EFI_COMPILER:-}
    if (( $# == 0 )) && [[ -n "${B_PINNED:-}$pin_compiler$pin" ]]; then
        [[ "$pin_compiler" = rbt && -s "$pin" ]] || {
            echo "EFI BUILD FAILED: expected a pinned RBT EFI (B_PIN_EFI=${pin:-unset}, B_PIN_EFI_COMPILER=${pin_compiler:-unset})" >&2
            return 1
        }
        cp "$pin" "$EFI"
        echo "build service: pinned EFI $pin" | tee "$BUILD_LOG"
    else
        image=$(B_ROOT="${B_ROOT:-$ROOT}" "$ROOT/tools/build/b" path efi "$@" 2>"$BUILD_LOG") \
            && [[ -s "$image" ]] || {
                echo "EFI BUILD FAILED: RBT (see $BUILD_LOG)" >&2
                tail -30 "$BUILD_LOG" >&2
                return 1
            }
        cp "$image" "$EFI"
        echo "build service: RBT EFI $image"
    fi
}

cd "$ROOT"
(( build_only )) || rm -f "$LOG" "$BACKEND_LOG" "$PROOF" "$PPM"
if [[ "${SKIP_BUILD:-0}" != 1 ]]; then
    rm -f "$EFI"
    prepare_efi "$@"
fi
[[ -s "$EFI" ]] || { echo "EFI BUILD FAILED: missing $EFI" >&2; exit 1; }
(( build_only == 0 )) || exit 0

source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF / firmware / modules (b run)
OVMF="$OVMF_CODE"
ESP="$WORKDIR/fsc-fakegpu-vfio-esp"
SOCK="$(sock_dir "$WORKDIR")/fsc-fakegpu-vfio.sock"   # 108-byte socket path limit
REQUIRE_FLUSH="${REQUIRE_FLUSH:-0}"
# BACKEND_CMD: backend executable (empty = python3 scripts/fake_gpu_vfio_user.py),
#   e.g. BACKEND_CMD=models/gpu/Vfu/bin/Release/net10.0/FakeGpu.Vfu (same CLI flags).
# I915=1 (default): emulate the i915 register model (GGC, forcewake ack,
#   virtual eDP, GGTT/plane sniffing) with the flags run_linux_probe.sh uses.
# TRACE=1 (default): --trace-access --trace-bar-all, TRACE_LIMIT lines.
# SHARED_MEMORY=1 (default): memfd guest RAM so the backend can DMA-read it.
BACKEND_CMD="${BACKEND_CMD:-}"
I915="${I915:-1}"
TRACE="${TRACE:-1}"
TRACE_LIMIT="${TRACE_LIMIT:-4000}"
SHARED_MEMORY="${SHARED_MEMORY:-1}"
# SEED_STATE=FILE: start the model from a saved device state (e.g. the GOP
#   handoff models/gpu/harness/reference/seed_gop_1024x768.json).
# DUMP_STATE=FILE: save the device state the OS leaves behind at exit.
# DMA_SNAPSHOT_DIR=DIR: dump GGTT-mapped guest pages + scanout at exit.
# BACKEND_MODE=vfio-user (default): external backend over a vfio-user socket.
# BACKEND_MODE=inqemu: QEMU_BIN (default models/gpu/qemu/prefix/bin/...) with the
#   built-in fsc-intel-gpu device dlopen()ing MODEL_SO; same model flags
#   (minus --socket) via args=.  Model log lines come from QEMU's stderr.
# ICOUNT=..., QEMU_RTC=...: passed as -icount / -rtc (reproducible runs, e.g.
#   ICOUNT=shift=1,sleep=off QEMU_RTC=base=2026-01-01T00:00:00,clock=vm).
#   inqemu default: ICOUNT=shift=1,sleep=off (ICOUNT=off disables).
# HW_LINT=1: model --hw-lint (HWLINT lines for programming real HW rejects).
# FRAME_DUMP_DIR=DIR [FRAME_DUMP_MAX=N]: model writes frame_<seq>_<pipe><plane>.png
#   for every latched flip.
# QEMU_CPU=...: -cpu model (e.g. max, to expose CLFLUSHOPT under TCG).
# FW_CFG="name=opt/fsc/X,string=V[;...]": extra -fw_cfg items, the OS's
#   test switches (e.g. opt/fsc/compdemo: compositor demo client, gfx.fs).
BACKEND_MODE="${BACKEND_MODE:-vfio-user}"
HW_LINT="${HW_LINT:-0}"
FRAME_DUMP_DIR="${FRAME_DUMP_DIR:-}"
FRAME_DUMP_MAX="${FRAME_DUMP_MAX:-}"
QEMU_CPU="${QEMU_CPU:-}"
# EXTRA_MODEL_ARGS="...": extra model flags (word-split), e.g. the sink config
#   a seed was captured with: "--edid-mode 1920x1080 --ext-sink dp:2560x1440".
EXTRA_MODEL_ARGS="${EXTRA_MODEL_ARGS:-}"
# STOLEN_MB=N [STOLEN_BASE=addr]: model --stolen-mb/--stolen-base (real DSM;
#   seeded GOP framebuffer PTEs then point into stolen memory).  Default base:
#   top of below-4G RAM minus N MiB; MEMORY defaults to 1024 with STOLEN_MB.
#   A seed with a "stolen" block supplies STOLEN_MB (stolen.mb) unless set;
#   STOLEN_MB=0 = no stolen memory.
STOLEN_MB="${STOLEN_MB:-}"
STOLEN_BASE="${STOLEN_BASE:-}"
# In-QEMU mode defaults to deterministic icount (guest time excludes host-side
# model cost; fixes timing flakes); ICOUNT=off opts out.
if [[ "$BACKEND_MODE" = "inqemu" ]]; then
    export ICOUNT="${ICOUNT-shift=1,sleep=off}"
else
    ICOUNT="${ICOUNT:-}"
fi
if [[ "$ICOUNT" = "off" ]]; then ICOUNT=""; fi
QEMU_RTC="${QEMU_RTC:-}"
SEED_STATE="${SEED_STATE:-}"
DUMP_STATE="${DUMP_STATE:-}"
TIMEOUT="${TIMEOUT:-40}"
source "$ROOT/scripts/timescale.sh"
ts_scale TIMEOUT
SMP="${SMP:-1}"          # guest CPUs (-smp)
MEMORY_GIVEN="${MEMORY:-}"
# MACHINE=pc (default, i440fx) | q35 (64G 64-bit PCI hole, ECAM); both OVMF.
MACHINE="${MACHINE:-pc}"
# PLATFORM=dg2 selects the discrete model (LMEM_GB optionally sets its LMEM)
# and implies GPU_BEHIND_RP=1. The topology alone can also be requested:
# Q35 with the GPU at 01:00.0 behind a root port at GPU_ADDR (default 1c.0).
PLATFORM="${PLATFORM:-}"
GPU_BEHIND_RP="${GPU_BEHIND_RP:-0}"
VM_LMEM_TOUCH=0
if [[ "$PLATFORM" = dg2 ]]; then
    GPU_BEHIND_RP=1
    VM_LMEM_TOUCH=256
fi
if [[ "$GPU_BEHIND_RP" = 1 ]]; then
    [[ "$BACKEND_MODE" = inqemu ]] || { echo "GPU_BEHIND_RP/PLATFORM=dg2 need BACKEND_MODE=inqemu" >&2; exit 2; }
    MACHINE=q35
    RP_ADDR="${GPU_ADDR:-1c.0}"
    if [[ "$RP_ADDR" = 02.0 ]]; then RP_ADDR=1c.0; fi
fi
case "$MACHINE" in pc|q35) ;; *) echo "MACHINE must be pc or q35, got '$MACHINE'" >&2; exit 2 ;; esac
MEMORY="${MEMORY:-256}"
VENDOR="${VENDOR:-0x8086}"
DEVICE="${DEVICE:-0x4680}"
VENDOR_DEC=$((VENDOR))
DEVICE_DEC=$((DEVICE))
CLASS_DEC=$((0x030000))

rm -rf "$ESP"
mkdir -p "$ESP/EFI/BOOT"
cp "$EFI" "$ESP/EFI/BOOT/BOOTX64.EFI"
rm -f "$SOCK"

BACKEND_ARGS=(
    --socket "$SOCK"
    --width 320
    --height 200
    --timeout "$TIMEOUT"
    --proof "$PROOF"
    --ppm "$PPM"
    --vendor "$VENDOR"
    --device "$DEVICE"
)
if [[ "$REQUIRE_FLUSH" = "1" ]]; then
    BACKEND_ARGS+=(--require-flush)
fi
if [[ "$I915" = "1" ]]; then
    # Same i915 flags/BAR sizes as models/gpu/harness/run_linux_probe.sh.
    BACKEND_ARGS+=(
        --size 0x1000000
        --bar2-size 0x10000000
        --i915-ack-forcewake
        --i915-virtual-edp
        --i915-scanout-sniff
        --pci-msi-cap
        --irq-msi-count 1
    )
fi
if [[ -n "$SEED_STATE" ]]; then
    BACKEND_ARGS+=(--seed-state "$SEED_STATE")
fi
if [[ -n "${DMA_SNAPSHOT_DIR:-}" ]]; then
    BACKEND_ARGS+=(--dma-snapshot-dir "$DMA_SNAPSHOT_DIR")
fi
if [[ -n "$DUMP_STATE" ]]; then
    BACKEND_ARGS+=(--dump-state "$DUMP_STATE")
fi
if [[ -z "$STOLEN_MB" && -n "$SEED_STATE" ]]; then
    STOLEN_MB=$(python3 -I -c 'import json,sys; print((json.load(open(sys.argv[1])).get("stolen") or {}).get("mb") or "")' "$SEED_STATE" 2>/dev/null)
fi
if [[ "$STOLEN_MB" = "0" ]]; then STOLEN_MB=""; fi
if [[ -n "$STOLEN_MB" ]]; then
    # Like real Intel: stolen memory sits at the top of below-4G RAM (the
    # device reserves it in e820, so OVMF marks it Reserved).  Default guest
    # RAM 1 GiB unless MEMORY was given (room for the OS plus 128 MiB of
    # stolen); i440fx puts at most 3 GiB below 4G when RAM exceeds 3.5 GiB,
    # q35 2 GiB once RAM reaches 2816 MiB; all of it otherwise.
    if [[ -z "$MEMORY_GIVEN" ]]; then MEMORY=1024; fi
    if (( MEMORY - STOLEN_MB < 384 )); then
        echo "MEMORY=${MEMORY}M leaves under 384 MiB of RAM below ${STOLEN_MB} MiB of stolen memory; raise MEMORY" >&2
        exit 2
    fi
    if [[ -z "$STOLEN_BASE" ]]; then
        low=$MEMORY
        if [[ "$MACHINE" = "q35" ]]; then
            if (( MEMORY >= 2816 )); then low=2048; fi
        elif (( MEMORY >= 3584 )); then low=3072; fi
        STOLEN_BASE=$(printf '0x%x' $(( (low - STOLEN_MB) << 20 )))
    fi
    BACKEND_ARGS+=(--stolen-mb "$STOLEN_MB" --stolen-base "$STOLEN_BASE")
fi
if [[ -n "$EXTRA_MODEL_ARGS" ]]; then
    # shellcheck disable=SC2206
    BACKEND_ARGS+=($EXTRA_MODEL_ARGS)
fi
if [[ "$PLATFORM" = dg2 ]]; then
    BACKEND_ARGS+=(--platform dg2)
    if [[ -n "${LMEM_GB:-}" ]]; then BACKEND_ARGS+=(--lmem-gb "$LMEM_GB"); fi
fi
if [[ "$HW_LINT" = "1" ]]; then
    BACKEND_ARGS+=(--hw-lint)
fi
if [[ -n "$FRAME_DUMP_DIR" ]]; then
    mkdir -p "$FRAME_DUMP_DIR"
    BACKEND_ARGS+=(--frame-dump-dir "$FRAME_DUMP_DIR")
    if [[ -n "$FRAME_DUMP_MAX" ]]; then BACKEND_ARGS+=(--frame-dump-max "$FRAME_DUMP_MAX"); fi
fi
if [[ "$TRACE" = "1" ]]; then
    BACKEND_ARGS+=(--trace-access --trace-bar-all --trace-limit "$TRACE_LIMIT")
fi

QEMU_MEMORY_ARGS=(-m "$MEMORY")
if [[ "$SHARED_MEMORY" = "1" ]]; then
    QEMU_MEMORY_ARGS=(
        -object "memory-backend-memfd,id=fscmem,size=${MEMORY}M,share=on"
        -machine "memory-backend=fscmem"
        -m "$MEMORY"
    )
fi

QEMU_EXTRA_ARGS=()
# QEMU_EXTRA="...": extra QEMU arguments (word-split), e.g. -fw_cfg knobs
if [[ -n "${QEMU_EXTRA:-}" ]]; then
    QEMU_EXTRA_ARGS+=($QEMU_EXTRA)
fi
if [[ -n "$ICOUNT" ]]; then
    QEMU_EXTRA_ARGS+=(-icount "$ICOUNT")
fi
if [[ -n "$QEMU_RTC" ]]; then
    QEMU_EXTRA_ARGS+=(-rtc "$QEMU_RTC")
fi
if [[ -n "$QEMU_CPU" ]]; then
    QEMU_EXTRA_ARGS+=(-cpu "$QEMU_CPU")
fi
if [[ "$MACHINE" = "q35" ]]; then
    QEMU_EXTRA_ARGS+=(-machine q35 -global q35-pcihost.pci-hole64-size=64G)
fi
if [[ "$GPU_BEHIND_RP" = 1 ]]; then
    QEMU_EXTRA_ARGS+=(-device "pcie-root-port,id=rp0,bus=pcie.0,chassis=1,slot=1,addr=$RP_ADDR")
fi
if [[ -n "${FW_CFG:-}" ]]; then
    IFS=';' read -ra fw_items <<<"$FW_CFG"
    for fw_item in "${fw_items[@]}"; do QEMU_EXTRA_ARGS+=(-fw_cfg "$fw_item"); done
fi

# Host-wide VM run slot: wait here (before any timer starts) until one of the
# shared slots is free; held until this shell exits.  `tools/build/b status --vm`.
vm_mem="$MEMORY"
if (( VM_LMEM_TOUCH > 0 )); then vm_mem=$(( MEMORY + VM_LMEM_TOUCH )); fi
if [[ -x "$ROOT/tools/build/b" ]]; then "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --mem "$vm_mem" --max "$TIMEOUT" --tag "run_fake_gpu_vfio_user $WORKDIR" || true; fi
if [[ "$BACKEND_MODE" = "inqemu" ]]; then
    QEMU_BIN="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
    MODEL_SO="${MODEL_SO:-$ROOT/models/gpu/Native/bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so}"
    if [[ ! -r "$MODEL_SO" ]]; then
        echo "BACKEND_MODE=inqemu: no model .so at $MODEL_SO (set MODEL_SO)" >&2
        exit 2
    fi
    MODEL_ARGV=()
    skip=0
    for a in "${BACKEND_ARGS[@]}"; do
        if [[ $skip = 1 ]]; then skip=0; continue; fi
        if [[ "$a" = "--socket" ]]; then skip=1; continue; fi
        MODEL_ARGV+=("$a")
    done
    # An iGPU stays at 00:02.0 by default; a discrete GPU uses the root port.
    DEVICE_JSON=$(python3 -I -c '
import json, sys
d = {"driver": "fsc-intel-gpu", "model": sys.argv[1], "args": sys.argv[2], "romfile": ""}
if sys.argv[4] == "1": d.update(bus="rp0", addr="00.0", express="on")
elif sys.argv[3]: d["addr"] = sys.argv[3]
print(json.dumps(d))' "$MODEL_SO" "${MODEL_ARGV[*]}" "${GPU_ADDR-02.0}" "$GPU_BEHIND_RP")
    BACKEND_PID=
else
    QEMU_BIN="${QEMU_BIN:-qemu-system-x86_64}"
    GPU_ADDR="${GPU_ADDR-02.0}"
    DEVICE_JSON='{"driver":"vfio-user-pci","socket":{"path":"'"$SOCK"'","type":"unix"},"x-pci-vendor-id":'"$VENDOR_DEC"',"x-pci-device-id":'"$DEVICE_DEC"',"x-pci-class-code":'"$CLASS_DEC"',"romfile":""'"${GPU_ADDR:+,\"addr\":\"$GPU_ADDR\"}"'}'
    if [[ -n "$BACKEND_CMD" ]]; then
        # shellcheck disable=SC2086
        $BACKEND_CMD "${BACKEND_ARGS[@]}" >"$BACKEND_LOG" 2>&1 &
    else
        python3 scripts/fake_gpu_vfio_user.py "${BACKEND_ARGS[@]}" >"$BACKEND_LOG" 2>&1 &
    fi
    BACKEND_PID=$!
    for _ in {1..100}; do
        if [[ -S "$SOCK" ]]; then
            break
        fi
        sleep 0.05
    done
fi

QEMU_CMD=(
    "$QEMU_BIN" "${QEMU_EXTRA_ARGS[@]}"
    # 64-bit BARs land above 4G (OVMF: 0xc0_0000_0000), like real Intel
    # GTTMMADR/GMADR; QEMU's default pci-hole64 advertises that window in ACPI.
    -drive if=pflash,format=raw,readonly=on,file="$OVMF"
    -drive format=raw,file=fat:rw:"$ESP"
    -device "$DEVICE_JSON"
    -smp "$SMP"
    "${QEMU_MEMORY_ARGS[@]}"
    -vga none
    -net none
    -nographic
    -serial mon:stdio
    -no-reboot
)
# DONE_RE=ERE: stop QEMU (SIGTERM: the model still dumps state and logs its
# PASS/FAIL line) DONE_GRACE (2) s after the serial log matches it; TIMEOUT
# is then only a backstop.  E.g. '\[RBT\] dispatch|KERNEL PANIC'.
QEMU_CMD+=(-pidfile "$WORKDIR/qemu.pid")
rm -f "$WORKDIR/qemu.pid"
WATCH_PID=
if [[ -n "${DONE_RE:-}" ]]; then
    (
        while sleep 0.25; do
            if grep -aEq -- "$DONE_RE" "$LOG" 2>/dev/null; then
                sleep "${DONE_GRACE:-2}"
                echo "[run] DONE_RE matched: stopping QEMU early" >>"$WORKDIR/early-stop.txt"
                kill -TERM "$(cat "$WORKDIR/qemu.pid" 2>/dev/null)" 2>/dev/null
                exit 0
            fi
        done
    ) &
    WATCH_PID=$!
fi
printf '%q ' "${QEMU_CMD[@]}" >"$WORKDIR/qemu-cmdline.txt"

set +e
if [[ "$BACKEND_MODE" = "inqemu" ]]; then
    timeout "${TIMEOUT}s" "${QEMU_CMD[@]}" 2>"$BACKEND_LOG" | tee "$LOG"
    QEMU_RC=${PIPESTATUS[0]}
    # timeout (124) is the normal end of a run: the OS never powers off.
    BACKEND_RC=0
    if grep -q '\[vfio-fakegpu\] FAIL' "$BACKEND_LOG" 2>/dev/null; then BACKEND_RC=1; fi
else
    timeout "${TIMEOUT}s" "${QEMU_CMD[@]}" 2>&1 | tee "$LOG"
    QEMU_RC=${PIPESTATUS[0]}
    wait "$BACKEND_PID"
    BACKEND_RC=$?
fi
set -e

if [[ -n "$WATCH_PID" ]]; then kill "$WATCH_PID" 2>/dev/null || true; fi
echo "--- backend ($BACKEND_MODE) ---"
cat "$BACKEND_LOG" 2>/dev/null || true
echo "--- host proof ---"
cat "$PROOF" 2>/dev/null || true
if [[ -f "$PPM" ]]; then
    echo "ppm=$PPM"
fi
echo "--- qemu rc=$QEMU_RC backend rc=$BACKEND_RC ---"

if [[ "$BACKEND_RC" -ne 0 ]]; then
    exit "$BACKEND_RC"
fi
