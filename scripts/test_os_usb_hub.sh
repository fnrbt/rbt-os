#!/usr/bin/env bash
# No direct HID, PS/2 controller or display: QMP input must traverse the hub(s).
# The old and replacement USB disks have different capacities. With
# USB_HUB_EMPTY_BOOT=1, both are attached after the controller starts.
set -euo pipefail
ROOT=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
B=$ROOT/tools/build/b
if [[ -z ${B_PIN_DIR:-} ]]; then
    cd "$ROOT"
    B_PINS='efi nonative' exec "$B" run --timeout 65 bash scripts/test_os_usb_hub.sh
fi
source "$ROOT/scripts/hostfiles.sh"
[[ -s ${B_PIN_EFI:-} ]] || { echo 'FAIL: missing pinned native EFI' >&2; exit 2; }
base=${WORKDIR:-$ROOT/.cache}
mkdir -p "$base"
W=$(mktemp -d -p "$base" usb-hub.XXXXXX)
mkdir -p "$W/esp/EFI/BOOT"
cp "$B_PIN_EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
cp "$OVMF_VARS" "$W/vars.fd"
chmod u+w "$W/vars.fd"
truncate -s 34M "$W/old.img"
truncate -s 37M "$W/new.img"
initial=()
if [[ ${USB_HUB_EMPTY_BOOT:-0} != 1 ]]; then
    initial=(-device usb-hub,bus=xhci.0,port=1,id=hub -device usb-hub,bus=xhci.0,port=1.2,id=branch
             -device usb-kbd,bus=xhci.0,port=1.1,id=keyboard -device usb-mouse,bus=xhci.0,port=1.2.1,id=mouse
             -device usb-storage,bus=xhci.0,port=1.2.2,drive=old,id=storage)
fi
if python3 -I - "$W" "$B" vm --tag usb-hub --max 60 -- \
    "${QEMU_BIN:-qemu-system-x86_64}" -machine q35,accel=tcg,i8042=off -smp 1 -m 512 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "if=pflash,format=raw,file=$W/vars.fd" \
    -drive "format=raw,file=fat:rw:$W/esp" -device qemu-xhci,id=xhci \
    -drive "if=none,format=raw,id=old,file=$W/old.img" -drive "if=none,format=raw,id=new,file=$W/new.img" \
    "${initial[@]}" \
    -display none -vga none -monitor none -qmp stdio -net none -no-reboot \
    -serial "file:$W/serial.log" <<'PY'
import json
import os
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


def button(down):
    return {'type': 'btn', 'data': {'button': 'left', 'down': down}}


def rel(axis, value):
    return {'type': 'rel', 'data': {'axis': axis, 'value': value}}


def send(*events):
    qmp('input-send-event', events=events)


def type_word(word):
    for name in (*word, 'ret'):
        send(key(name, True))
        send(key(name, False))


def read_log():
    serial = work / 'serial.log'
    return serial.read_bytes().replace(b'\r', b'') if serial.exists() else b''


def await_log(check, description, seconds=6):
    deadline = time.monotonic() + seconds
    while True:
        log = read_log()
        if b'KERNEL PANIC' in log or vm.poll() is not None:
            raise RuntimeError(f'guest stopped waiting for {description}')
        if check(log):
            return log
        if time.monotonic() >= deadline:
            raise RuntimeError(f'guest did not report {description}')
        time.sleep(0.02)


address = re.compile(rb'\[XHCI\] Addressed slot=(\d+) root=(\d+) route=(?:0x)?([0-9a-fA-F]+) parent=(\d+) port=(\d+) speed=\d+\n')
keyboard = b'[USB] Keyboard ready'
mouse = b'[USB] Mouse ready'
help_line = b'[CON] commands: help'
disk = re.compile(rb'\[USB-BLK\] (\d+) blocks x 512B\n\[USB-BLK\] bdev=(\d+) part=(\d+)\n')


def route_nodes(log):
    return {int(route, 16): tuple(map(int, (slot, root, parent, port)))
            for slot, root, route, parent, port in address.findall(log)}


def routes(log):
    nodes = route_nodes(log)
    if not {0, 1, 2, 0x12, 0x22} <= nodes.keys():
        return False
    hub_slot, root, _, _ = nodes[0]
    branch_slot = nodes[2][0]
    return (nodes[1][1:] == (root, hub_slot, 1) and
            nodes[2][1:] == (root, hub_slot, 2) and
            nodes[0x12][1:] == (root, branch_slot, 1) and
            nodes[0x22][1:] == (root, branch_slot, 2))


def gesture(index):
    start = len(read_log())
    send(key('f5', True), rel('x', index), rel('y', -index), button(True))
    await_log(lambda log: re.search(rb'\[KBD\] usage=003[eE] down\n', log[start:]) and
              re.search(rb'\[PTR\] rel dev=\d+ code=0 value=' + str(index).encode() + rb'\n', log[start:]) and
              re.search(rb'\[PTR\] rel dev=\d+ code=1 value=-' + str(index).encode() + rb'\n', log[start:]) and
              re.search(rb'\[PTR\] btn dev=\d+ code=0 value=1\n', log[start:]), 'downstream key press, mouse move and press')
    send(key('f5', False), button(False))
    await_log(lambda log: re.search(rb'\[KBD\] usage=003[eE] up\n', log[start:]) and
              re.search(rb'\[PTR\] btn dev=\d+ code=0 value=0\n', log[start:]), 'downstream key and mouse release')


def add(driver, name, port, **properties):
    qmp('device_add', driver=driver, id=name, bus='xhci.0', port=port, **properties)


def attach_tree(suffix, drive):
    add('usb-hub', 'hub' + suffix, '1')
    add('usb-hub', 'branch' + suffix, '1.2')
    add('usb-kbd', 'keyboard' + suffix, '1.1')
    add('usb-mouse', 'mouse' + suffix, '1.2.1')
    add('usb-storage', 'storage' + suffix, '1.2.2', drive=drive)


try:
    if 'QMP' not in reply():
        raise RuntimeError('missing QMP greeting')
    qmp('qmp_capabilities')
    empty_boot = os.environ.get('USB_HUB_EMPTY_BOOT') == '1'
    if empty_boot:
        await_log(lambda log: b'type help + Enter' in log, 'empty xHCI controller and console', 22)
        attach_tree('', 'old')
    await_log(lambda log: routes(log) and all(mark in log for mark in
              (keyboard, mouse, b'type help + Enter')), 'HID and two levels of hub routing', 22)
    if not empty_boot:
        await_log(lambda log: b'[VFS-T] read=hello from vfs\n' in log and b'[VFS-T] done\n' in log,
                  'USB disk read/write through JFS', 14)
    boot = await_log(disk.search, 'first USB disk capacity')
    old_blocks, old_bdev, old_part = disk.search(boot).groups()
    if int(old_blocks) != 34 * 2048:
        raise RuntimeError(f'wrong boot USB capacity: {old_blocks!r}')
    type_word('help')
    await_log(lambda log: log.count(help_line) == 1, 'downstream keyboard console command')
    type_word('keys')
    await_log(lambda log: b'[KBD] usage=0028 up\n' in log, 'key trace enabled')
    gesture(9)

    # A held key must be released on unplug without a report from the device.
    start = len(read_log())
    send(key('f6', True))
    await_log(lambda log: re.search(rb'\[KBD\] usage=003[fF] down\n', log[start:]), 'key held before leaf unplug')
    qmp('device_del', id='keyboard')
    await_log(lambda log: b'[XHCI] Detached slot=' in log[start:] and
              re.search(rb'\[KBD\] usage=003[fF] up\n', log[start:]), 'key release on leaf unplug')
    send(rel('x', 21))
    await_log(lambda log: re.search(rb'\[PTR\] rel dev=\d+ code=0 value=21\n', log[start:]), 'sibling mouse after leaf unplug')
    add('usb-kbd', 'keyboard-new', '1.1')
    await_log(lambda log: log.count(keyboard) == 2, 'keyboard replug')
    gesture(11)

    start = len(read_log())
    send(button(True))
    await_log(lambda log: re.search(rb'\[PTR\] btn dev=\d+ code=0 value=1\n', log[start:]), 'held mouse button')
    qmp('device_del', id='hub')
    await_log(lambda log: log[start:].count(b'[XHCI] Detached slot=') == 5 and
              re.search(rb'\[PTR\] btn dev=\d+ code=0 value=0\n', log[start:]), 'subtree removal and button release')
    start = len(read_log())
    attach_tree('-final', 'new')
    log = await_log(lambda log: routes(log[start:]) and keyboard in log[start:] and
                    mouse in log[start:] and disk.search(log[start:]), 'subtree and disk replug')
    new_blocks, new_bdev, new_part = disk.search(log[start:]).groups()
    if int(new_blocks) != 37 * 2048 or old_bdev == new_bdev or old_part == new_part:
        raise RuntimeError('replacement USB disk did not get its own capacity and block identity')
    gesture(13)
    type_word('help')
    await_log(lambda log: log.count(help_line) == 2, 'keyboard command after subtree replug')

    # Replace only the nested branch while its upstream hub and sibling
    # keyboard remain live. The guest sees both edges in one change latch.
    start = len(read_log())
    held_key = rb'\[KBD\] usage=003[eE]'
    send(key('f5', True), button(True))
    await_log(lambda log: re.search(held_key + rb' down\n', log[start:]) and
              re.search(rb'\[PTR\] btn dev=\d+ code=0 value=1\n', log[start:]), 'held sibling key and branch mouse')
    qmp('stop')
    qmp('device_del', id='branch-final')
    add('usb-hub', 'branch-swap', '1.2')
    add('usb-mouse', 'mouse-swap', '1.2.1')
    qmp('cont')
    swapped = await_log(lambda log: mouse in log[start:] and
                        re.search(rb'\[PTR\] btn dev=\d+ code=0 value=0\n', log[start:]),
                        'replacement branch mouse and release of the old held button')
    hub_slot, root, _, _ = route_nodes(swapped[:start])[0]
    new_nodes = route_nodes(swapped[start:])
    if (set(new_nodes) != {2, 0x12} or new_nodes[2][1:] != (root, hub_slot, 2) or
            new_nodes[0x12][1:] != (root, new_nodes[2][0], 1) or keyboard in swapped[start:] or
            re.search(held_key + rb' up\n', swapped[start:]) or
            swapped[start:].count(b'[XHCI] Detached slot=') != 3):
        raise RuntimeError('nested branch swap did not preserve the upstream hub and sibling keyboard')
    start = len(swapped)
    send(key('f5', False))
    await_log(lambda log: re.search(held_key + rb' up\n', log[start:]), 'sibling key release after branch swap')
    gesture(15)

    # Alternate the real downstream port faster than its stable window, but
    # allow the guest to sample throughout. Keep input live on the sibling.
    start = len(read_log())
    button_event = rb'\[PTR\] btn dev=\d+ code=0 value='
    send(key('f5', True), button(True))
    held = await_log(lambda log: re.search(held_key + rb' down\n', log[start:]) and
                     re.search(button_event + rb'1\n', log[start:]), 'held input before connection churn')
    start = len(held)
    timeout = re.compile(rb'\[USB\] Hub debounce timeout slot=' + str(hub_slot).encode() + rb' port=2\n')
    qmp('device_del', id='branch-swap')
    began = time.monotonic()
    connected = False
    edge = 0
    while True:
        data = read_log()[start:]
        expired = timeout.search(data)
        if expired:
            break
        if b'KERNEL PANIC' in data or vm.poll() is not None or time.monotonic() - began > 5:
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
    if (time.monotonic() - began < 1.6 or address.search(during) or keyboard in during or
            during.count(b'[XHCI] Detached slot=') != 2 or
            len(re.findall(button_event + rb'0\n', during)) != 1 or re.search(held_key + rb' up\n', during) or
            not all(re.search(rb'\[KBD\] usage=003[fF] ' + state + rb'\n', during) for state in (b'down', b'up'))):
        raise RuntimeError('debouncing did not retire only the old subtree and keep the held sibling live')

    qmp('stop')
    if connected:
        qmp('device_del', id='churn')
    add('usb-hub', 'branch-stable', '1.2')
    add('usb-mouse', 'mouse-stable', '1.2.1')
    qmp('cont')
    stable = await_log(lambda log: mouse in log[start:], 'stable branch after debounce timeout')
    new_nodes = route_nodes(stable[start:])
    if (len(address.findall(stable[start:])) != 2 or set(new_nodes) != {2, 0x12} or
            new_nodes[2][1:] != (root, hub_slot, 2) or new_nodes[0x12][1:] != (root, new_nodes[2][0], 1) or
            keyboard in stable[start:] or re.search(held_key + rb' up\n', stable[start:]) or
            stable[start:].count(b'[XHCI] Detached slot=') != 2):
        raise RuntimeError('stable branch recovery changed the keyboard or leaked transient slots')
    start = len(stable)
    send(key('f5', False), button(False))
    await_log(lambda log: re.search(held_key + rb' up\n', log[start:]), 'physical sibling key release after churn')
    gesture(17)
    qmp('quit')
    if vm.wait(5) != 0:
        raise RuntimeError(f'QEMU exited with status {vm.returncode}')
    storage = 'first hotplug' if empty_boot else 'boot JFS I/O'
    print(f'PASS: downstream debounce timeout and recovery, live sibling HID, nested unplug releases, USB {storage} and replacement disk capacity')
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
    tail -n 35 "$W/qemu.log" "$W/serial.log" >&2 || true
    echo "USB hub logs: $W" >&2
    exit 1
fi
