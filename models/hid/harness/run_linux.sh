#!/usr/bin/env bash
# fakehid Linux oracle: boot the host kernel in QEMU with the emulated
# LPSS I2C controller (fsc-pci-model + libfakehid_model.so) and its I2C-HID
# touchpad, load intel-lpss-pci / i2c-hid-acpi / hid-multitouch, enumerate
# the input devices, play the gesture script and capture the evdev stream,
# then judge it with verdict.py (strict dmesg + enumeration + gestures).
#
# Env:
#   WORKDIR     run dir (default models/hid/runs/linux-<ts>-<pid>); never /tmp
#   MACHINE     pc (default, SeaBIOS) | q35 (+ OVMF_FD, default /usr/share/ovmf/OVMF.fd)
#   ADDR        controller slot.fn (default 15.0 = ADL-P I2C0)
#   GSI         touchpad aux GSI (default 20 on pc, 19 on q35)
#   GESTURE     gesture script (default models/hid/harness/gestures/basic.gesture)
#   MODEL_SO    model (default models/hid/Native/bin/Release/net10.0/linux-x64/publish/libfakehid_model.so)
#   MODEL_ARGS  extra model flags. For split scans and extended feature IDs:
#               "--rdesc $PWD/models/hid/harness/gestures/hybrid.rdesc"
#   IRQ_MODE    apic (default: touchpad Interrupt() on the aux GSI) | gpio
#               (GpioInt on a PCH GPIO pad, INTC1055 controller on the aux GSI)
#   ICOUNT      default shift=1,sleep=off ("off" disables)
#   KVER        guest kernel (default 7.0.0-48-generic)
#   TIMEOUT     QEMU time limit in s (default 600)
#   KERNEL_APPEND extra kernel args;  EXTRA_QEMU_ARGS extra QEMU args
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
H="$ROOT/models/hid/harness"
KVER="${KVER:-7.0.0-48-generic}"
MACHINE="${MACHINE:-pc}"
ADDR="${ADDR:-15.0}"
if [[ -z "${GSI:-}" ]]; then GSI=$([[ $MACHINE = q35 ]] && echo 19 || echo 20); fi
GESTURE="${GESTURE:-$H/gestures/basic.gesture}"
MODEL_SO="${MODEL_SO:-$ROOT/models/hid/Native/bin/Release/net10.0/linux-x64/publish/libfakehid_model.so}"
MODEL_ARGS="${MODEL_ARGS:-}"
IRQ_MODE="${IRQ_MODE:-apic}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
TIMEOUT="${TIMEOUT:-600}"
source "$ROOT/scripts/timescale.sh"
ts_scale TIMEOUT
QEMU_BIN="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF / firmware / modules (b run)
WORKDIR="${WORKDIR:-$ROOT/models/hid/runs/linux-$(date +%m%d-%H%M%S)-$$}"
mkdir -p "$WORKDIR"; WORKDIR="$(cd "$WORKDIR" && pwd)"
export TMPDIR="$WORKDIR/tmp"; mkdir -p "$TMPDIR"

[[ -r "$MODEL_SO" ]] || { echo "no model .so: $MODEL_SO" >&2; exit 3; }

# --- kernel (one sudo copy, shared cache) ---------------------------------
KCACHE="$ROOT/models/hid/runs/.kernel/vmlinuz-$KVER"
if [[ ! -r "$KCACHE" ]]; then
    mkdir -p "$(dirname "$KCACHE")"
    if [[ -r "$ROOT/models/gpu/runs/.kernel/vmlinuz-$KVER" ]]; then
        cp "$ROOT/models/gpu/runs/.kernel/vmlinuz-$KVER" "$KCACHE"
    else
        sudo -n cp "/boot/vmlinuz-$KVER" "$KCACHE" && sudo -n chown "$(id -u):$(id -g)" "$KCACHE" ||
            { echo "cannot read /boot/vmlinuz-$KVER" >&2; exit 3; }
    fi
fi

# --- tools: evcap, SSDT ---------------------------------------------------
gcc -O2 -Wall -static -o "$WORKDIR/evcap" "$H/evcap.c" || exit 3
python3 -I "$H/gen_ssdt.py" --addr "$ADDR" --gsi "$GSI" --irq "$IRQ_MODE" --out "$WORKDIR" >/dev/null || { echo "SSDT build failed" >&2; exit 3; }

# --- initrd ---------------------------------------------------------------
INITRD_DIR="$WORKDIR/initrd"
rm -rf "$INITRD_DIR"; mkdir -p "$INITRD_DIR"/{bin,dev,proc,sys,mods}
cp /usr/bin/busybox "$INITRD_DIR/bin/busybox"; ln -s busybox "$INITRD_DIR/bin/sh"
cp "$WORKDIR/evcap" "$INITRD_DIR/bin/evcap"
INS=()
declare -A seen=()
KMODS="hid hid-multitouch i2c-hid i2c-hid-acpi idma64 intel-lpss intel-lpss-pci"
[[ $IRQ_MODE = gpio ]] && KMODS="pinctrl-tigerlake $KMODS"
for mod in $KMODS; do
    while read -r _ path _; do
        [[ -n "$path" ]] || continue
        base="$(basename "$path")"; base="${base%.zst}"
        [[ -n "${seen[$base]:-}" ]] && continue
        seen[$base]=1
        if [[ "$path" = *.zst ]]; then zstd -dqf -c "$path" >"$INITRD_DIR/mods/$base"; else cp "$path" "$INITRD_DIR/mods/$base"; fi
        INS+=("$base")
    done < <(modprobe --show-depends -S "$KVER" "$mod" | awk '/^insmod /')
done
{
    echo '#!/bin/sh'
    echo '/bin/busybox --install -s /bin'
    echo 'mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev'
    echo "echo \"[fakehid] guest start irqmode=$IRQ_MODE\""
    echo 'for d in /sys/bus/pci/devices/*; do echo "[fakehid] pci $(basename $d) $(cat $d/vendor):$(cat $d/device) class=$(cat $d/class) irq=$(cat $d/irq)"; done'
    for m in "${INS[@]}"; do echo "insmod /mods/$m || echo \"[fakehid] insmod $m FAILED\""; done
    cat <<'EOF'
sleep 3
for d in /sys/bus/i2c/devices/*; do
    drv=$(basename "$(readlink "$d/driver" 2>/dev/null)" 2>/dev/null)
    echo "[fakehid] i2c $(basename $d) name=$(cat $d/name 2>/dev/null) driver=$drv"
done
for d in /sys/bus/hid/devices/*; do
    drv=$(basename "$(readlink "$d/driver" 2>/dev/null)" 2>/dev/null)
    echo "[fakehid] hid $(basename $d) driver=$drv"
done
pd=/sys/bus/pci/devices/0000:00:__ADDR__
echo "[fakehid] acpi companion: pci=$(readlink $pd/firmware_node) ($(cat $pd/firmware_node/path)) adapter=$(readlink /sys/bus/i2c/devices/i2c-0/firmware_node 2>/dev/null)"
for a in /sys/bus/acpi/devices/*; do case "$(cat $a/hid 2>/dev/null)" in PNP0C50|DLL*) echo "[fakehid] acpi $(basename $a) path=$(cat $a/path) status=$(cat $a/status 2>/dev/null) modalias=$(cat $a/modalias) physical=$(readlink $a/physical_node)";; esac; done
echo "[fakehid] lpss driver=$(basename "$(readlink $pd/driver)") runtime=$(cat $pd/power/runtime_status 2>/dev/null)"
/bin/evcap list
/bin/evcap capture Touchpad trigger 2000 120
echo "[fakehid] interrupts:"; grep -E "i2c|DLL|idma|lpss|INTC|gpio|CPU" /proc/interrupts
for g in /sys/bus/gpio/devices/*; do [ -e "$g" ] && echo "[fakehid] gpiochip $(basename $g) dev=$(basename "$(dirname "$(readlink -f $g)")")"; done
echo "[fakehid] lpss runtime=$(cat $pd/power/runtime_status 2>/dev/null) suspended_time=$(cat $pd/power/runtime_suspended_time 2>/dev/null)"
echo "[fakehid] dmesg-begin"; dmesg; echo "[fakehid] dmesg-end"
echo "[fakehid] guest done"
echo o >/proc/sysrq-trigger
sleep 10
EOF
} | sed "s/__ADDR__/$ADDR/" >"$INITRD_DIR/init"
chmod +x "$INITRD_DIR/init"
( cd "$INITRD_DIR" && find . -exec touch -h -d @0 {} + &&
  find . -print0 | LC_ALL=C sort -z | cpio --null -o --format=newc --reproducible --owner=0:0 2>/dev/null | gzip -9 -n ) >"$WORKDIR/initrd.cpio.gz"

# --- QEMU -----------------------------------------------------------------
ARGSTR="--gesture $GESTURE --irq $IRQ_MODE $MODEL_ARGS"
DEVJSON=$(python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],"args":sys.argv[2],
  "addr":sys.argv[3],"aux-gsi":int(sys.argv[4]),"romfile":"","log":sys.argv[5],"id":"fakehid0"}))' \
  "$MODEL_SO" "$ARGSTR" "$ADDR" "$GSI" "$WORKDIR/model.log")
Q=("$QEMU_BIN" -nodefaults -display none -serial stdio -no-reboot -smp 1 -m 1024
   -kernel "$KCACHE" -initrd "$WORKDIR/initrd.cpio.gz"
   -append "console=ttyS0 loglevel=7 panic=-1 rdinit=/init ${KERNEL_APPEND:-}"
   -rtc base=2026-01-01T00:00:00,clock=vm
   -acpitable "file=$WORKDIR/fakehid-ssdt.aml"
   -device "$DEVJSON")
[[ -n "$ICOUNT" ]] && Q+=(-icount "$ICOUNT")
if [[ "$MACHINE" = q35 ]]; then Q+=(-machine q35 -bios "$OVMF_FD"); else Q+=(-machine pc); fi
# shellcheck disable=SC2206
[[ -n "${EXTRA_QEMU_ARGS:-}" ]] && Q+=($EXTRA_QEMU_ARGS)
printf '%q ' "${Q[@]}" >"$WORKDIR/qemu-cmdline.txt"; echo >>"$WORKDIR/qemu-cmdline.txt"
cp "$GESTURE" "$WORKDIR/gesture.txt"
rm -f "$WORKDIR/model.log" "$WORKDIR/serial.log"
start=$(date +%s)
# Host-wide VM run slot: wait here (before any timer starts) until one of the
# shared slots is free; held until this shell exits.  `tools/build/b status --vm`.
if [[ -x "$ROOT/tools/build/b" ]]; then "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --max "$TIMEOUT" --tag "fakehid run_linux $WORKDIR" || true; fi
timeout "${TIMEOUT}s" "${Q[@]}" </dev/null >"$WORKDIR/serial.log" 2>"$WORKDIR/qemu-stderr.log"
qrc=$?
echo "qemu rc=$qrc elapsed=$(( $(date +%s) - start ))s workdir=$WORKDIR"
python3 -I "$H/verdict.py" "$WORKDIR" --json "$WORKDIR/verdict.json" | tee "$WORKDIR/verdict.txt"
rc=${PIPESTATUS[0]}
echo "rc=$rc" >"$WORKDIR/result.txt"
rm -rf "$INITRD_DIR" "$TMPDIR"
exit "$rc"
