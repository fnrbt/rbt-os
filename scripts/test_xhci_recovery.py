"""Headless Q35 xHCI test transport. QMP supplies input and USB hotplug only."""
import json
from pathlib import Path
from queue import Empty, Queue
import re
import subprocess
import sys
import threading
import time


def verify(mode, pointer, serial, command):
    vm = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
    replies = Queue()
    events = Queue()

    def monitor():
        for line in vm.stdout:
            packet = json.loads(line)
            if 'event' in packet:
                events.put(packet)
            else:
                replies.put(packet)

    threading.Thread(target=monitor, daemon=True).start()

    def qmp(name, **arguments):
        vm.stdin.write(json.dumps({'execute': name, 'arguments': arguments}) + '\n')
        vm.stdin.flush()
        response = replies.get(timeout=5)
        if 'return' not in response:
            raise RuntimeError(f'{name}: {response}')

    def key(name, down):
        return {'type': 'key', 'data': {'down': down, 'key': {'type': 'qcode', 'data': name}}}

    def button(name, down):
        return {'type': 'btn', 'data': {'button': name, 'down': down}}

    def gesture(name, delta):
        absolute = pointer == 'tablet'
        axes = 'abs' if absolute else 'rel'
        x, y = (701 * delta, 32767 - 601 * delta) if absolute else (delta, -delta)
        qmp('input-send-event', events=[
            key(name, True),
            {'type': axes, 'data': {'axis': 'x', 'value': x}},
            {'type': axes, 'data': {'axis': 'y', 'value': y}},
            button('left', True), button('wheel-up', True)])
        qmp('input-send-event', events=[button('wheel-up', False)])

    def release(name):
        qmp('input-send-event', events=[key(name, False), button('left', False)])

    def serial_text():
        return serial.read_text(errors='replace').replace('\r', '') if serial.exists() else ''

    deadline = time.monotonic() + 36

    def await_log(predicate, marker):
        while time.monotonic() < deadline:
            log = serial_text()
            if predicate(log):
                return log
            if 'KERNEL PANIC' in log or 'Kernel panic' in log or vm.poll() is not None:
                break
            time.sleep(0.03)
        raise RuntimeError(f'guest did not report {marker!r}')

    def await_line(marker):
        return await_log(lambda log: marker in log, marker)

    def unplug():
        qmp('device_del', id='stick-a')
        while time.monotonic() < deadline:
            try:
                packet = events.get(timeout=max(0, deadline - time.monotonic()))
            except Empty:
                break
            if packet['event'] == 'DEVICE_DELETED':
                if packet['data'].get('device') == 'stick-a':
                    return
                if packet['data']['path'].startswith('/machine/peripheral/stick-a/'):
                    continue  # usb-storage's SCSI child was deleted first
            raise RuntimeError(f'unexpected event while unplugging: {packet}')
        raise RuntimeError('QEMU did not delete the first USB storage device')

    def check_s3():
        power_events = []
        while not events.empty():
            event = events.get_nowait()['event']
            if event in ('SUSPEND', 'WAKEUP'):
                power_events.append(event)
        if power_events != ['SUSPEND', 'WAKEUP']:
            raise RuntimeError(f'expected a real Q35 RTC S3 cycle, saw {power_events}')

    try:
        if 'QMP' not in replies.get(timeout=5):
            raise RuntimeError('missing QMP handshake')
        qmp('qmp_capabilities')
        stage_events = (('boot', 'f6', 19), ('reset', 'f7', 29), ('resume', 'f8', 39))
        linux = mode == 'linux'
        prefix = '[LINUX XHCI]' if linux else '[USB RECOVERY]'
        if linux:
            for stage, name, delta in stage_events:
                await_line(f'[LINUX XHCI] {stage} input\n')
                gesture(name, delta)
                await_line(f'[LINUX XHCI] {stage} held\n')
                release(name)
                verdict = re.compile(rf'\[LINUX XHCI\] {stage} (\d+-1)\.1 \1\.2\.1 \1\.2\.2 disk=259 hid={pointer}\n')
                await_log(verdict.search, f'Linux {stage} topology/I/O verdict')
        else:
            previous = None
            for stage, name, delta in stage_events:
                await_line(f'[USB RECOVERY] {stage} input\n')
                if previous is not None:
                    release(previous)
                gesture(name, delta)
                previous = name
        await_line(f'{prefix} unplug ready\n')
        check_s3()
        unplug()
        await_line(f'{prefix} stale read rejected absent\n')
        if not linux:
            await_line(f'{prefix} absent release\n')
            release('f8')
        await_line(f'{prefix} absent input\n')
        gesture('f9', 43)
        if linux:
            await_line(f'{prefix} absent held\n')
            release('f9')
        await_line(f'{prefix} replug ready\n')
        qmp('device_add', driver='usb-storage', id='stick-b', bus='xhci.0', port='1.2.2',
            drive='medium-b', serial='FSCRECOVERY-B')
        await_line(f'{prefix} stale read rejected reattached\n')
        await_line(f'{prefix} replacement disk blocks=259 capacity=71680\n')
        if not linux:
            await_line(f'{prefix} reattached release\n')
            release('f9')
        await_line(f'{prefix} reattached input\n')
        gesture('f10', 45)
        if linux:
            await_line(f'{prefix} reattached held\n')
            release('f10')
        log = await_line(f'{prefix} pass\n')
        if not linux:
            if log.count(f'[USB] {pointer.capitalize()} ready\n') != 3 or log.count('[USB] Keyboard ready\n') != 3:
                raise RuntimeError(f'{pointer} not bound in every controller epoch')
            disks = re.findall(r'\[USB RECOVERY\] disk phase=(\d+) generation=(\d+) blocks=259\n', log)
            if [int(phase) for phase, _ in disks] != [0, 1, 2] or len({generation for _, generation in disks}) != 1:
                raise RuntimeError('multi-block disk I/O did not retain its generation across reset and S3')
            if log.count('[XHCI] Reset OK') != 3 or log.count('[XHCI] Detached slot=') != 11:
                raise RuntimeError('expected the two recovery teardowns and one isolated storage removal')
            unplug_log, replug_log = log.split('[USB RECOVERY] unplug ready\n', 1)[1].split(
                '[USB RECOVERY] replug ready\n', 1)
            detach = re.findall(r'\[XHCI\] Detached slot=(\d+) parent=(\d+) port=(\d+)', unplug_log)
            if len(detach) != 1 or detach[0][2] != '2' or detach[0][1] == '0' or '[XHCI] Addressed' in unplug_log:
                raise RuntimeError('USB storage was not retired alone while absent')
            if not re.search(rf'\[XHCI\] Addressed slot=\d+ root=\d+ route=(?:0x)?0*22 parent={detach[0][1]} port=2\b',
                             replug_log):
                raise RuntimeError('replacement did not enumerate at the same downstream port')
            if '[XHCI] Retired two pending pre-reset command completions' not in log:
                raise RuntimeError('no hardware-written stale event retired')
            routes = re.findall(r'\[XHCI\] Addressed slot=\d+ root=(\d+) route=(?:0x)?([0-9a-fA-F]+)', log)
            if len(routes) != 16 or int(routes[15][1], 16) != 0x22 or len({root for root, _ in routes}) != 1 or any(
                    {int(route, 16) for _, route in routes[i:i+5]} != {0, 1, 2, 0x12, 0x22}
                    for i in range(0, 15, 5)):
                raise RuntimeError('nested routes were not enumerated once in every controller epoch')
        qmp('quit')
        if vm.wait(timeout=4) != 0:
            raise RuntimeError(f'QEMU exited with status {vm.returncode}')
        for line in log.splitlines():
            if line.startswith(('[LINUX XHCI]', '[USB RECOVERY]')):
                print(line)
    finally:
        if vm.poll() is None:
            vm.kill()
            vm.wait()


if __name__ == '__main__':
    mode, pointer, path, *command = sys.argv[1:]
    verify(mode, pointer, Path(path), command)
