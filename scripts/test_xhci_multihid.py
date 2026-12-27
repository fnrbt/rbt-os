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
    dock_keyboard = 1
    dock_mouse = 1
    retired_slots = 0

    def check_state(source, keys, buttons, x=None, y=None, unplug=None):
        nonlocal retired_slots
        previous = held[source]
        keyboard = 'panel-key' if source == 'panel' else f'dock-key-{dock_keyboard}'
        pointer = 'tablet' if source == 'panel' else f'mouse-{dock_mouse}'
        if unplug:
            retired_slots += 3 if unplug == 'hub' else 1
        current = set(keys) | set(buttons)
        other = held['panel' if source == 'dock' else 'dock']
        for name in previous ^ current:
            if not linux and name in other:
                continue
            device = keyboard if name in KEYS else pointer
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
                    gone = (keyboard, pointer) if unplug == 'hub' else (pointer,)
                    if not all(f'[EV] {name} gone\n' in log for name in gone):
                        return False
                elif log.count('[XHCI] Detached slot=') != retired_slots:
                    return False
            if x is not None:
                for axis, value in enumerate((x, y)):
                    if linux:
                        device = 'tablet 3' if source == 'panel' else f'{pointer} 2'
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
                      ('panel-key', 'tablet', 'dock-key-1', 'mouse-1')), 'four evdev nodes', 24)
        else:
            # The panel can enter console commands while the dock hub is
            # still enumerating. Start the shared-hold trace with both seats.
            await_log(lambda s: 'type help + Enter' in s and s.count('[USB] Keyboard ready') >= 2
                      and '[USB] Mouse ready' in s and '[USB] Tablet ready' in s,
                      'console and both USB seats', 24)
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
        check_state('dock', [], [], unplug='hub')
        send('panel', *shared(False), *move('abs', 17701, 9013))
        check_state('panel', [], [], 17701, 9013)

        def attach_mouse():
            nonlocal dock_mouse
            dock_mouse += 1
            qmp('device_add', driver='usb-mouse', bus='xhci.0', port='1.3.2', id='dock-mouse')
            if linux:
                await_log(lambda s: f'[EV] mouse-{dock_mouse} ready\n' in s and
                          f'[EV] dock-key-{dock_keyboard} ready\n' in s, 'new dock evdev nodes')
            else:
                await_log(lambda s: s.count('[USB] Keyboard ready') == dock_keyboard + 1 and
                          s.count('[USB] Mouse ready') == dock_mouse, 'rebound USB HID interfaces')

        # Reuse the same hub, port paths and QEMU ids. The first report
        # repeats the keys left down by the old dock, with no neutral report.
        # Then unplug it again, this time keeping the panel's identical
        # holds down throughout removal AND rebinding.
        for dx, dy in ((-31, 17), (27, -11)):
            dock_keyboard += 1
            qmp('device_add', driver='usb-hub', bus='xhci.0', port='1.3', id='dock-hub')
            qmp('device_add', driver='usb-kbd', bus='xhci.0', port='1.3.1', id='dock-key', display='dock')
            attach_mouse()
            send('dock', *shared(True), key('f6', True), button('right', True), *move('rel', dx, dy))
            check_state('dock', ['shift', 'f5', 'f6'], ['left', 'right'], dx, dy)
            if dock_keyboard == 2:
                # Shared downs are silent in the merged stream. Tablet
                # motion cannot prove the panel keyboard processed F5.
                send('panel', *shared(True), key('f7', True), *move('abs', 17911, 9031))
                check_state('panel', ['shift', 'f5', 'f7'], ['left'], 17911, 9031)
                qmp('device_del', id='dock-hub')
                check_state('dock', [], [], unplug='hub')
        send('panel', *shared(False), key('f7', False), *move('abs', 18103, 9119))
        check_state('panel', [], [], 18103, 9119)
        # Remove just the mouse. The same-hub keyboard must stay live, and
        # the surviving tablet must continue to own left across replacement.
        send('panel', button('left', True), *move('abs', 18311, 9157))
        check_state('panel', [], ['left'], 18311, 9157)
        qmp('device_del', id='dock-mouse')
        check_state('dock', ['shift', 'f5', 'f6'], [], unplug='mouse')
        send('dock', key('f6', False), key('f7', True))
        check_state('dock', ['shift', 'f5', 'f7'], [])
        attach_mouse()
        send('dock', button('right', True), *move('rel', 37, -29))
        check_state('dock', ['shift', 'f5', 'f7'], ['right'], 37, -29)
        send('panel', button('left', False), *move('abs', 19001, 9991))
        check_state('panel', [], [], 19001, 9991)
        send('dock', key('shift', False), key('f5', False), key('f7', False),
             button('right', False), *move('rel', -43, 11))
        check_state('dock', [], [], -43, 11)
        qmp('quit')
        if vm.wait(timeout=4) != 0:
            raise RuntimeError(f'QEMU exited with status {vm.returncode}')
        print(f'PASS: {guest} dual USB keyboards, tablet + mouse, shared holds, two dock replugs and mouse replug')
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
