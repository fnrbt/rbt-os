#!/usr/bin/env bash
set -euo pipefail

ROOT=/home/dave/Dev/fsc
# Track L copy: MACHINE (pc|q35), SMP, USB (kbd|kbd+disk|none), EXTRA_QEMU, GPU_ADDR
MACHINE="${MACHINE:-pc}"
SMP="${SMP:-1}"
USB="${USB:-none}"
GPU_ADDR="${GPU_ADDR:-02.0}"
EXTRA_QEMU="${EXTRA_QEMU:-}"
OVMF="/usr/share/OVMF/OVMF_CODE_4M.fd"
WORKDIR="${WORKDIR:-$ROOT/fakegpu/runs/fsc-vfio}"
mkdir -p "$WORKDIR"
EFI="$WORKDIR/fsc-fakegpu-vfio-BOOTX64.EFI"
ESP="$WORKDIR/fsc-fakegpu-vfio-esp"
SOCK="$WORKDIR/fsc-fakegpu-vfio.sock"
PROOF="$WORKDIR/fsc-fakegpu-vfio.proof"
PPM="$WORKDIR/fsc-fakegpu-vfio.ppm"
LOG="$WORKDIR/fsc-fakegpu-vfio-qemu.log"
BACKEND_LOG="$WORKDIR/fsc-fakegpu-vfio-backend.log"
REQUIRE_FLUSH="${REQUIRE_FLUSH:-0}"
# BACKEND_CMD: backend executable (empty = python3 scripts/fake_gpu_vfio_user.py),
#   e.g. BACKEND_CMD=fakegpu/Vfu/bin/Release/net10.0/FakeGpu.Vfu (same CLI flags).
# I915=1 (default): emulate the i915 register model (GGC, forcewake ack,
#   virtual eDP, GGTT/plane sniffing) with the flags run_linux_probe.sh uses.
# TRACE=1 (default): --trace-access --trace-bar-all, TRACE_LIMIT lines.
# SHARED_MEMORY=1 (default): memfd guest RAM so the backend can DMA-read it.
# SKIP_BUILD=1: reuse an existing $EFI.
BACKEND_CMD="${BACKEND_CMD:-}"
I915="${I915:-1}"
TRACE="${TRACE:-1}"
TRACE_LIMIT="${TRACE_LIMIT:-4000}"
SHARED_MEMORY="${SHARED_MEMORY:-1}"
SKIP_BUILD="${SKIP_BUILD:-0}"
# SEED_STATE=FILE: start the model from a saved device state (e.g. the GOP
#   handoff fakegpu/harness/reference/seed_gop_1024x768.json).
# DUMP_STATE=FILE: save the device state the OS leaves behind at exit.
# DMA_SNAPSHOT_DIR=DIR: dump GGTT-mapped guest pages + scanout at exit.
# BACKEND_MODE=vfio-user (default): external backend over a vfio-user socket.
# BACKEND_MODE=inqemu: QEMU_BIN (default fakegpu/qemu/prefix/bin/...) with the
#   built-in fsc-intel-gpu device dlopen()ing MODEL_SO; same model flags
#   (minus --socket) via args=.  Model log lines come from QEMU's stderr.
# ICOUNT=..., QEMU_RTC=...: passed as -icount / -rtc (reproducible runs, e.g.
#   ICOUNT=shift=1,sleep=off QEMU_RTC=base=2026-01-01T00:00:00,clock=vm).
#   inqemu default: ICOUNT=shift=1,sleep=off (ICOUNT=off disables).
# HW_LINT=1: model --hw-lint (HWLINT lines for programming real HW rejects).
# FRAME_DUMP_DIR=DIR [FRAME_DUMP_MAX=N]: model writes frame_<seq>_<pipe><plane>.png
#   for every latched flip.
# QEMU_CPU=...: -cpu model (e.g. max, to expose CLFLUSHOPT under TCG).
BACKEND_MODE="${BACKEND_MODE:-vfio-user}"
HW_LINT="${HW_LINT:-0}"
FRAME_DUMP_DIR="${FRAME_DUMP_DIR:-}"
FRAME_DUMP_MAX="${FRAME_DUMP_MAX:-}"
QEMU_CPU="${QEMU_CPU:-}"
# STOLEN_MB=N [STOLEN_BASE=addr]: model --stolen-mb/--stolen-base (real DSM;
#   seeded GOP framebuffer PTEs then point into stolen memory).  Default base:
#   top of below-4G RAM minus N MiB; MEMORY defaults to 640 with STOLEN_MB.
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
MEMORY_GIVEN="${MEMORY:-}"
MEMORY="${MEMORY:-256}"
VENDOR="${VENDOR:-0x8086}"
DEVICE="${DEVICE:-0x4680}"
VENDOR_DEC=$((VENDOR))
DEVICE_DEC=$((DEVICE))
CLASS_DEC=$((0x030000))

cd "$ROOT"

# FSC=/path/to/fsc: compiler executable (default: the repo's prebuilt
#   bin/Debug/net10.0/fsc; FSC=dotnet-run builds and runs fsc.fsproj instead).
FSC="${FSC:-$ROOT/bin/Debug/net10.0/fsc}"
OS_FILES=(
    os/base.fs os/pci.fs os/page.fs os/virtio.fs os/scsi.fs os/ipc.fs
    os/proc.fs os/gpu_drv.fs fakegpu/regs/intel_regs.fs os/font.fs os/gfx.fs
    os/gpu_virtio.fs os/gpu_intel.fs os/gpu_amd.fs
    os/net.fs os/udp.fs os/tcp.fs os/xhci.fs os/blk.fs os/fat32.fs os/jfs.fs
    os/vfs.fs os/vmx.fs os/ap.fs os/user_blobs.fs os/usermode.fs os/kernel.fs
)
if [[ "$SKIP_BUILD" != "1" ]]; then
    if [[ "$FSC" != "dotnet-run" ]]; then
        "$FSC" --emit-pe "$EFI" "${OS_FILES[@]}" >"$WORKDIR/fsc-build.log" 2>&1 \
            || { tail -30 "$WORKDIR/fsc-build.log"; exit 1; }
    else
        dotnet run --project fsc.fsproj -- --emit-pe "$EFI" "${OS_FILES[@]}" >"$WORKDIR/fsc-build.log" 2>&1 \
            || { tail -30 "$WORKDIR/fsc-build.log"; exit 1; }
    fi
    tail -1 "$WORKDIR/fsc-build.log"
fi

rm -rf "$ESP"
mkdir -p "$ESP/EFI/BOOT"
cp "$EFI" "$ESP/EFI/BOOT/BOOTX64.EFI"
rm -f "$SOCK" "$PROOF" "$PPM" "$LOG" "$BACKEND_LOG"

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
    # Same i915 flags/BAR sizes as fakegpu/harness/run_linux_probe.sh.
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
if [[ -n "$STOLEN_MB" ]]; then
    # Like real Intel: stolen memory sits at the top of below-4G RAM (the
    # device reserves it in e820, so OVMF marks it Reserved).  Default guest
    # RAM 640 MiB unless MEMORY was given; i440fx puts at most 3 GiB below 4G
    # when RAM exceeds 3.5 GiB, all of it otherwise.
    if [[ -z "$MEMORY_GIVEN" ]]; then MEMORY=640; fi
    if [[ -z "$STOLEN_BASE" ]]; then
        low=$MEMORY
        if (( MEMORY >= 3584 )); then low=3072; fi
        if [[ "$MACHINE" = "q35" ]] && (( MEMORY >= 2816 )); then low=2048; fi
        STOLEN_BASE=$(printf '0x%x' $(( (low - STOLEN_MB) << 20 )))
    fi
    BACKEND_ARGS+=(--stolen-mb "$STOLEN_MB" --stolen-base "$STOLEN_BASE")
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
if [[ -n "$ICOUNT" ]]; then
    QEMU_EXTRA_ARGS+=(-icount "$ICOUNT")
fi
if [[ -n "$QEMU_RTC" ]]; then
    QEMU_EXTRA_ARGS+=(-rtc "$QEMU_RTC")
fi
if [[ -n "$QEMU_CPU" ]]; then
    QEMU_EXTRA_ARGS+=(-cpu "$QEMU_CPU")
fi

if [[ "$BACKEND_MODE" = "inqemu" ]]; then
    QEMU_BIN="${QEMU_BIN:-$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64}"
    MODEL_SO="${MODEL_SO:-$ROOT/fakegpu/Native/bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so}"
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
    DEVICE_JSON=$(python3 -I -c 'import json,sys; d={"driver":"fsc-intel-gpu","model":sys.argv[1],"args":sys.argv[2]}
if sys.argv[3]: d["addr"]=sys.argv[3]
print(json.dumps(d))' \
        "$MODEL_SO" "${MODEL_ARGV[*]}" "$GPU_ADDR")
    BACKEND_PID=
else
    QEMU_BIN="${QEMU_BIN:-qemu-system-x86_64}"
    DEVICE_JSON='{"driver":"vfio-user-pci","socket":{"path":"'"$SOCK"'","type":"unix"},"x-pci-vendor-id":'"$VENDOR_DEC"',"x-pci-device-id":'"$DEVICE_DEC"',"x-pci-class-code":'"$CLASS_DEC"'}'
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

if [[ "$MACHINE" = "q35" ]]; then
    MACHINE_ARGS=(-M q35 -global q35-pcihost.pci-hole64-size=0)
else
    MACHINE_ARGS=(-global i440FX-pcihost.pci-hole64-size=0)
fi
# HOLE64=1: keep QEMU's 64-bit PCI hole, so OVMF puts 64-bit BARs above 4 GiB
# (as real Intel firmware does for the GPU's GTTMMADR/GMADR)
if [[ "${HOLE64:-0}" = "1" ]]; then
    if [[ "$MACHINE" = "q35" ]]; then MACHINE_ARGS=(-M q35); else MACHINE_ARGS=(); fi
fi
USB_ARGS=()
if [[ "$USB" != "none" ]]; then
    USB_ARGS+=(-device qemu-xhci,id=xhci,addr=14.0 -device usb-kbd,bus=xhci.0,id=ukbd0)
fi
if [[ "$USB" = "kbd+disk" ]]; then
    cp /home/dave/Dev/fsc/os/usb_disk.img "$WORKDIR/usb_disk.img"
    USB_ARGS+=(-drive file="$WORKDIR/usb_disk.img",if=none,id=usbdisk0,format=raw -device usb-storage,bus=xhci.0,drive=usbdisk0,id=udisk0)
fi
# shellcheck disable=SC2206
USB_ARGS+=($EXTRA_QEMU)
# USB_BOOT_IMG=img: no ESP disk; boot from that image as a USB stick on the xHCI
BOOT_ARGS=(-drive format=raw,file=fat:rw:"$ESP")
if [[ -n "${USB_BOOT_IMG:-}" ]]; then
    cp "$USB_BOOT_IMG" "$WORKDIR/usb_boot.img"
    BOOT_ARGS=(-drive file="$WORKDIR/usb_boot.img",if=none,id=usbboot,format=raw
               -device usb-storage,bus=xhci.0,drive=usbboot,bootindex=0)
fi
NOREBOOT_ARGS=(-no-reboot)
if [[ "${NOREBOOT:-1}" = "0" ]]; then NOREBOOT_ARGS=(); fi
QEMU_CMD=(
    "$QEMU_BIN" "${QEMU_EXTRA_ARGS[@]}"
    "${MACHINE_ARGS[@]}"
    -drive if=pflash,format=raw,readonly=on,file="$OVMF"
    -device "$DEVICE_JSON"
    "${USB_ARGS[@]}"
    "${BOOT_ARGS[@]}"
    -smp "$SMP"
    "${QEMU_MEMORY_ARGS[@]}"
    -vga none
    -net none
    -nographic
    -serial mon:stdio
    "${NOREBOOT_ARGS[@]}"
)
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
