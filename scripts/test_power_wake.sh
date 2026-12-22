#!/bin/bash
# Local Q35 RTC alarm oracle and native S0/C1 wake test. Run Linux first.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
mode=${1:-all}
case "$mode" in linux|native|all) ;; *) echo "usage: $0 [linux|native|all]" >&2; exit 2 ;; esac
if [[ -z ${B_PIN_DIR:-} ]]; then
    pins='qemu nonative'
    [[ $mode == linux ]] || pins+=' efi'
    exec env B_PINS="$pins" B_REMOTE='' tools/build/b run bash scripts/test_power_wake.sh "$mode"
fi
source scripts/hostfiles.sh
mkdir -p .cache
work=$(mktemp -d "$PWD/.cache/power-wake.XXXXXX")
trap 'rm -rf "$work"' EXIT
qemu=${QEMU_BIN:-$PWD/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
common=(-machine q35,accel=tcg,hpet=off -cpu max -smp 1 -m 512 -rtc base=utc,clock=vm
        -nodefaults -display none -monitor none -serial stdio -no-reboot)

run() {
    local tag=$1; shift
    tools/build/b vm --tag "power-wake $tag" --mem 512 --max 60 -- python3 - "$tag" "$qemu" "${common[@]}" "$@" <<'PY'
import json
import os
import re
import selectors
import socket
import subprocess
import sys
import time

kind, *command = sys.argv[1:]
if kind == "linux":
    expected = [rb"\[RTC-ORACLE\] armed SCI before=[0-9]+", rb"PM: suspend entry \(s2idle\)",
                rb"PM: suspend exit", rb"\[RTC-ORACLE\] pass$"]
else:
    expected = []
    for cycle in (1, 2):
        prefix = rb"\[PWR\] rtc cycle=" + str(cycle).encode()
        expected += [prefix + rb" armed delay_ms=2000", prefix + rb" idle S0/C1",
                     prefix + rb" wake sci=1 pm1_rtc=1 cmos_alarm=1 elapsed_ms=(?:[89][0-9]{2}|[12][0-9]{3})$",
                     prefix + rb" disarmed"]
    expected += [rb"\[RBT\] Ready\.", rb"\[RBT\] dispatch", rb"\[RT\] proc block ok",
                 rb"\[KEYS\] platform buttons: input device"]

def qmp_call(io, cmd, **args):
    io.write(json.dumps({"execute": cmd, "arguments": args}).encode() + b"\n")
    io.flush()
    while True:
        reply = json.loads(io.readline())
        if "return" in reply:
            return reply["return"]
        if "error" in reply:
            sys.exit(f"FAIL: {cmd}: {reply['error']}")

bad = rb"\[PWR\] rtc.*(?:failed|unsupported)|Kernel panic|KERNEL PANIC|\[PANIC\]|\*\*\* system halted"
qmp, vm_qmp = socket.socketpair()
if kind == "native":
    command += ["-chardev", f"socket,id=wake_qmp,fd={vm_qmp.fileno()}",
                "-object", "monitor-qmp,id=wake_mon,chardev=wake_qmp"]
with qmp, subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                           pass_fds=(vm_qmp.fileno(),) if kind == "native" else ()) as vm:
    vm_qmp.close()
    try:
        with selectors.DefaultSelector() as sel, qmp.makefile("rwb") as monitor:
            sel.register(vm.stdout, selectors.EVENT_READ)
            qmp.settimeout(3)
            qmp_ready = False
            until = time.monotonic() + 45
            pending = b""
            send_button = kind == "native"
            while expected and sel.select(max(0, until - time.monotonic())):
                data = os.read(vm.stdout.fileno(), 65536)
                if not data:
                    break
                sys.stdout.buffer.write(data)
                sys.stdout.buffer.flush()
                lines = (pending + data.replace(b"\r", b"")).split(b"\n")
                pending = lines.pop()
                for line in lines:
                    if re.search(bad, line):
                        sys.exit(f"FAIL: {kind} reported a fault")
                    if expected and re.search(expected[0], line):
                        expected.pop(0)
                        if kind == "native" and line.endswith(b" idle S0/C1"):
                            if not qmp_ready:
                                greeting = json.loads(monitor.readline())
                                if "QMP" not in greeting:
                                    sys.exit("FAIL: missing QMP greeting")
                                qmp_call(monitor, "qmp_capabilities")
                                qmp_ready = True
                            limit = time.monotonic() + 0.2
                            while True:
                                registers = qmp_call(monitor, "human-monitor-command", **{"command-line": "info registers"})
                                if re.search(r"\bHLT=1\b", registers):
                                    break
                                if time.monotonic() >= limit:
                                    sys.exit("FAIL: QEMU did not observe the BSP halted before the alarm")
                            print("[power-wake QMP] HLT=1", flush=True)
                if not expected and send_button:
                    send_button = False
                    qmp_call(monitor, "system_powerdown")
                    expected = [rb"\[acpi\] event: fixed power button \(isr=[1-9][0-9]*\)",
                                rb"\[KEYS\] input dev=[0-9]+ KEY code=0x0[Cc]30 value=1",
                                rb"\[KEYS\] input dev=[0-9]+ KEY code=0x0[Cc]30 value=0"]
                if time.monotonic() >= until:
                    break
            if expected:
                sys.exit(f"FAIL: {kind} did not report {expected[0].decode()}")
    finally:
        vm.terminate()
        try:
            vm.wait(timeout=3)
        except subprocess.TimeoutExpired:
            vm.kill()
            vm.wait()
print(f"PASS: {kind} RTC idle/wake", flush=True)
PY
}

if [[ $mode != native ]]; then
    [[ -r $VMLINUZ && -x $BUSYBOX ]]
    mkdir -p "$work/initrd"/{bin,dev,proc,sys}
    cp "$BUSYBOX" "$work/initrd/bin/busybox"
    ln -s busybox "$work/initrd/bin/sh"
    cat > "$work/initrd/init" <<'GUEST'
#!/bin/sh
set -eu
export PATH=/bin
busybox mount -t proc proc /proc
busybox mount -t sysfs sysfs /sys
busybox mount -t devtmpfs devtmpfs /dev
rtc=/sys/class/rtc/rtc0
sci_count() { busybox awk '$1 == "9:" { print $2; exit }' /proc/interrupts; }
rtc_count() { busybox awk '{ print $1 }' /sys/firmware/acpi/interrupts/ff_rt_clk; }
centis() { busybox awk '{ printf "%.0f\n", $1 * 100 }' /proc/uptime; }
[ "$(busybox cat /sys/module/rtc_cmos/parameters/use_acpi_alarm)" = Y ]
echo s2idle > /sys/power/mem_sleep
echo enabled > "$rtc/device/power/wakeup"
echo 0 > "$rtc/wakealarm"
echo +3 > "$rtc/wakealarm"
alarm=$(busybox cat "$rtc/wakealarm")
before=$(sci_count)
rtc_before=$(rtc_count)
start=$(centis)
echo "[RTC-ORACLE] armed SCI before=$before"
echo mem > /sys/power/state
elapsed=$(($(centis) - start))
delta=$(($(sci_count) - before))
rtc_delta=$(($(rtc_count) - rtc_before))
# A wake-armed SCI can abort idle without running ACPICA's event handler.
# Otherwise both the normal SCI and the RTC-specific fixed handler must run.
wake_irq=$(busybox cat /sys/power/pm_wakeup_irq 2>/dev/null || :)
now=$(busybox cat "$rtc/since_epoch")
echo "[RTC-ORACLE] resumed sci=$delta rtc_fixed=$rtc_delta wake_irq=$wake_irq elapsed_cs=$elapsed rtc=$now alarm=$alarm"
if [ "$wake_irq" != 9 ]; then
    [ "$delta" -gt 0 ]
    [ "$rtc_delta" -gt 0 ]
fi
[ "$now" -ge "$alarm" ]
[ "$elapsed" -ge 170 ]
[ "$elapsed" -le 800 ]
echo "[RTC-ORACLE] pass"
busybox poweroff -f
GUEST
    chmod +x "$work/initrd/init"
    (cd "$work/initrd" && find . -print0 | cpio --null -o -H newc --quiet) > "$work/initramfs"
    run linux -kernel "$VMLINUZ" -initrd "$work/initramfs" \
        -append 'console=ttyS0 rdinit=/init rtc_cmos.use_acpi_alarm=1'
fi

if [[ $mode != linux ]]; then
    [[ ${B_PIN_EFI_COMPILER:-} == rbt && -s ${B_PIN_EFI:-} && -r $OVMF_CODE ]]
    mkdir -p "$work/esp/EFI/BOOT"
    cp "$B_PIN_EFI" "$work/esp/EFI/BOOT/BOOTX64.EFI"
    run native -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
        -drive "format=raw,file=fat:rw:$work/esp" -fw_cfg name=opt/fsc/rtc-wake,string=1
fi
