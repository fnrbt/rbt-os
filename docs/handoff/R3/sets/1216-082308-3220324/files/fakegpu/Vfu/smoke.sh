#!/usr/bin/env bash
# Smoke test for the libvfio-user frontend with the built-in stub model.
# Boots a busybox initrd under QEMU (headless) with a vfio-user-pci device
# connected to FakeGpu.Vfu, then checks lspci / config space / BAR MMIO / DMA.
#
#   fakegpu/Vfu/smoke.sh            # shared guest memory (memfd, share=on) -> mmapped DMA
#   SHARED=0 fakegpu/Vfu/smoke.sh   # private guest memory -> DMA via vfio-user messages
#   BACKEND_EXTRA="--vfu-dma-layout spec" ...  # extra backend flags
#
# All run files live in fakegpu/runs/A-smoke[-noshare]/ (never /tmp).
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
KVER="${KVER:-$(uname -r)}"
SHARED="${SHARED:-1}"
TIMEOUT="${TIMEOUT:-60}"
source "$(dirname "${BASH_SOURCE[0]}")/../../scripts/timescale.sh" && ts_scale TIMEOUT   # load factor (b run B_TIME_SCALE)
NAME="A-smoke"; [[ "$SHARED" = "1" ]] || NAME="A-smoke-noshare"
RUN="$ROOT/fakegpu/runs/$NAME"
SOCK="$RUN/vfu.sock"
WORK="$RUN/initrd"
INITRD="$RUN/initrd.cpio.gz"
VMLINUX="$RUN/../A-vmlinuz-$KVER"
QEMU_LOG="$RUN/qemu.log"
BACKEND_LOG="$RUN/backend.log"
BIN="$HERE/bin/Release/net10.0/FakeGpu.Vfu"
export TMPDIR="${TMPDIR:-$RUN/tmp}"

mkdir -p "$ROOT/fakegpu/runs" "$RUN" "$TMPDIR"
[[ -f "$ROOT/fakegpu/runs/.gitignore" ]] || echo '*' >"$ROOT/fakegpu/runs/.gitignore"

if [[ ! -r "$VMLINUX" ]]; then
    sudo cp "/boot/vmlinuz-$KVER" "$VMLINUX"
    sudo chown "$(id -u):$(id -g)" "$VMLINUX"
fi

[[ -x "$BIN" ]] || dotnet build -c Release "$HERE/FakeGpu.Vfu.fsproj" >/dev/null

rm -rf "$WORK"
mkdir -p "$WORK/bin" "$WORK/dev" "$WORK/proc" "$WORK/sys"
cp /usr/bin/busybox "$WORK/bin/busybox"
ln -s busybox "$WORK/bin/sh"
# busybox here has no lspci applet: bring the host's pciutils lspci and its libs.
if command -v lspci >/dev/null 2>&1; then
    LSPCI="$(command -v lspci)"
    mkdir -p "$WORK/usr/bin"
    cp "$LSPCI" "$WORK/usr/bin/lspci"
    SETPCI="$(command -v setpci || true)"
    [[ -n "$SETPCI" ]] && cp "$SETPCI" "$WORK/usr/bin/setpci"
    for lib in $(ldd "$LSPCI" | grep -o '/[^ ]*'); do
        mkdir -p "$WORK$(dirname "$lib")"
        cp -L "$lib" "$WORK$lib"
    done
    for ids in /usr/share/misc/pci.ids /usr/share/hwdata/pci.ids; do
        [[ -r "$ids" ]] && { mkdir -p "$WORK$(dirname "$ids")"; cp -L "$ids" "$WORK$ids"; }
    done
fi
cat >"$WORK/init" <<'EOF_INIT'
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev 2>/dev/null || true
export PATH=/usr/bin:/bin
echo "[smoke] lspci -nn:"
/usr/bin/lspci -nn 2>&1 | sed 's/^/[smoke] /'
echo "[smoke] lspci -vv -s 00:02.0:"
/usr/bin/lspci -nn -vv -s 00:02.0 2>&1 | sed 's/^/[smoke] /'
for d in /sys/bus/pci/devices/*; do
    if [ "$(cat $d/vendor)" = "0x8086" ] && [ "$(cat $d/device)" = "0x4680" ]; then
        echo "[smoke] dev=$(basename $d) vendor=$(cat $d/vendor) device=$(cat $d/device) class=$(cat $d/class) irq=$(cat $d/irq)"
        echo "[smoke] resource:"
        head -n 6 $d/resource | sed 's/^/[smoke]   /'
        echo "[smoke] config 0x00-0x9f:"
        hexdump -C -n 160 $d/config | sed 's/^/[smoke]   /'
        cap=$(hexdump -s 0x34 -n 1 -e '1/1 "%02x"' $d/config)
        capid=$(hexdump -s 0x$cap -n 1 -e '1/1 "%02x"' $d/config)
        echo "[smoke] cap_ptr=0x$cap cap_id=0x$capid (05 = MSI)"
        echo "[smoke] vendor-area 0x50: $(hexdump -s 0x50 -n 4 -e '1/4 "%08x"' $d/config)"
        bar0=$(head -n 1 $d/resource | cut -d' ' -f1)
        # enable memory + bus mastering (QEMU rejects device DMA without BME)
        [ -x /usr/bin/setpci ] && setpci -s 00:02.0 COMMAND=0x0406
        sleep 3
        echo 1 > $d/enable 2>/dev/null || true
        echo "[smoke] bar0 magic: $(devmem $bar0 32)"
        devmem $((bar0 + 0x200)) 32 0x12345678
        echo "[smoke] bar0+0x200 readback: $(devmem $((bar0 + 0x200)) 32)"
        devmem $((bar0 + 0x100)) 32 1
        if [ -x /usr/bin/setpci ]; then
            # Hand-enable MSI (no driver): addr=LAPIC 0xfee00000, data=vector 0xd7.
            # QEMU then wires an eventfd via SET_IRQS; a doorbell write makes the
            # stub raise MSI 0 and the guest logs "No irq handler for vector".
            setpci -s 00:02.0 COMMAND=0x0406
            setpci -s 00:02.0 0x84.L=0xfee00000 0x88.L=0 0x8c.W=0x00d7
            setpci -s 00:02.0 0x82.W=0x0081
            echo "[smoke] msi ctrl after enable: $(setpci -s 00:02.0 0x82.W)"
            sleep 1
            devmem $((bar0 + 0x100)) 32 1
            sleep 1
            dmesg | grep -i "irq handler\|vector" | sed 's/^/[smoke] dmesg: /'
        fi
    fi
done
sleep 3
echo "[smoke] done"
echo o >/proc/sysrq-trigger
sleep 5
EOF_INIT
chmod +x "$WORK/init"
( cd "$WORK" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -9 >"$INITRD" )

rm -f "$SOCK" "$QEMU_LOG" "$BACKEND_LOG"
MEM_ARGS=(-m 512)
if [[ "$SHARED" = "1" ]]; then
    MEM_ARGS=(-object memory-backend-memfd,id=mem0,size=512M,share=on -machine memory-backend=mem0 -m 512)
fi

"$BIN" --model stub --socket "$SOCK" --timeout "$TIMEOUT" --size 0x1000000 --bar2-size 0x10000000 \
    --pci-msi-cap --irq-msi-count 1 --trace-access --trace-limit 64 ${BACKEND_EXTRA:-} >"$BACKEND_LOG" 2>&1 &
BACKEND_PID=$!
for _ in $(seq 1 200); do [[ -S "$SOCK" ]] && break; sleep 0.05; done

set +e
timeout "${TIMEOUT}s" qemu-system-x86_64 \
    -kernel "$VMLINUX" -initrd "$INITRD" \
    -append "console=ttyS0 loglevel=4 panic=-1 rdinit=/init iomem=relaxed" \
    -device "{\"driver\":\"vfio-user-pci\",\"socket\":{\"path\":\"$SOCK\",\"type\":\"unix\"}}" \
    -smp 1 "${MEM_ARGS[@]}" -vga none -net none -display none -nographic -serial mon:stdio \
    -no-reboot </dev/null >"$QEMU_LOG" 2>&1
QEMU_RC=$?
wait "$BACKEND_PID"
BACKEND_RC=$?
set -e

echo "--- guest ---"
grep '\[smoke\]' "$QEMU_LOG" || tail -n 40 "$QEMU_LOG"
echo "--- backend ---"
grep -v '\] read cfg\|\] write cfg' "$BACKEND_LOG" | head -n 60
echo "--- qemu rc=$QEMU_RC backend rc=$BACKEND_RC logs: $RUN ---"
