#!/usr/bin/env bash
# Boot the native OS headless and send mixed USB HID traffic over QMP.
set -euo pipefail
ROOT=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
B=$ROOT/tools/build/b
if [[ -z ${B_PIN_DIR:-} ]]; then
    cd "$ROOT"
    B_PINS='efi nonative' exec "$B" run --timeout 90 bash scripts/test_os_usb_input.sh
fi
source "$ROOT/scripts/hostfiles.sh"
[[ -s ${B_PIN_EFI:-} ]] || { echo 'FAIL: missing pinned native EFI' >&2; exit 2; }

base=${WORKDIR:-$ROOT/.cache}
mkdir -p "$base"
W=$(mktemp -d -p "$base" usb-input.XXXXXX)
mkdir -p "$W/esp/EFI/BOOT"
cp "$B_PIN_EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
cp "$OVMF_VARS" "$W/vars.fd"
chmod u+w "$W/vars.fd"
unset DISPLAY
args=()
if [[ ${USB_INPUT_ICOUNT:-0} == 1 ]]; then args+=(-icount shift=1,sleep=off); fi
if python3 -I - "$W" "$B" vm --tag usb-input --max 90 -- \
    "${QEMU_BIN:-qemu-system-x86_64}" -machine q35,accel=tcg,i8042=off -smp 1 -m 512 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "if=pflash,format=raw,file=$W/vars.fd" \
    -drive "format=raw,file=fat:rw:$W/esp" \
    -device qemu-xhci,id=xhci -device usb-kbd,bus=xhci.0 -device usb-mouse,bus=xhci.0 \
    -display none -vga none -monitor none -qmp stdio -net none -no-reboot \
    -serial "file:$W/serial.log" "${args[@]}" <<'PY'
import json
from pathlib import Path
import re
import subprocess
import sys
import time

work = Path(sys.argv[1])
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


def key(name, down):
    return {'type': 'key', 'data': {'key': {'type': 'qcode', 'data': name}, 'down': down}}


def rel(axis, value):
    return {'type': 'rel', 'data': {'axis': axis, 'value': value}}


def button(down):
    return {'type': 'btn', 'data': {'button': 'left', 'down': down}}


def type_word(word):
    for name in (*word, 'ret'):
        for down in (True, False):
            qmp('input-send-event', events=[key(name, down)])


def await_serial(check, description, seconds=5):
    deadline = time.monotonic() + seconds
    while True:
        text = (work / 'serial.log').read_bytes().replace(b'\r', b'')
        if b'KERNEL PANIC' in text:
            raise RuntimeError('kernel panic')
        if check(text):
            return text
        if vm.poll() is not None:
            raise RuntimeError(f'QEMU exited with status {vm.returncode} waiting for {description}')
        if time.monotonic() >= deadline:
            raise RuntimeError(f'guest did not report {description}')
        time.sleep(0.02)


try:
    if 'QMP' not in reply():
        raise RuntimeError('missing QMP greeting')
    qmp('qmp_capabilities')
    await_serial(lambda log: all(mark in log for mark in
                 (b'[USB] Keyboard ready', b'[USB] Mouse ready', b'type help + Enter')),
                 'both USB HID devices and the console', 20)
    type_word('help')
    help_line = b'[CON] commands: help'
    await_serial(lambda log: help_line in log, 'USB keyboard help command')
    type_word('keys')
    ready = await_serial(lambda log: b'[KBD] usage=0028 up\n' in log, 'key trace enabled')
    start = ready.index(b'[KBD] usage=0028 up\n') + len(b'[KBD] usage=0028 up\n')

    # Each batch is smaller than QEMU's HID queues. Wait between batches, not
    # reports: both endpoints must make progress with multiple reports queued.
    # 72 gestures wrap each 63-entry transfer ring and the 256-entry event ring.
    keys, pointer = [], []
    keyboard_re = rb'\[KBD\] usage=([0-9a-fA-F]+) (down|up)\n'
    pointer_re = rb'\[PTR\] (rel|btn) dev=([1-9][0-9]*) code=([0-9]+) value=(-?[0-9]+)\n'

    def seen(log):
        got_keys = [(int(usage, 16), edge) for usage, edge in re.findall(keyboard_re, log[start:])]
        got_pointer = re.findall(pointer_re, log[start:])
        events = [(kind, int(code), int(value)) for kind, _, code, value in got_pointer]
        for device, actual, expected in (('keyboard', got_keys, keys), ('mouse', events, pointer)):
            prefix = expected[:len(actual)]
            if actual != prefix:
                index = next((i for i, (a, e) in enumerate(zip(actual, prefix)) if a != e), len(prefix))
                raise RuntimeError(f'{device} event {index + 1}: got {actual[index:index+1]}, '
                                   f'expected {prefix[index:index+1]}')
        if len({dev for _, dev, _, _ in got_pointer}) > 1:
            raise RuntimeError('mouse events changed input device')
        return got_keys == keys and events == pointer

    for batch in range(18):
        if batch == 8:
            # Visit the idle/NAK path after both HID transfer rings have wrapped.
            time.sleep(0.3)
        for i in range(batch * 4, (batch + 1) * 4):
            j = i % 8
            name, usage = f'f{j+1}', 0x3a + j
            dx = 7 + j if i % 2 == 0 else -7 - j
            dy = 4 - j if j < 4 else 3 - j
            qmp('input-send-event', events=[key(name, True), rel('x', dx), rel('y', dy), button(True)])
            qmp('input-send-event', events=[key(name, False), button(False)])
            keys.extend([(usage, b'down'), (usage, b'up')])
            pointer.extend([(b'rel', 0, dx), (b'rel', 1, dy), (b'btn', 0, 1), (b'btn', 0, 0)])
        await_serial(seen, f'mixed USB HID batch {batch + 1}/18')

    type_word('help')
    await_serial(lambda log: log.count(help_line) == 2, 'USB keyboard help command after ring wrap')
    qmp('quit')
    if vm.wait(5) != 0:
        raise RuntimeError(f'QEMU exited with status {vm.returncode}')
    print(f'PASS: USB HID console, {len(keys)} key edges and {len(pointer)} mouse events')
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
    tail -20 "$W/qemu.log" "$W/serial.log" >&2 || true
    echo "USB input logs: $W" >&2
    exit 1
fi
