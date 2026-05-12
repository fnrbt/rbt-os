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
MEMORY="${MEMORY:-768}"
SHARED_MEMORY="${SHARED_MEMORY:-0}"
WRITE_FB0="${WRITE_FB0:-0}"
DUMP_FB_INFO="${DUMP_FB_INFO:-0}"
FORCE_FB_MODE="${FORCE_FB_MODE:-0}"
KMS_PROBE="${KMS_PROBE:-0}"
AMDGPU_PROBE="${AMDGPU_PROBE:-0}"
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

# Allow callers (especially parallel worktrees) to namespace the temp paths.
PATH_PREFIX="${PATH_PREFIX:-fsc-linux-gpu}"
SOCK="${SOCK:-/tmp/${PATH_PREFIX}-vfio.sock}"
WORK="${WORK:-/tmp/${PATH_PREFIX}-initrd}"
INITRD="${INITRD:-/tmp/${PATH_PREFIX}-initrd.cpio.gz}"
VMLINUX="${VMLINUX:-/tmp/${PATH_PREFIX}-vmlinuz-$KVER}"
QEMU_LOG="${QEMU_LOG:-/tmp/${PATH_PREFIX}-qemu.log}"
BACKEND_LOG="${BACKEND_LOG:-/tmp/${PATH_PREFIX}-backend.log}"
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
if [[ "$KMS_PROBE" = "1" ]]; then
    gcc -O2 -Wall -Wextra -static -I/usr/include \
        -o "$WORK/bin/drm_kms_probe" scripts/drm_kms_probe.c
fi
if [[ "$AMDGPU_PROBE" = "1" ]]; then
    gcc -O2 -Wall -Wextra -static -I/usr/include \
        -o "$WORK/bin/drm_amdgpu_probe" scripts/drm_amdgpu_probe.c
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
            src="/lib/firmware/$firmware"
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
    if [[ "$base" = "$DRIVER.ko.zst" && -n "$MODULE_ARGS" ]]; then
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
if [ "$KMS_PROBE" = "1" ]; then
    if [ -x /bin/drm_kms_probe ] && [ -e /dev/dri/card0 ]; then
        echo "[probe] starting kms probe"
        /bin/drm_kms_probe /dev/dri/card0 60 &
        sleep 3
    else
        echo "[probe] no kms probe target"
    fi
fi
if [ "$AMDGPU_PROBE" = "1" ]; then
    if [ -x /bin/drm_amdgpu_probe ] && [ -e /dev/dri/card0 ]; then
        echo "[probe] starting amdgpu probe"
        /bin/drm_amdgpu_probe /dev/dri/card0 /dev/dri/renderD128
    else
        echo "[probe] no amdgpu probe target"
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
echo "[probe] done"
sleep 1
echo o >/proc/sysrq-trigger
sleep 10
EOF_INIT
chmod +x "$WORK/init"

(
    cd "$WORK"
    find . -print0 | cpio --null -ov --format=newc 2>/dev/null | gzip -9 >"$INITRD"
)

rm -f "$SOCK" "$QEMU_LOG" "$BACKEND_LOG"
if [[ "$MAKE_AMD_ATOM_ROM" = "1" ]]; then
    ROM_FILE="/tmp/fsc-amd-atom-$DEVICE.rom"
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

python3 scripts/fake_gpu_vfio_user.py "${BACKEND_ARGS[@]}" >"$BACKEND_LOG" 2>&1 &
BACKEND_PID=$!

for _ in {1..100}; do
    if [[ -S "$SOCK" ]]; then
        break
    fi
    sleep 0.05
done

set +e
timeout "${TIMEOUT}s" qemu-system-x86_64 \
    -kernel "$VMLINUX" \
    -initrd "$INITRD" \
    -append "console=ttyS0 earlycon=uart,io,0x3f8,115200 loglevel=8 panic=-1 rdinit=/init $KERNEL_APPEND" \
    -device "$DEVICE_JSON" \
    -smp 1 \
    "${QEMU_MEMORY_ARGS[@]}" \
    -vga none \
    -net none \
    -nographic \
    -serial mon:stdio \
    -no-reboot 2>&1 | tee "$QEMU_LOG"
QEMU_RC=${PIPESTATUS[0]}

wait "$BACKEND_PID"
BACKEND_RC=$?
set -e

echo "--- linux probe backend ---"
cat "$BACKEND_LOG" 2>/dev/null || true
echo "--- linux probe logs ---"
echo "qemu_log=$QEMU_LOG"
echo "backend_log=$BACKEND_LOG"
echo "initrd=$INITRD"
echo "--- qemu rc=$QEMU_RC backend rc=$BACKEND_RC ---"
