#!/usr/bin/env bash
# Linux oracle for coalesced replacement and debounce timeout on a USB2 hub.
set -euo pipefail
ROOT=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
B=$ROOT/tools/build/b
if [[ -z ${B_PIN_DIR:-} ]]; then
    cd "$ROOT"
    B_PINS=nonative exec "$B" run --timeout 50 bash scripts/test_linux_usb_hub.sh
fi
source "$ROOT/scripts/hostfiles.sh"
[[ -r $VMLINUZ && -x $BUSYBOX ]] || { echo 'FAIL: missing pinned Linux kernel or busybox' >&2; exit 2; }
base=${WORKDIR:-$ROOT/.cache}
mkdir -p "$base"
W=$(mktemp -d -p "$base" linux-usb-hub.XXXXXX)
mkdir -p "$W/initrd"/{bin,dev,proc,sys}
cp "$BUSYBOX" "$W/initrd/bin/busybox"
for m in hid hid-generic usbhid/usbhid; do
    src=$MOD_DIR/kernel/drivers/hid/$m.ko
    if [[ -r $src.zst ]]; then zstd -dc "$src.zst"
    elif [[ -r $src.xz ]]; then xz -dc "$src.xz"
    else cat "$src"
    fi > "$W/initrd/${m##*/}.ko"
done
cat > "$W/initrd/init" <<'INIT'
#!/bin/busybox sh
set -eu
/bin/busybox --install -s /bin
mount -t devtmpfs devtmpfs /dev
mount -t proc proc /proc
mount -t sysfs sysfs /sys
insmod /hid.ko
insmod /hid-generic.ko
insmod /usbhid.ko
# Match the routes and hub classes; device numbers distinguish new instances
# even when the kernel reuses the same evdev node name.
topology() {
    [ "$(cat "$h/bDeviceClass" 2>/dev/null)" = 09 ] || return 1
    [ "$(cat "$h.2/bDeviceClass" 2>/dev/null)" = 09 ] || return 1
    root_dev=$(cat "$h/devnum" 2>/dev/null) || return 1
    key_dev=$(cat "$h.1/devnum" 2>/dev/null) || return 1
    branch_dev=$(cat "$h.2/devnum" 2>/dev/null) || return 1
    mouse_dev=$(cat "$h.2.1/devnum" 2>/dev/null) || return 1
    kbd=$(find -L "$h.1" -name 'event[0-9]*' 2>/dev/null | head -1)
    mouse=$(find -L "$h.2.1" -name 'event[0-9]*' 2>/dev/null | head -1)
    [ -n "$kbd" ] && [ -n "$mouse" ]
}
watch_input() (
    dev=$2
    exec 3<"/dev/input/${1##*/}"
    echo "[LINUX HUB] watching $dev"
    # The x86_64 evdev input_event is 24 bytes: skip the timestamp and
    # report EV_KEY type, code and value (all exercised values fit in u16).
    while event=$(dd bs=24 count=1 <&3 2>/dev/null | od -An -j16 -N8 -tu2 2>/dev/null); do
        set -- $event
        [ "$#" = 4 ] || break
        if [ "$1" = 1 ]; then
            echo "[LINUX HUB] $dev key=$2 value=$3"
        fi
    done
)
ready=0
for _ in $(seq 1 50); do
    for h in /sys/bus/usb/devices/*-1; do
        if topology; then
            ready=1
            break 2
        fi
    done
    sleep 0.1
done
if [ "$ready" = 0 ]; then
    echo '[LINUX HUB] missing downstream input nodes'
    poweroff -f
fi
watch_input "$kbd" keyboard &
echo "[LINUX HUB] ${h##*/}.1 keyboard=${kbd##*/} ${h##*/}.2.1 mouse=${mouse##*/}"
for phase in replaced recovered; do
    before_root=$root_dev before_key=$key_dev before_branch=$branch_dev before_mouse=$mouse_dev
    seen=0
    for _ in $(seq 1 100); do
        if topology && [ "$branch_dev" != "$before_branch" ] && [ "$mouse_dev" != "$before_mouse" ]; then
            if [ "$root_dev" = "$before_root" ] && [ "$key_dev" = "$before_key" ]; then
                watch_input "$mouse" "$phase-mouse" &
                echo "[LINUX HUB] $phase ${h##*/}.2 branch=$before_branch->$branch_dev mouse=$before_mouse->$mouse_dev; sibling keyboard unchanged"
                seen=1
                break
            fi
            poweroff -f
        fi
        sleep 0.1
    done
    if [ "$seen" = 0 ]; then
        echo "[LINUX HUB] missing $phase branch or mouse"
        poweroff -f
    fi
done
sleep 5
poweroff -f
INIT
chmod +x "$W/initrd/init"
(cd "$W/initrd" && find . -print0 | cpio --quiet --null -o -H newc | gzip -1) > "$W/initrd.cpio.gz"
if python3 -I - "$W" "$B" vm --tag linux-usb-hub --max 40 -- "${QEMU_BIN:-qemu-system-x86_64}" \
    -machine q35,accel=tcg,i8042=off -smp 1 -m 256 -nodefaults \
    -kernel "$VMLINUZ" -initrd "$W/initrd.cpio.gz" -append 'console=ttyS0 panic=1' \
    -device qemu-xhci,id=xhci -device usb-hub,bus=xhci.0,port=1 \
    -device usb-hub,bus=xhci.0,port=1.2,id=branch -device usb-kbd,bus=xhci.0,port=1.1 \
    -device usb-mouse,bus=xhci.0,port=1.2.1 \
    -display none -monitor none -qmp stdio -serial "file:$W/serial.log" -no-reboot <<'PY'
import json
from pathlib import Path
import re
import subprocess
import sys
import time

work = Path(sys.argv[1])
serial = work / 'serial.log'
with (work / 'qemu.log').open('w') as errors:
    vm = subprocess.Popen(sys.argv[2:], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=errors, text=True)


def reply():
    for line in vm.stdout:
        message = json.loads(line)
        if 'event' not in message:
            return message
    raise RuntimeError('QMP disconnected')


def qmp(command, **arguments):
    vm.stdin.write(json.dumps({'execute': command, 'arguments': arguments}) + '\n')
    vm.stdin.flush()
    message = reply()
    if 'return' not in message:
        raise RuntimeError(f'QMP {command}: {message}')


def log():
    return serial.read_bytes().replace(b'\r', b'') if serial.exists() else b''


def await_log(check, description, seconds=6):
    deadline = time.monotonic() + seconds
    while True:
        data = log()
        if check(data):
            return data
        if vm.poll() is not None or time.monotonic() >= deadline:
            raise RuntimeError(f'Linux did not report {description}')
        time.sleep(0.02)


def add(driver, name, port):
    qmp('device_add', driver=driver, bus='xhci.0', port=port, id=name)


def key(name, down):
    return {'type': 'key', 'data': {'key': {'type': 'qcode', 'data': name}, 'down': down}}


def button(down):
    return {'type': 'btn', 'data': {'button': 'left', 'down': down}}


def send(*events):
    qmp('input-send-event', events=events)


initial = re.compile(rb'^\[LINUX HUB\] [0-9]+-1\.1 keyboard=event[0-9]+ [0-9]+-1\.2\.1 mouse=event[0-9]+\n', re.M)
branch_result = rb' [0-9]+-1\.2 branch=\d+->\d+ mouse=\d+->\d+; sibling keyboard unchanged\n'
replaced = re.compile(rb'^\[LINUX HUB\] replaced' + branch_result, re.M)
recovered = re.compile(rb'^\[LINUX HUB\] recovered' + branch_result, re.M)
timeout = re.compile(rb'usb [0-9]+-1-port2: connect-debounce failed')
transient = re.compile(rb'usb [0-9]+-1\.2: new ')
try:
    if 'QMP' not in reply():
        raise RuntimeError('missing QMP greeting')
    qmp('qmp_capabilities')
    await_log(lambda data: initial.search(data) and b'watching keyboard\n' in data,
              'nested HID routes', 22)
    # Both edges can accumulate before the guest reads the hub's change latch.
    qmp('stop')
    qmp('device_del', id='branch')
    add('usb-hub', 'branch-swap', '1.2')
    add('usb-mouse', 'mouse-swap', '1.2.1')
    qmp('cont')
    await_log(lambda data: replaced.search(data) and b'watching replaced-mouse\n' in data, 'replacement branch')
    send(key('f5', True), button(True))
    held = await_log(lambda data: b'keyboard key=63 value=1\n' in data and
                     b'replaced-mouse key=272 value=1\n' in data, 'held sibling key and branch button')

    qmp('device_del', id='branch-swap')
    start = time.monotonic()
    connected = False
    edge = 0
    while True:
        data = log()[len(held):]
        expired = timeout.search(data)
        if expired:
            break
        if vm.poll() is not None or time.monotonic() - start > 5:
            raise RuntimeError('rapid downstream changes did not time out')
        if connected:
            qmp('device_del', id='churn')
        else:
            add('usb-hub', 'churn', '1.2')
        connected = not connected
        edge += 1
        if edge in (8, 10):
            send(key('f6', edge == 8))
        time.sleep(0.04)
    during = data[:expired.start()]
    if (time.monotonic() - start < 1.6 or transient.search(during) or
            b'keyboard key=63 value=0\n' in during or
            not all(f'keyboard key=64 value={value}\n'.encode() in during for value in (1, 0))):
        raise RuntimeError('Linux did not keep the sibling live while rejecting transient branches')

    qmp('stop')
    if connected:
        qmp('device_del', id='churn')
    add('usb-hub', 'branch-stable', '1.2')
    add('usb-mouse', 'mouse-stable', '1.2.1')
    qmp('cont')
    ready = await_log(lambda data: recovered.search(data) and b'watching recovered-mouse\n' in data,
                      'stable branch after timeout')
    if b'keyboard key=63 value=0\n' in ready[len(held):]:
        raise RuntimeError('sibling key released without input')
    send(key('f5', False), button(False))
    await_log(lambda data: b'keyboard key=63 value=0\n' in data[len(ready):], 'sibling key release')
    send(button(True))
    final = await_log(lambda data: b'recovered-mouse key=272 value=1\n' in data, 'replacement mouse input')
    qmp('quit')
    if vm.wait(5) != 0:
        raise RuntimeError(f'QEMU exited with status {vm.returncode}')
    print((initial.search(final).group() + replaced.search(final).group() +
           timeout.search(final).group() + b'\n' + recovered.search(final).group()).decode(), end='')
except (OSError, RuntimeError, subprocess.TimeoutExpired, ValueError) as error:
    sys.exit(f'FAIL: {error}')
finally:
    if vm.poll() is None:
        vm.terminate()
        try:
            vm.wait(5)
        except subprocess.TimeoutExpired:
            vm.kill()
            vm.wait()
PY
then
    rm -rf -- "$W"
else
    tail -n 30 "$W/qemu.log" "$W/serial.log" >&2 || true
    echo "Linux USB hub logs: $W" >&2
    exit 1
fi
