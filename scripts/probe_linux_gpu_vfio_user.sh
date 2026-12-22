#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
KVER="${KVER:-6.17.0-22-generic}"
DRIVER="${DRIVER:-i915}"
VENDOR="${VENDOR:-0x8086}"
DEVICE="${DEVICE:-0x4680}"
CLASS="${CLASS:-0x030000}"
MODULE_ARGS="${MODULE_ARGS:-}"
KERNEL_APPEND="${KERNEL_APPEND:-}"
I915_ACK_FORCEWAKE="${I915_ACK_FORCEWAKE:-0}"
I915_VIRTUAL_EDP="${I915_VIRTUAL_EDP:-0}"
I915_SCANOUT_SNIFF="${I915_SCANOUT_SNIFF:-0}"
AMDGPU_POLARIS_SHIM="${AMDGPU_POLARIS_SHIM:-0}"
AMDGPU_VRAM_MB="${AMDGPU_VRAM_MB:-16}"
PCI_MSI_CAP="${PCI_MSI_CAP:-0}"
IRQ_INTX_COUNT="${IRQ_INTX_COUNT:-0}"
IRQ_MSI_COUNT="${IRQ_MSI_COUNT:-0}"
TRACE_LIMIT="${TRACE_LIMIT:-1024}"
TIMEOUT="${TIMEOUT:-35}"
source "$ROOT/scripts/timescale.sh"
ts_scale TIMEOUT
MEMORY="${MEMORY:-768}"
SHARED_MEMORY="${SHARED_MEMORY:-0}"
WRITE_FB0="${WRITE_FB0:-0}"
DUMP_FB_INFO="${DUMP_FB_INFO:-0}"
FORCE_FB_MODE="${FORCE_FB_MODE:-0}"
KMS_PROBE="${KMS_PROBE:-0}"
DUMP_DMESG="${DUMP_DMESG:-1}"
BAR0_SIZE="${BAR0_SIZE:-0x1000000}"
BAR1_SIZE="${BAR1_SIZE:-0}"
BAR2_SIZE="${BAR2_SIZE:-0}"
BAR3_SIZE="${BAR3_SIZE:-0}"
BAR4_SIZE="${BAR4_SIZE:-0}"
BAR5_SIZE="${BAR5_SIZE:-0}"
ROM_FILE="${ROM_FILE:-}"
ROMBAR="${ROMBAR:-0}"
MAKE_AMD_ATOM_ROM="${MAKE_AMD_ATOM_ROM:-0}"
COPY_FIRMWARE="${COPY_FIRMWARE:-1}"
FIRMWARE_FILTER="${FIRMWARE_FILTER:-}"
# Harness hooks (all default-off):
#   WORKDIR      directory every run file goes under (socket, initrd, kernel
#                copy, logs, rom); default $ROOT/models/gpu/runs/probe
#   BACKEND_CMD  backend executable to run instead of the python backend; it
#                receives the identical argument list (word-split on spaces)
#   TRACE_JSONL  passed through as --trace-jsonl PATH (lossless event trace)
#   DMA_SNAPSHOT_DIR passed through as --dma-snapshot-dir DIR
WORKDIR="${WORKDIR:-$ROOT/models/gpu/runs/probe}"
#   KMS_HOLD      seconds drm_kms_probe holds its fb after SETCRTC (default 5)
#   PROBE_PRE_KMS_DIR   optional guest payload directory; /bin/sh runs its
#                `run` script before starting the canonical KMS probe. Other
#                files in the directory are copied beside `run`.
#   HOLD_DISPLAY=1  drm_kms_probe holds the display forever (fd, fb and DRM
#                master stay open); init waits for its ready marker (at most
#                HOLD_WAIT s), then ends the VM with sysrq-b (immediate reset,
#                no device shutdown, so the scanout stays live for the
#                backend's final sample; QEMU -no-reboot exits)
#   DUMP_DMESG_END=1  dump the full dmesg between "[probe] dmesg-begin" /
#                "[probe] dmesg-end" right before "[probe] done"
#   BACKEND_MODE vfio-user (default: external backend process + vfio-user
#                socket) | inqemu (QEMU_BIN's built-in fsc-intel-gpu device
#                dlopens MODEL_SO; same flags minus --socket via args=; the
#                model's stderr -- i.e. QEMU's stderr -- becomes BACKEND_LOG)
#   QEMU_BIN     QEMU binary (default qemu-system-x86_64, or
#                models/gpu/qemu/prefix/bin/qemu-system-x86_64 when inqemu)
#   MODEL_SO     model .so for inqemu
#   INQEMU_ARGS_OVERRIDE  replace the model arg list (e.g. for the stub model)
#   ICOUNT       if set, passed as "-icount $ICOUNT" (TCG only), e.g. shift=auto
#   QEMU_ACCEL   if set, passed as "-accel $QEMU_ACCEL" (e.g. tcg)
#   SEED_STATE / DUMP_STATE  passed as --seed-state / --dump-state FILE
#   (The guest kernel always gets kho=off: its kexec-handover scratch
#   reservation otherwise takes 300-600 MB of the small guest RAM as CMA,
#   and unmovable allocations then OOM at random.)
#   BACKLIGHT_TEST=1  after the driver loads, write 25%/100%/50% to every
#                /sys/class/backlight device and log "[backlight] ..." lines
#   HOTPLUG_TEST=N  after the driver loads, print "[hotplug] ready" and for N
#                seconds log every DRM connector status/enabled change as
#                "[hotplug] t=TICK status ..." (5 ticks/s); the host drives the
#                cable meanwhile (model --ctl-file: unplug/plug/replug ...)
#   EXTRA_MODEL_ARGS  extra model/backend flags (word-split), e.g. "--stolen-mb 64"
#   HW_LINT=1    add --hw-lint;  FRAME_DUMP_DIR=DIR  add --frame-dump-dir DIR
#                With --stolen-mb N and no --stolen-base, inqemu mode adds
#                --stolen-base = top of below-4G RAM - N MiB (QEMU's device then
#                reserves it in e820; on pc: low RAM = MEMORY if < 3584 MiB,
#                else 3072 MiB).  STOLEN_MEMMAP=1 (default only in vfio-user
#                mode, which has no e820 reservation) appends
#                "memmap=NM\$0x20000000" to KERNEL_APPEND instead.
#   QEMU_RTC     if set, passed as "-rtc $QEMU_RTC" (e.g. base=2026-01-01T00:00:00,clock=vm)
#   REPRODUCIBLE_INITRD=1  byte-identical initrd across runs (sorted cpio,
#                mtime 0, gzip -n); needed for deterministic icount runs
#   MACHINE      pc (default; SeaBIOS) | q35 (q35 + 64G 64-bit PCI hole +
#                OVMF; the kernel/initrd/cmdline still come via -kernel/fw_cfg,
#                which OVMF boots through the kernel's EFI stub)
#   OVMF_FD      firmware for MACHINE=q35 (default /usr/share/ovmf/OVMF.fd)
#   EXTRA_QEMU_ARGS  extra QEMU arguments (word-split), appended last
#   PLATFORM     dg2: discrete GPU topology (implies MACHINE=q35 + GPU_BEHIND_RP=1,
#                inqemu only) and --platform dg2; LMEM_GB=N adds --lmem-gb N;
#                LMEM_SWEEP=1 reserves LMEM_GB GiB (else 256 MiB) of LMEM touch
#                in the VM slot's memory budget
#   GPU_BEHIND_RP 1: put the GPU at 01:00.0 behind a pcie-root-port (at GPU_ADDR's
#                slot, default 1c.0) instead of on the root bus
#   GPU_ADDR     PCI address of the GPU (default 02.0, like a real Intel iGPU;
#                "" = let QEMU pick).  The device also gets romfile="" (no
#                expansion ROM BAR, like a real iGPU) unless ROM_FILE is set.
KMS_HOLD="${KMS_HOLD:-5}"
BACKEND_MODE="${BACKEND_MODE:-vfio-user}"
ICOUNT="${ICOUNT:-}"
MACHINE="${MACHINE:-pc}"
source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF / firmware / modules (b run)
EXTRA_QEMU_ARGS="${EXTRA_QEMU_ARGS:-}"
PLATFORM="${PLATFORM:-}"
GPU_BEHIND_RP="${GPU_BEHIND_RP:-0}"
VM_LMEM_TOUCH=0
if [[ "$PLATFORM" = dg2 ]]; then
    MACHINE=q35; GPU_BEHIND_RP=1
    VM_LMEM_TOUCH=256
    [[ "${LMEM_SWEEP:-0}" = 1 && -n "${LMEM_GB:-}" ]] && VM_LMEM_TOUCH=$(( LMEM_GB * 1024 ))
fi
if [[ "$GPU_BEHIND_RP" = 1 ]]; then
    MACHINE=q35
    RP_ADDR="${GPU_ADDR:-1c.0}"; [[ "$RP_ADDR" = 02.0 ]] && RP_ADDR=1c.0
    GPU_ADDR=""
fi
GPU_ADDR="${GPU_ADDR-02.0}"
case "$MACHINE" in pc|q35) ;; *) echo "MACHINE must be pc or q35, got '$MACHINE'" >&2; exit 2 ;; esac
QEMU_ACCEL="${QEMU_ACCEL:-}"
SEED_STATE="${SEED_STATE:-}"
BACKLIGHT_TEST="${BACKLIGHT_TEST:-}"
HOTPLUG_TEST="${HOTPLUG_TEST:-}"
DUMP_STATE="${DUMP_STATE:-}"
INQEMU_ARGS_OVERRIDE="${INQEMU_ARGS_OVERRIDE:-}"
QEMU_RTC="${QEMU_RTC:-}"
EXTRA_MODEL_ARGS="${EXTRA_MODEL_ARGS:-}"
if [[ "$PLATFORM" = dg2 ]]; then
    EXTRA_MODEL_ARGS="$EXTRA_MODEL_ARGS --platform dg2${LMEM_GB:+ --lmem-gb $LMEM_GB}"
fi
HW_LINT="${HW_LINT:-0}"
FRAME_DUMP_DIR="${FRAME_DUMP_DIR:-}"
if [[ "$BACKEND_MODE" = "inqemu" ]]; then
    STOLEN_MEMMAP="${STOLEN_MEMMAP:-0}"
else
    STOLEN_MEMMAP="${STOLEN_MEMMAP:-1}"
fi
# A stolen-backed seed (its firmware framebuffer lives in DSM) carries its
# stolen size: apply it, so the base below follows this guest's low RAM
# (the model rebases the seed's PTEs onto that base).
if [[ -n "$SEED_STATE" && ! " $EXTRA_MODEL_ARGS " =~ \ --stolen-mb ]]; then
    seed_stolen_mb=$(python3 -I -c 'import json,sys; print(json.load(open(sys.argv[1])).get("stolen", {}).get("mb", ""))' "$SEED_STATE" 2>/dev/null)
    [[ -n "$seed_stolen_mb" ]] && EXTRA_MODEL_ARGS="$EXTRA_MODEL_ARGS --stolen-mb $seed_stolen_mb"
fi
# Laptop (ADL-P, TGL, RPL-P) firmware always reserves stolen memory: the model defaults to
# 128 MiB (Core Options.fs).  Make it explicit so the base below follows
# this guest's low RAM instead of the model's fixed default (0x20000000).
if [[ " $EXTRA_MODEL_ARGS " =~ \ --platform[\ =]+(adl-p|tgl|rpl-p)\  && ! " $EXTRA_MODEL_ARGS " =~ \ --stolen-mb ]]; then
    EXTRA_MODEL_ARGS="$EXTRA_MODEL_ARGS --stolen-mb 128"
fi
if [[ " $EXTRA_MODEL_ARGS " =~ \ --stolen-mb[\ =]+([0-9]+) ]]; then
    STOLEN_MB="${BASH_REMATCH[1]}"
    if [[ "$STOLEN_MEMMAP" = "1" ]]; then
        # Keep KASLR / the page allocator out of the model's default stolen
        # base when nothing reserves it in e820.
        KERNEL_APPEND="$KERNEL_APPEND memmap=${STOLEN_MB}M\$0x20000000"
    fi
    if [[ "$BACKEND_MODE" = "inqemu" && ! " $EXTRA_MODEL_ARGS " =~ \ --stolen-base\  ]]; then
        # Real Intel platforms put DSM right below TOLUD: top of low RAM.
        mem_mb="${MEMORY%[Mm]}"
        [[ "$MEMORY" =~ ^([0-9]+)[Gg]$ ]] && mem_mb=$(( BASH_REMATCH[1] * 1024 ))
        low_mb=$mem_mb
        if [[ "$MACHINE" = "q35" ]]; then
            (( mem_mb >= 2816 )) && low_mb=2048   # q35: lowmem 2G once RAM >= 0xb0000000
        else
            (( mem_mb >= 3584 )) && low_mb=3072   # pc machine: gigabyte-aligned 3G split
        fi
        EXTRA_MODEL_ARGS="$EXTRA_MODEL_ARGS --stolen-base $(printf '0x%x' $(( (low_mb - STOLEN_MB) * 1024 * 1024 )))"
    fi
fi
REPRODUCIBLE_INITRD="${REPRODUCIBLE_INITRD:-0}"
if [[ "$BACKEND_MODE" = "inqemu" ]]; then
    QEMU_BIN="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
    if [[ -z "${MODEL_SO:-}" ]]; then
        # Track N's published NativeAOT model first.
        for cand in "$ROOT/models/gpu/Native/bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so" \
                    "$ROOT/models/gpu/Native/out/libfakegpu_model.so" \
                    "$ROOT/models/gpu/Native/out/libfakegpu.so"; do
            if [[ -r "$cand" ]]; then MODEL_SO="$cand"; break; fi
        done
    fi
    if [[ ! -x "$QEMU_BIN" ]]; then
        mkdir -p "$WORKDIR"
        echo "BACKEND_MODE=inqemu: QEMU binary missing: $QEMU_BIN (models/gpu/qemu/build.sh)" | tee -a "$WORKDIR/backend.log" >&2
        exit 3
    fi
    if [[ -z "${MODEL_SO:-}" || ! -r "$MODEL_SO" ]]; then
        echo "BACKEND_MODE=inqemu: no model .so (set MODEL_SO)" >&2
        exit 2
    fi
else
    QEMU_BIN="${QEMU_BIN:-qemu-system-x86_64}"
fi
HOLD_DISPLAY="${HOLD_DISPLAY:-0}"
HOLD_WAIT="${HOLD_WAIT:-600}"
DUMP_DMESG_END="${DUMP_DMESG_END:-0}"
if [[ "$HOLD_DISPLAY" = "1" ]]; then
    KMS_HOLD=-1
fi
BACKEND_CMD="${BACKEND_CMD:-}"
TRACE_JSONL="${TRACE_JSONL:-}"
DMA_SNAPSHOT_DIR="${DMA_SNAPSHOT_DIR:-}"

mkdir -p "$WORKDIR"
WORKDIR="$(cd "$WORKDIR" && pwd)"
SOCK="$(sock_dir "$WORKDIR")/vfio.sock"   # 108-byte socket path limit
WORK="$WORKDIR/initrd"
INITRD="$WORKDIR/initrd.cpio.gz"
VMLINUX="$WORKDIR/vmlinuz-$KVER"
QEMU_LOG="$WORKDIR/qemu.log"
BACKEND_LOG="$WORKDIR/backend.log"
ROM_DIR="$WORKDIR"
VENDOR_DEC=$((VENDOR))
DEVICE_DEC=$((DEVICE))
CLASS_DEC=$((CLASS))

cd "$ROOT"

if [[ ! -r "$VMLINUX" ]]; then
    sudo cp "/boot/vmlinuz-$KVER" "$VMLINUX"
    sudo chown "$(id -u):$(id -g)" "$VMLINUX"
fi

rm -rf "$WORK"
mkdir -p "$WORK/bin" "$WORK/dev" "$WORK/proc" "$WORK/sys" "$WORK/tmp" "$WORK/mods" "$WORK/lib/firmware"
cp /usr/bin/busybox "$WORK/bin/busybox"
ln -s busybox "$WORK/bin/sh"
if [[ -n "${PROBE_PRE_KMS_DIR:-}" ]]; then
    [[ -f "$PROBE_PRE_KMS_DIR/run" ]] || { echo "missing PROBE_PRE_KMS_DIR/run" >&2; exit 2; }
    cp -a -- "$PROBE_PRE_KMS_DIR" "$WORK/probe-pre-kms"
fi
if [[ "$KMS_PROBE" = "1" ]]; then
    gcc -O2 -Wall -Wextra -static -I/usr/include \
        -o "$WORK/bin/drm_kms_probe" scripts/drm_kms_probe.c
fi

mapfile -t MODULE_PATHS < <(modprobe --show-depends -S "$KVER" "$DRIVER" | awk '/^insmod / {print $2}')
if [[ "${#MODULE_PATHS[@]}" -eq 0 ]]; then
    echo "no module dependency list for $DRIVER on $KVER" >&2
    exit 1
fi

INIT_LINES=()
for module_path in "${MODULE_PATHS[@]}"; do
    base="$(basename "$module_path")"
    cp "$module_path" "$WORK/mods/$base"
    if [[ "$COPY_FIRMWARE" = "1" ]]; then
        while IFS= read -r firmware; do
            [[ -n "$firmware" ]] || continue
            if [[ -n "$FIRMWARE_FILTER" && ! "$firmware" =~ $FIRMWARE_FILTER ]]; then
                continue
            fi
            src="$FW_DIR/$firmware"
            dst="$WORK/lib/firmware/$firmware"
            mkdir -p "$(dirname "$dst")"
            if [[ -r "$src" ]]; then
                cp -L "$src" "$dst"
            elif [[ -r "$src.zst" ]]; then
                if command -v zstd >/dev/null 2>&1; then
                    zstd -dqf -c "$src.zst" >"$dst"
                else
                    cp -L "$src.zst" "$dst.zst"
                fi
            fi
        done < <(modinfo -F firmware "$module_path" 2>/dev/null || true)
    fi
    if [[ -n "$MODULE_ARGS" && ( "$base" = "$DRIVER.ko" || "$base" = "$DRIVER.ko."* ) ]]; then
        INIT_LINES+=("insmod /mods/$base $MODULE_ARGS || true")
    else
        INIT_LINES+=("insmod /mods/$base || true")
    fi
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
$( [ -n "$HOTPLUG_TEST" ] && echo "hp_n=$(( HOTPLUG_TEST * 5 ))" && cat <<'EOB'
# HOTPLUG_TEST=N: watch the DRM connectors for N seconds (the host drives
# the cable through the model's ctl channel once it sees "[hotplug] ready").
echo "[hotplug] ready"
hp_prev=
hp_i=0
while [ "$hp_i" -lt "$hp_n" ]; do
    hp_s=
    for c in /sys/class/drm/card*-*; do
        [ -e "$c/status" ] || continue
        hp_s="$hp_s $(basename $c | sed 's/^card[0-9]*-//')=$(cat $c/status)/$(cat $c/enabled)"
    done
    if [ "$hp_s" != "$hp_prev" ]; then echo "[hotplug] t=$hp_i status$hp_s"; hp_prev="$hp_s"; fi
    hp_i=$((hp_i + 1))
    sleep 0.2
done
echo "[hotplug] done"
EOB
)
$( [ "$BACKLIGHT_TEST" = "1" ] && cat <<'EOB'
# BACKLIGHT_TEST=1: exercise every /sys/class/backlight device (25%, 100%,
# 50% of max); the harness checks the model's PWM duty log follows.
for b in /sys/class/backlight/*; do
    [ -e "$b/brightness" ] || continue
    max=$(cat $b/max_brightness)
    echo "[backlight] $(basename $b) type=$(cat $b/type) max=$max brightness=$(cat $b/brightness) actual=$(cat $b/actual_brightness)"
    for pct in 25 100 50; do
        v=$((max * pct / 100))
        echo $v > $b/brightness
        sleep 1
        echo "[backlight] set $pct% -> brightness=$(cat $b/brightness) actual=$(cat $b/actual_brightness)"
    done
done
echo "[backlight] devices: $(ls /sys/class/backlight 2>/dev/null | tr '\n' ' ')"
EOB
)
echo "[probe] drm nodes:"
ls -l /dev/dri 2>/dev/null || true
echo "[probe] fb nodes:"
ls -l /dev/fb* 2>/dev/null || true
if [ "$FORCE_FB_MODE" = "1" ]; then
    if [ -e /dev/fb0 ]; then
        mode=\$(head -n 1 /sys/class/graphics/fb0/modes 2>/dev/null || true)
        if [ -n "\$mode" ]; then
            echo "[probe] forcing fb0 mode \$mode"
            echo "\$mode" >/sys/class/graphics/fb0/mode 2>/dev/null || true
        fi
        echo 0 >/sys/class/graphics/fb0/blank 2>/dev/null || true
        sleep 1
    fi
fi
$( [ -n "${PROBE_PRE_KMS_DIR:-}" ] && cat <<'EOB'
if ! /bin/sh /probe-pre-kms/run; then
    echo "[probe] pre-kms hook failed"
    echo b >/proc/sysrq-trigger
    exit 1
fi
EOB
)
if [ "$KMS_PROBE" = "1" ]; then
    if [ -x /bin/drm_kms_probe ] && [ -e /dev/dri/card0 ]; then
        echo "[probe] starting kms probe"
        # Short hold (5 s) — long enough for the page-flip event to be
        # delivered, short enough that the script can wait synchronously
        # before powering off.
        /bin/drm_kms_probe /dev/dri/card0 $KMS_HOLD &
        KMS_PID=\$!
    else
        echo "[probe] no kms probe target"
        KMS_PID=
    fi
fi
if [ "$DUMP_FB_INFO" = "1" ]; then
    if [ -e /dev/fb0 ]; then
        echo "[probe] fb0 sysfs:"
        for f in /sys/class/graphics/fb0/name /sys/class/graphics/fb0/bits_per_pixel /sys/class/graphics/fb0/stride /sys/class/graphics/fb0/virtual_size /sys/class/graphics/fb0/mode /sys/class/graphics/fb0/modes; do
            if [ -r "\$f" ]; then
                echo "[probe] \$(basename "\$f")=\$(cat "\$f" 2>/dev/null)"
            fi
        done
    fi
    mount -t debugfs debugfs /sys/kernel/debug 2>/dev/null || true
    if [ -d /sys/kernel/debug/dri/0 ]; then
        echo "[probe] dri debugfs files:"
        ls /sys/kernel/debug/dri/0 2>/dev/null || true
        for f in /sys/kernel/debug/dri/0/state /sys/kernel/debug/dri/0/i915_display_info /sys/kernel/debug/dri/0/i915_gem_framebuffer /sys/kernel/debug/dri/0/framebuffer /sys/kernel/debug/dri/0/i915_gem_objects /sys/kernel/debug/dri/0/i915_gem_gtt; do
            if [ -r "\$f" ]; then
                echo "[probe] debug \$(basename "\$f"):"
                head -n 120 "\$f" 2>/dev/null || true
            fi
        done
    fi
fi
if [ "$WRITE_FB0" = "1" ]; then
    if [ -e /dev/fb0 ]; then
        echo "[probe] writing /dev/fb0 signature"
        { printf 'FSC-I915-FB0-'; printf 'PROBE-20260511\n'; } >/dev/fb0 || true
        if { printf 'FSC-I915-FB0-'; printf 'PAGE1-20260511\n'; } | dd of=/dev/fb0 bs=4096 seek=1 conv=notrunc 2>/dev/null; then
            echo "[probe] fb0 page1 signature write ok"
        else
            echo "[probe] fb0 page1 signature write failed"
        fi
        if [ "$DUMP_FB_INFO" = "1" ]; then
            echo "[probe] fb0 readback:"
            dd if=/dev/fb0 bs=64 count=1 2>/dev/null | hexdump -C || true
            echo "[probe] fb0 page1 readback:"
            dd if=/dev/fb0 bs=4096 skip=1 count=1 2>/dev/null | head -c 64 | hexdump -C || true
        fi
    else
        echo "[probe] no /dev/fb0"
    fi
fi
if [ "$DUMP_DMESG" = "1" ]; then
    echo "[probe] dmesg:"
    dmesg
else
    echo "[probe] dmesg: skipped"
fi
# Wait for the backgrounded kms_probe to finish (it does SETCRTC, optional
# page flip, and a short hold) before powering off; otherwise its output
# gets cut by the kernel poweroff.
if [ "$HOLD_DISPLAY" = "1" ] && [ -n "\$KMS_PID" ]; then
    n=0
    while [ ! -e /kms_ready ] && kill -0 "\$KMS_PID" 2>/dev/null && [ "\$n" -lt $HOLD_WAIT ]; do
        sleep 1
        n=\$((n + 1))
    done
    if [ -e /kms_ready ]; then
        echo "[probe] kms ready: \$(cat /kms_ready) after \${n}s"
    else
        echo "[probe] kms not ready after \${n}s"
    fi
elif [ -n "\$KMS_PID" ]; then
    wait "\$KMS_PID" 2>/dev/null || true
fi
if [ "$DUMP_DMESG_END" = "1" ]; then
    echo "[probe] dmesg-begin"
    dmesg
    echo "[probe] dmesg-end"
fi
echo "[probe] done"
sleep 1
if [ "$HOLD_DISPLAY" = "1" ]; then
    echo b >/proc/sysrq-trigger
fi
echo o >/proc/sysrq-trigger
sleep 10
EOF_INIT
chmod +x "$WORK/init"

if [[ "$REPRODUCIBLE_INITRD" = "1" ]]; then
    (
        cd "$WORK"
        find . -exec touch -h -d @0 {} +
        find . -print0 | LC_ALL=C sort -z |
            cpio --null -o --format=newc --reproducible --owner=0:0 2>/dev/null | gzip -9 -n >"$INITRD"
    )
else
(
    cd "$WORK"
    find . -print0 | cpio --null -ov --format=newc 2>/dev/null | gzip -9 >"$INITRD"
)
fi

rm -f "$SOCK" "$QEMU_LOG" "$BACKEND_LOG"
if [[ "$MAKE_AMD_ATOM_ROM" = "1" ]]; then
    ROM_FILE="$ROM_DIR/fsc-amd-atom-$DEVICE.rom"
    python3 scripts/make_amd_atom_rom.py "$ROM_FILE" --vendor "$VENDOR" --device "$DEVICE"
    ROMBAR=1
fi

json_escape() {
    local value="$1"
    value="${value//\\/\\\\}"
    value="${value//\"/\\\"}"
    printf '%s' "$value"
}

DEVICE_JSON=$(printf '{"driver":"vfio-user-pci","socket":{"path":"%s","type":"unix"},"x-pci-vendor-id":%d,"x-pci-device-id":%d,"x-pci-class-code":%d,"rombar":%d' \
    "$(json_escape "$SOCK")" "$VENDOR_DEC" "$DEVICE_DEC" "$CLASS_DEC" "$ROMBAR")
if [[ -n "$ROM_FILE" ]]; then
    DEVICE_JSON="${DEVICE_JSON},\"romfile\":\"$(json_escape "$ROM_FILE")\""
else
    DEVICE_JSON="${DEVICE_JSON},\"romfile\":\"\""
fi
if [[ -n "$GPU_ADDR" ]]; then
    DEVICE_JSON="${DEVICE_JSON},\"addr\":\"$GPU_ADDR\""
fi
DEVICE_JSON="${DEVICE_JSON}}"

BACKEND_ARGS=(
    --socket "$SOCK" \
    --width 320 \
    --height 200 \
    --size "$BAR0_SIZE" \
    --bar1-size "$BAR1_SIZE" \
    --bar2-size "$BAR2_SIZE" \
    --bar3-size "$BAR3_SIZE" \
    --bar4-size "$BAR4_SIZE" \
    --bar5-size "$BAR5_SIZE" \
    --timeout "$TIMEOUT" \
    --vendor "$VENDOR" \
    --device "$DEVICE" \
    --trace-access \
    --trace-bar-all \
    --probe-no-fb \
    --trace-limit "$TRACE_LIMIT"
)
if [[ "$I915_ACK_FORCEWAKE" = "1" ]]; then
    BACKEND_ARGS+=(--i915-ack-forcewake)
fi
if [[ "$I915_VIRTUAL_EDP" = "1" ]]; then
    BACKEND_ARGS+=(--i915-virtual-edp)
fi
if [[ "$I915_SCANOUT_SNIFF" = "1" ]]; then
    BACKEND_ARGS+=(--i915-scanout-sniff)
fi
if [[ "$AMDGPU_POLARIS_SHIM" = "1" ]]; then
    BACKEND_ARGS+=(--amdgpu-polaris-shim --amdgpu-vram-mb "$AMDGPU_VRAM_MB")
fi
if [[ -n "${AMDGPU_DISPATCH_DUMP_DIR:-}" ]]; then
    BACKEND_ARGS+=(--amdgpu-dispatch-dump-dir "$AMDGPU_DISPATCH_DUMP_DIR")
fi
if [[ -n "${AMDGPU_SHADER_PEEK_BYTES:-}" ]]; then
    BACKEND_ARGS+=(--amdgpu-shader-peek-bytes "$AMDGPU_SHADER_PEEK_BYTES")
fi
if [[ "$PCI_MSI_CAP" = "1" ]]; then
    BACKEND_ARGS+=(--pci-msi-cap)
fi
if [[ "$IRQ_INTX_COUNT" != "0" ]]; then
    BACKEND_ARGS+=(--irq-intx-count "$IRQ_INTX_COUNT")
fi
if [[ "$IRQ_MSI_COUNT" != "0" ]]; then
    BACKEND_ARGS+=(--irq-msi-count "$IRQ_MSI_COUNT")
fi
if [[ -n "$TRACE_JSONL" ]]; then
    BACKEND_ARGS+=(--trace-jsonl "$TRACE_JSONL")
fi
if [[ -n "$DMA_SNAPSHOT_DIR" ]]; then
    BACKEND_ARGS+=(--dma-snapshot-dir "$DMA_SNAPSHOT_DIR")
fi
if [[ -n "$SEED_STATE" ]]; then
    BACKEND_ARGS+=(--seed-state "$SEED_STATE")
fi
if [[ "$HW_LINT" = "1" ]]; then
    BACKEND_ARGS+=(--hw-lint)
fi
if [[ -n "$FRAME_DUMP_DIR" ]]; then
    BACKEND_ARGS+=(--frame-dump-dir "$FRAME_DUMP_DIR")
fi
if [[ -n "$EXTRA_MODEL_ARGS" ]]; then
    # shellcheck disable=SC2206
    BACKEND_ARGS+=($EXTRA_MODEL_ARGS)
fi
if [[ -n "$DUMP_STATE" ]]; then
    BACKEND_ARGS+=(--dump-state "$DUMP_STATE")
fi
QEMU_EXTRA_ARGS=()
if [[ -n "$QEMU_ACCEL" ]]; then
    QEMU_EXTRA_ARGS+=(-accel "$QEMU_ACCEL")
fi
if [[ -n "$ICOUNT" ]]; then
    QEMU_EXTRA_ARGS+=(-icount "$ICOUNT")
fi
if [[ -n "$QEMU_RTC" ]]; then
    QEMU_EXTRA_ARGS+=(-rtc "$QEMU_RTC")
fi
if [[ "$MACHINE" = "q35" ]]; then
    [[ -r "$OVMF_FD" ]] || { echo "MACHINE=q35: OVMF firmware missing: $OVMF_FD" >&2; exit 3; }
    QEMU_EXTRA_ARGS+=(-machine q35 -global q35-pcihost.pci-hole64-size=64G -bios "$OVMF_FD")
fi
if [[ "$GPU_BEHIND_RP" = 1 ]]; then
    [[ "$BACKEND_MODE" = inqemu ]] || { echo "GPU_BEHIND_RP/PLATFORM=dg2 need BACKEND_MODE=inqemu" >&2; exit 2; }
    QEMU_EXTRA_ARGS+=(-device "pcie-root-port,id=rp0,bus=pcie.0,chassis=1,slot=1,addr=$RP_ADDR")
fi
if [[ "$BACKEND_MODE" = "inqemu" ]]; then
    # Same flags as the external backend, minus the vfio-user socket.
    MODEL_ARGV=()
    skip=0
    for a in "${BACKEND_ARGS[@]}"; do
        if [[ $skip = 1 ]]; then skip=0; continue; fi
        if [[ "$a" = "--socket" ]]; then skip=1; continue; fi
        MODEL_ARGV+=("$a")
    done
    MODEL_ARGSTR="${MODEL_ARGV[*]}"
    if [[ -n "$INQEMU_ARGS_OVERRIDE" ]]; then
        MODEL_ARGSTR="$INQEMU_ARGS_OVERRIDE"
    fi
    # Like a real iGPU: slot 00:02.0, no expansion ROM BAR.
    DEVICE_JSON=$(python3 -I -c '
import json, sys
d = {"driver": "fsc-intel-gpu", "model": sys.argv[1], "args": sys.argv[2], "romfile": ""}
if sys.argv[3]: d["addr"] = sys.argv[3]
if sys.argv[4] == "1": d.update(bus="rp0", addr="00.0", express="on")
print(json.dumps(d))' "$MODEL_SO" "$MODEL_ARGSTR" "$GPU_ADDR" "$GPU_BEHIND_RP")
    echo "$DEVICE_JSON" >"$WORKDIR/device.json"
fi

QEMU_MEMORY_ARGS=(-m "$MEMORY")
if [[ "$SHARED_MEMORY" = "1" ]]; then
    MEMORY_SIZE="$MEMORY"
    if [[ "$MEMORY_SIZE" =~ ^[0-9]+$ ]]; then
        MEMORY_SIZE="${MEMORY_SIZE}M"
    fi
    QEMU_MEMORY_ARGS=(
        -object "memory-backend-memfd,id=fscmem,size=$MEMORY_SIZE,share=on"
        -machine "memory-backend=fscmem"
        -m "$MEMORY"
    )
fi

# Host-wide VM run slot: wait here (before any timer starts) until one of the
# shared slots is free; held until this shell exits.  `tools/build/b status --vm`.
if [[ -x "$ROOT/tools/build/b" ]]; then "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --mem "$( [[ "$MEMORY" =~ ^[0-9]+$ ]] && echo $(( MEMORY + VM_LMEM_TOUCH )) || echo "$MEMORY" )" --max "$TIMEOUT" --tag "probe_linux $WORKDIR" || true; fi
if [[ "$BACKEND_MODE" = "inqemu" ]]; then
    BACKEND_PID=
else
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
    -kernel "$VMLINUX"
    -initrd "$INITRD"
    -append "console=ttyS0 earlycon=uart,io,0x3f8,115200 loglevel=8 panic=-1 rdinit=/init kho=off $KERNEL_APPEND"
    -device "$DEVICE_JSON"
    -smp 1
    "${QEMU_MEMORY_ARGS[@]}"
    -vga none
    -net none
    -nographic
    -serial mon:stdio
    -no-reboot
)
# shellcheck disable=SC2206
[[ -n "$EXTRA_QEMU_ARGS" ]] && QEMU_CMD+=($EXTRA_QEMU_ARGS)
printf '%q ' "${QEMU_CMD[@]}" >"$WORKDIR/qemu-cmdline.txt"
set +e
if [[ "$BACKEND_MODE" = "inqemu" ]]; then
    # model log lines ([vfio-fakegpu] ...) arrive on QEMU's stderr
    timeout "${TIMEOUT}s" "${QEMU_CMD[@]}" 2>"$BACKEND_LOG" | tee "$QEMU_LOG"
else
    timeout "${TIMEOUT}s" "${QEMU_CMD[@]}" 2>&1 | tee "$QEMU_LOG"
fi
QEMU_RC=${PIPESTATUS[0]}

if [[ -n "$BACKEND_PID" ]]; then
    wait "$BACKEND_PID"
    BACKEND_RC=$?
else
    BACKEND_RC=$QEMU_RC
fi
set -e

echo "--- linux probe backend ---"
cat "$BACKEND_LOG" 2>/dev/null || true
echo "--- linux probe logs ---"
echo "qemu_log=$QEMU_LOG"
echo "backend_log=$BACKEND_LOG"
echo "initrd=$INITRD"
echo "--- qemu rc=$QEMU_RC backend rc=$BACKEND_RC ---"
