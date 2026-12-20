"""Drive the same two display-bound USB seats under Linux and native RBT."""
from collections import Counter
import json
from pathlib import Path
import re
import subprocess
import sys
import time


# Usage on the RBT console, evdev code under Linux.
KEYS = {'shift': (0xe1, 42), 'f5': (0x3e, 63), 'f6': (0x3f, 64), 'f7': (0x40, 65)}


def key(name, down):
    return {'type': 'key', 'data': {'key': {'type': 'qcode', 'data': name}, 'down': down}}


def button(name, down):
    return {'type': 'btn', 'data': {'button': name, 'down': down}}


def move(kind, x, y):
    return [{'type': kind, 'data': {'axis': axis, 'value': value}}
            for axis, value in (('x', x), ('y', y))]


def verify(guest, serial, command):
    linux = guest == 'linux'
    vm = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)

    def reply():
        for line in vm.stdout:
            msg = json.loads(line)
            if 'event' not in msg:
                return msg
        raise RuntimeError('QMP disconnected')

    def qmp(op, **args):
        vm.stdin.write(json.dumps({'execute': op, 'arguments': args}) + '\n')
        vm.stdin.flush()
        result = reply()
        if 'return' not in result:
            raise RuntimeError(f'{op}: {result}')

    def send(device, *events):
        qmp('input-send-event', device=device, events=events)

    def await_log(check, description, seconds=5):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            log = serial.read_text(errors='replace').replace('\r', '') if serial.exists() else ''
            if 'KERNEL PANIC' in log or 'Kernel panic' in log or vm.poll() is not None:
                break
            if check(log):
                return log
            time.sleep(0.025)
        raise RuntimeError(f'{guest} did not report {description}')

    # Linux exposes each source separately. RBT has one logical keyboard and
    # pointer per controller: compare its edges against the union of held sets.
    held = {'panel': set(), 'dock': set()}
    expected = Counter()
    disconnect_releases = Counter()

    def check_state(source, keys, buttons, x=None, y=None, unplug=False):
        previous = held[source]
        current = set(keys) | set(buttons)
        other = held['panel' if source == 'dock' else 'dock']
        for name in previous ^ current:
            if not linux and name in other:
                continue
            device = source + '-key' if name in KEYS else ('tablet' if source == 'panel' else 'mouse')
            edge = (device if linux else 'usb', name, int(name in current))
            expected[edge] += 1
            # A disappearing evdev node can return ENODEV before userspace
            # reads all its releases. Require both gone markers instead.
            if linux and unplug:
                disconnect_releases[edge] += 1
        held[source] = current

        def matches(log):
            if unplug:
                if linux:
                    if not all(f'[EV] {name} gone\n' in log for name in ('dock-key', 'mouse')):
                        return False
                elif log.count('[XHCI] Detached slot=') != 3:
                    return False
            if x is not None:
                for axis, value in enumerate((x, y)):
                    if linux:
                        device = 'tablet 3' if source == 'panel' else 'mouse 2'
                        if f'[EV] {device} {axis} {value}\n' not in log:
                            return False
                    else:
                        kind = 'abs' if source == 'panel' else 'rel'
                        if not re.search(rf'\[PTR\] {kind} dev=\d+ code={axis} value={value}\n', log):
                            return False
            actual = Counter()
            if linux:
                codes = {ev: name for name, (_, ev) in KEYS.items()}
                codes.update({272: 'left', 273: 'right'})
                for dev, code, value in re.findall(r'\[EV\] ([\w-]+) 1 (\d+) ([01])\n', log):
                    if int(code) in codes:
                        actual[dev, codes[int(code)], int(value)] += 1
            else:
                usages = {usage: name for name, (usage, _) in KEYS.items()}
                for code, edge in re.findall(r'\[KBD\] usage=([\da-fA-F]+) (down|up)\n', log):
                    if int(code, 16) in usages:
                        actual['usb', usages[int(code, 16)], int(edge == 'down')] += 1
                for code, value in re.findall(r'\[PTR\] btn dev=\d+ code=([01]) value=([01])\n', log):
                    actual['usb', ('left', 'right')[int(code)], int(value)] += 1
            if actual - expected:
                raise RuntimeError(f'unexpected HID edges: {actual - expected}')
            return not (expected - actual - disconnect_releases)

        await_log(matches, f'{source} keys={keys} buttons={buttons} motion={x},{y} unplug={unplug}')

    try:
        if 'QMP' not in reply():
            raise RuntimeError('missing QMP greeting')
        qmp('qmp_capabilities')
        if linux:
            await_log(lambda s: all(f'[EV] {node} ready\n' in s for node in
                      ('panel-key', 'tablet', 'dock-key', 'mouse')), 'four evdev nodes', 24)
        else:
            await_log(lambda s: 'type help + Enter' in s and '[USB] Keyboard ready' in s, 'console', 24)
            for k in (*'keys', 'ret'):
                send('panel', key(k, True))
                send('panel', key(k, False))
            log = await_log(lambda s: '[KBD] usage=0028 up\n' in s, 'panel keyboard trace')
            if (log.count('[USB] Keyboard ready') != 2 or log.count('[USB] Tablet ready') != 1 or
                    log.count('[USB] Mouse ready') != 1):
                raise RuntimeError('both USB keyboards and both pointer types must be bound')

        def shared(down):
            return key('shift', down), key('f5', down), button('left', down)

        send('panel', *shared(True), *move('abs', 4133, 23217))
        check_state('panel', ['shift', 'f5'], ['left'], 4133, 23217)
        send('dock', *shared(True), key('f6', True), button('right', True), *move('rel', 19, -23))
        check_state('dock', ['shift', 'f5', 'f6'], ['left', 'right'], 19, -23)
        # The dock alone now holds shift, F5 and left. There must be no
        # logical release, even as the tablet moves and F7 changes state.
        send('panel', *shared(False), key('f7', True), *move('abs', 11771, 17417))
        check_state('panel', ['f7'], [], 11771, 17417)
        send('panel', *shared(True), key('f7', False), *move('abs', 13501, 15219))
        check_state('panel', ['shift', 'f5'], ['left'], 13501, 15219)
        # Physical removal sends no release report. Retire only F6/right;
        # releasing the surviving panel must still produce the shared ups.
        qmp('device_del', id='dock-hub')
        check_state('dock', [], [], unplug=True)
        send('panel', *shared(False), *move('abs', 17701, 9013))
        check_state('panel', [], [], 17701, 9013)
        qmp('quit')
        if vm.wait(timeout=4) != 0:
            raise RuntimeError(f'QEMU exited with status {vm.returncode}')
        print(f'PASS: {guest} dual USB keyboards, tablet + mouse, shared modifier/key/button, dock removal')
    finally:
        if vm.poll() is None:
            vm.terminate()
            try:
                vm.wait(timeout=4)
            except subprocess.TimeoutExpired:
                vm.kill()
                vm.wait()


if __name__ == '__main__':
    mode, path, *argv = sys.argv[1:]
    verify(mode, Path(path), argv)
