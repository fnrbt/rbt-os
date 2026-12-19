#!/usr/bin/env python3
"""Drive two nested Xorg sessions through native compositor input and scanout."""
from contextlib import ExitStack
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import time

from PIL import Image, ImageChops

sys.path.insert(0, str(Path(__file__).resolve().parent))
from drive import Display, qmp, qmp_session, stop_process

COLORS = tuple([255 if i == c else 0 for c in color for i in range(256)]
               for color in ((0xe9, 0x43, 0x27), (0x4d, 0xc2, 0x7a)))
INITIAL = (400, 300)
GROWN = ((432, 352), (512, 384))
REPLY = re.compile(r'^\[G([01])\] HV-XTERM ([01]) ([12]) ([a-z]{1,8}) ([a-z]{1,8}) ([1-9][0-9]*)$')


def check_transcript(text, expected):
    actual = []
    last = {}
    replay = {}
    for line in text.splitlines():
        # Linux can replay the last printk when emitting a warning. Require
        # its explicit marker and the identical boot/sequence on that guest.
        # A second PTY submission always has a new sequence, even for "go".
        if line.startswith(('[G0] ', '[G1] ')):
            source = line[:4]
            if line[5:] == '** replaying previous printk message **':
                replay[source] = last.get(source)
                continue
            if replay.pop(source, None) == line:
                continue
            last[source] = line
        if 'HV-XTERM ' not in line:
            continue
        record = REPLY.fullmatch(line)
        if record is None or record[1] != record[2]:
            raise RuntimeError(f'wrong terminal record source: {line}')
        actual.append((int(record[1]), int(record[3]), record[4], record[5], int(record[6])))
    if actual != expected:
        raise RuntimeError(f'terminal input leaked, duplicated, or lost: {actual!r} != {expected!r}')


class Desktop(Display):
    def update(self):
        end = super().update()
        if 'HV-MANAGED-FAIL' in self.text:
            raise RuntimeError('managed Linux guest reported a failure')
        return end

    def viewports(self, sizes, stage):
        end = min(self.deadline, time.monotonic() + 15)
        boxes = []
        name = stage + '.ppm'
        while time.monotonic() < end:
            self.update()
            qmp(self.stream, 'screendump', filename=name)
            boxes.clear()
            with Image.open(name) as image:
                for lut in COLORS:
                    r, g, b = image.point(lut).split()
                    boxes.append(ImageChops.multiply(ImageChops.multiply(r, g), b).getbbox())
            if tuple((b[2] - b[0], b[3] - b[1]) if b else None for b in boxes) == sizes:
                return boxes
            time.sleep(.1)
        raise RuntimeError(f'{stage}: expected simultaneous viewport sizes {sizes}, got {boxes}')

    def resize(self, guest, box):
        x, y, x1, y1 = box
        w, h = GROWN[guest]
        start = self.update()
        self.move(x1 - 2, y1 + 1)
        self.button(True)
        self.move(x + w - 2, y + h + 1)
        self.button(False)
        self.wait(rf'^\[G{guest}\] HV-DESKTOP-SIZE {w} {h}$', start)

    def transact(self, box, record):
        guest, boot, word, prior, sequence = record
        self.focus(box)
        # The compositor title only selects the VM. Click within the X
        # terminal as well so the guest window manager gives it key focus.
        x, y, _, _ = box
        self.move(x + 80, y + 100)
        self.button(True)
        self.button(False)
        start = self.update()
        for key in (*word, 'ret'):
            self.key(key, True)
            self.key(key, False)
        self.wait(rf'^\[G{guest}\] HV-XTERM {guest} {boot} {word} {prior} {sequence}$', start)

    def exercise(self):
        expected = []

        def send(box, guest, boot, word, prior):
            sequence = 1 + sum(row[:2] == (guest, boot) for row in expected)
            row = (guest, boot, word, prior, sequence)
            self.transact(box, row)
            expected.append(row)

        for guest in (0, 1):
            self.wait(rf'^\[G{guest}\] HV-X-DESKTOP-READY {guest} 1 400x300$', seconds=60)
            self.wait(rf'^\[G{guest}\] HV-XTERM-READY {guest} 1$', seconds=60)
        a, b = self.viewports((INITIAL, INITIAL), 'x-before')
        self.wait(r'^\[MANAGER\] ready both$', seconds=40)
        # Gate the ordinary graphical manager's pre-reset progress window
        # until both real X clients have received input and changed mode.
        send(b, 1, 1, 'hold', 'empty')
        send(a, 0, 1, 'amber', 'empty')
        send(b, 1, 1, 'cedar', 'empty')
        self.resize(0, a)
        self.resize(1, b)
        grown_a, grown_b = self.viewports(GROWN, 'x-resized')
        if (grown_a[:2], grown_b[:2]) != (a[:2], b[:2]):
            raise RuntimeError('resizing moved a desktop')
        send(grown_a, 0, 1, 'maple', 'amber')
        send(grown_b, 1, 1, 'go', 'cedar')
        self.wait(r'^\[MANAGER\] reset 0$', seconds=45)
        started = time.monotonic_ns()
        self.wait(r'^\[G0\] HV-X-DESKTOP-READY 0 2 400x300$', seconds=60)
        self.wait(r'^\[G0\] HV-XTERM-READY 0 2$', seconds=60)
        elapsed = (time.monotonic_ns() - started) // 1_000_000
        if self.viewports((INITIAL, GROWN[1]), 'x-recovered') != [a, grown_b]:
            raise RuntimeError('reset inherited the retired viewport or changed the live sibling')
        # A new xterm must not remember maple. The sibling xterm must
        # remember cedar and still receive native input after the reboot.
        send(a, 0, 2, 'fir', 'empty')
        send(grown_b, 1, 1, 'birch', 'cedar')
        send(a, 0, 2, 'go', 'fir')
        self.wait(r'^\[MANAGER\] destroyed 0$', seconds=30)
        if self.viewports((None, GROWN[1]), 'x-survivor') != [None, grown_b]:
            raise RuntimeError('destroying guest 0 changed guest 1 viewport')
        send(grown_b, 1, 1, 'pine', 'birch')
        self.wait(r'^\[MANAGER\] PASS$', seconds=35)
        check_transcript(self.text, expected)
        print(f'PASS: two Xorg desktops; guest 0 reset to fresh xterm in {elapsed} ms '
              'from observed reset acknowledgement; guest 1 kept its X mode and app state', flush=True)


def main(work, seconds, *command):
    os.chdir(work)
    deadline = time.monotonic() + int(seconds)
    sock = Path('qmp.sock')
    sock.unlink(missing_ok=True)
    with ExitStack() as stack:
        stack.callback(sock.unlink, missing_ok=True)
        log = stack.enter_context(open('serial.log', 'w+b'))
        output = stack.enter_context(open('qemu.out', 'wb'))
        proc = subprocess.Popen([*command, '-serial', 'file:serial.log', '-qmp',
                                           'unix:qmp.sock,server=on,wait=off'],
                                stdout=output, stderr=subprocess.STDOUT)
        stack.callback(stop_process, proc)
        desktop = Desktop(proc, qmp_session(proc, stack, deadline), log, None, deadline)
        try:
            desktop.exercise()
            qmp(desktop.stream, 'quit')
            if proc.wait(timeout=5) != 0:
                raise RuntimeError(f'QEMU exit {proc.returncode}')
        except Exception:
            print(desktop.text[-5000:], file=sys.stderr)
            raise


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        main(*sys.argv[1:])
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        sys.exit(f'FAIL: managed Xorg: {error}')
