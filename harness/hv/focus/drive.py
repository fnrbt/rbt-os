"""Headless QMP input, real evdev reports, and pixel-exact DRM scanouts."""
from contextlib import ExitStack
import os
from pathlib import Path
import re
import socket
import struct
import subprocess
import sys
import time

from PIL import Image, ImageChops, ImageDraw

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / 'scripts/storage'))
from qemu_session import qmp, qmp_session, stop_process

WIDTH, HEIGHT = 400, 300
RESIZED = (512, 384)
BASE = ('#e94327', '#4dc27a')
PATCH = (((24, 36, 60, 58), '#2c79e5'), ((189, 154, 216, 184), '#f0bb26'))
BAD = re.compile(r'HV-FOCUS-FAIL|\[MANAGER\] (?:FAIL|mismatch|progress failed)|'
                 r'KERNEL PANIC|\[PANIC\]|Kernel panic|Oops:|soft lockup')


class Display:
    def __init__(self, proc, stream, log, trace, deadline):
        self.proc, self.stream, self.log, self.trace = proc, stream, log, trace
        self.deadline = deadline
        self.text = ''
        self.pos = None

    def update(self):
        self.text += self.log.read().decode('ascii', 'replace').replace('\r', '')
        if error := BAD.search(self.text):
            raise RuntimeError(error[0])
        if self.proc.poll() is not None:
            raise RuntimeError(f'QEMU exited (rc={self.proc.returncode})')
        return len(self.text)

    def wait(self, pattern, start=0, seconds=15):
        end = min(self.deadline, time.monotonic() + seconds)
        while time.monotonic() < end:
            self.update()
            if found := re.search(pattern, self.text[start:], re.M):
                return found
            time.sleep(.05)
        raise RuntimeError(f'timed out waiting for {pattern}')

    def send(self, *events):
        qmp(self.stream, 'input-send-event', events=list(events))
        time.sleep(.04)

    def key(self, name, down):
        self.send({'type': 'key', 'data': {'key': {'type': 'qcode', 'data': name}, 'down': down}})

    def tap(self, name):
        pos = self.update()
        self.key(name, True)
        self.key(name, False)
        return pos

    def button(self, down):
        self.send({'type': 'btn', 'data': {'button': 'left', 'down': down}})

    def move(self, x, y):
        # Native input uses QEMU's relative PS/2 mouse. Rebase once against
        # the clipped top-left, then send bounded deltas without acceleration.
        def rel(dx, dy):
            self.send(*({'type': 'rel', 'data': {'axis': axis, 'value': d}}
                        for axis, d in zip('xy', (dx, dy)) if d))
        if self.pos is None:
            for _ in range(17):
                rel(-100, -100)
            self.pos = (0, 0)
        dx, dy = x - self.pos[0], y - self.pos[1]
        while dx or dy:
            sx, sy = (max(-100, min(100, d)) for d in (dx, dy))
            rel(sx, sy)
            dx, dy = dx - sx, dy - sy
        self.pos = (x, y)

    def focus(self, rect):
        x, y, _, _ = rect
        self.move(x + 30, y - 10)
        self.button(True)
        self.button(False)

    def shot(self):
        qmp(self.stream, 'screendump', filename='screen.ppm')
        with Image.open('screen.ppm') as image:
            return image.convert('RGB')

    def viewport(self, guest):
        color = tuple(bytes.fromhex(BASE[guest][1:]))
        end = min(self.deadline, time.monotonic() + 15)
        while time.monotonic() < end:
            self.update()
            image = self.shot()
            # Match the guest's unique baseline color, not creation order.
            lut = [int(i == c) * 255 for c in color for i in range(256)]
            r, g, b = image.point(lut).split()
            rect = ImageChops.multiply(ImageChops.multiply(r, g), b).getbbox()
            if rect and (rect[2] - rect[0], rect[3] - rect[1]) == (WIDTH, HEIGHT):
                return rect
            time.sleep(.1)
        raise RuntimeError(f'guest {guest} has no visible {WIDTH}x{HEIGHT} scanout')

    def pixels(self, rect, guest, patches=(), full=False):
        x, y, x1, y1 = rect
        expected = Image.new('RGB', (x1 - x, y1 - y), BASE[guest])
        for patch in patches:
            box, color = PATCH[patch - 1]
            ImageDraw.Draw(expected).rectangle(box, fill=color)
        end = min(self.deadline, time.monotonic() + 12)
        while time.monotonic() < end:
            self.update()
            image = self.shot()
            if (not full or image.size == expected.size) and not ImageChops.difference(
                    image.crop(rect), expected).getbbox():
                return
            time.sleep(.1)
        raise RuntimeError(f'guest {guest} pixels differ at {rect}, patches={patches}')

    def damage(self, rect, guest, patch, expected, full=False):
        # The outer device model independently reports the rectangle that
        # crossed the real display transport. Pixel equality alone would
        # also pass if every small update repainted the complete surface.
        with self.trace.open() as trace:
            trace.seek(0, os.SEEK_END)
            self.wait(rf'HV-FOCUS-DAMAGE {guest} {patch}$', self.tap('ab'[patch - 1]))
            self.pixels(rect, guest, expected, full=full)
            (x, y, x1, y1), _ = PATCH[patch - 1]
            clip = (rect[0] + x, rect[1] + y, x1 - x + 1, y1 - y + 1)
            flushed = [(int(a), int(b), int(w), int(h)) for w, h, a, b in re.findall(
                r'virtio_gpu_cmd_res_flush res 0x[0-9a-f]+, w (\d+), h (\d+), x (\d+), y (\d+)$',
                trace.read(), re.M)]
            # Stock Linux may upload/flush the whole dumb buffer. The
            # managed path must narrow it to the actual changed pixels.
            screen = (0, 0, rect[2], rect[3])
            if clip not in flushed and not (full and screen in flushed):
                raise RuntimeError(f'guest {guest}: expected flushed clip {clip}, got {flushed}')

    def pointer(self, guest, rect, dx, dy):
        x, y, x1, y1 = rect
        start = self.update()
        self.move(x + dx, y + dy)
        coords = (dx * 32767 // (x1 - x - 1), dy * 32767 // (y1 - y - 1))
        self.wait(rf'HV-FOCUS-POINTER {guest} {coords[0]} {coords[1]}$', start)
        if re.search(rf'HV-FOCUS-POINTER {1 - guest} ', self.text[start:]):
            raise RuntimeError('pointer leaked to the other guest')

    def nested(self):
        for guest in (0, 1):
            self.wait(rf'HV-FOCUS-READY {guest}$', seconds=40)
        a, b = (self.viewport(guest) for guest in (0, 1))
        self.focus(b)
        self.wait(r'^\[MANAGER\] ready both$', seconds=40)
        # The acceptance manager will pause and reset guest 0 after ten
        # more beats from guest 1. Hold that milestone during the UI proof.
        self.wait(r'HV-FOCUS-KEY 1 87 1$', self.tap('f11'))
        start = self.update()
        self.focus(a)
        self.pointer(0, a, 114, 81)
        self.key('shift', True)
        self.wait(r'HV-FOCUS-KEY 0 42 1$', start)
        self.focus(b)
        self.wait(r'HV-FOCUS-KEY 0 42 0$', start)
        self.pointer(1, b, 126, 90)
        self.damage(b, 1, 2, (2,))
        self.key('shift', False)
        self.pixels(a, 0)

        self.focus(a)
        self.damage(a, 0, 1, (1,))
        self.pointer(0, a, 175, 116)
        press = self.update()
        self.button(True)
        self.wait(r'HV-FOCUS-KEY 0 272 1$', press)
        # The compositor owns the mouse grab. Moving across another guest
        # cannot redirect a release. Revoke focus using the host shortcut.
        for key, down in (('ctrl', True), ('alt', True), ('esc', True),
                          ('esc', False), ('alt', False), ('ctrl', False)):
            self.key(key, down)
        self.wait(r'HV-FOCUS-KEY 0 272 0$', press)
        self.button(False)
        self.focus(b)
        self.update()
        timeline = self.text[start:]
        for code, guest, actions in ((42, 0, ['1', '0']), (30, 0, ['1', '0']),
                                     (48, 1, ['1', '0']), (272, 0, ['1', '0'])):
            found = re.findall(rf'HV-FOCUS-KEY ([01]) {code} ([012])$', timeline, re.M)
            if found != [(str(guest), action) for action in actions]:
                raise RuntimeError(f'cross-guest/held input for {code}: {found}')
        print('PASS: separate keyboard/tablet focus and synthetic releases', flush=True)

        def resize(rect, w, h):
            x, y, x1, y1 = rect
            pos = self.update()
            self.move(x1 - 2, y1 + 1)
            self.button(True)
            self.move(x + w - 2, y + h + 1)
            self.button(False)
            self.wait(rf'HV-FOCUS-MODE 1 {w} {h}$', pos)
            self.wait(rf'^\[GFX\] guest viewport {x} {y} {w} {h}$', pos)
            return x, y, x + w, y + h

        old = b
        b = resize(b, *RESIZED)
        self.pixels(b, 1)
        self.pointer(1, b, 287, 215)
        self.damage(b, 1, 1, (1,))
        self.damage(b, 1, 2, (1, 2))
        b = resize(b, WIDTH, HEIGHT)
        if b != old:
            raise RuntimeError(f'resize did not retain window origin: {old} -> {b}')
        self.pixels(b, 1)
        self.pixels(a, 0, (1,))
        if re.findall(r'HV-FOCUS-MODE 0 (\d+) (\d+)$', self.text, re.M) != [('400', '300')]:
            raise RuntimeError('resizing guest 1 also changed guest 0 mode')
        print('PASS: independent grow/restore, coordinate scaling, and exact clipped damage', flush=True)
        self.tap('f12')
        self.wait(r'^\[MANAGER\] PASS$', seconds=30)

    def oracle(self, guest):
        self.wait(rf'HV-FOCUS-READY {guest}$', seconds=25)
        self.pixels((0, 0, WIDTH, HEIGHT), guest, full=True)
        start = self.update()
        self.send({'type': 'abs', 'data': {'axis': 'x', 'value': 16000}},
                  {'type': 'abs', 'data': {'axis': 'y', 'value': 23000}})
        self.wait(rf'HV-FOCUS-POINTER {guest} 16000 23000$', start)
        self.button(True)
        self.button(False)
        self.wait(rf'HV-FOCUS-KEY {guest} 272 0$', start)
        with socket.socket(socket.AF_UNIX) as rfb:
            rfb.settimeout(5)
            rfb.connect('rfb.sock')
            with rfb.makefile('rb') as wire:
                if wire.read(12) != b'RFB 003.008\n':
                    raise RuntimeError('unexpected RFB protocol')
                rfb.sendall(b'RFB 003.008\n')
                if 1 not in wire.read(wire.read(1)[0]):
                    raise RuntimeError('RFB no-auth is unavailable')
                rfb.sendall(b'\x01')
                if wire.read(4) != bytes(4):
                    raise RuntimeError('RFB handshake failed')
                rfb.sendall(b'\x01')
                header = wire.read(24)
                wire.read(struct.unpack_from('>I', header, 20)[0])
                rfb.sendall(struct.pack('>BBHi', 2, 0, 1, -308))
                for w, h in (RESIZED, (WIDTH, HEIGHT)):
                    pos = self.update()
                    rfb.sendall(struct.pack('>BBHHBBIHHHHI', 251, 0, w, h, 1, 0,
                                            0, 0, 0, w, h, 0))
                    self.wait(rf'HV-FOCUS-MODE {guest} {w} {h}$', pos)
                    self.pixels((0, 0, w, h), guest, full=True)
                    self.damage((0, 0, w, h), guest, 1, (1,), full=True)
                    self.damage((0, 0, w, h), guest, 2, (1, 2), full=True)
        print(f'PASS: stock Linux guest {guest} evdev, UI resize/restore and damaged pixels', flush=True)


def run(guest, deadline, command):
    label = 'nested' if guest is None else f'oracle-{guest}'
    for path in ('qmp.sock', 'rfb.sock'):
        Path(path).unlink(missing_ok=True)
    with ExitStack() as stack:
        trace = Path(label + '.out')
        output = stack.enter_context(trace.open('wb'))
        log = stack.enter_context(open(label + '.log', 'w+b'))
        args = ['-display', 'none', '-monitor', 'none', '-no-reboot', '-serial', 'file:' + log.name,
                '-qmp', 'unix:qmp.sock,server=on,wait=off', '-trace', 'enable=virtio_gpu_cmd_res_flush']
        if guest is not None:
            args += ['-append', f'rdinit=/init console=ttyS0 printk.time=0 quiet fbcon=map:9 focus_id={guest}']
        proc = subprocess.Popen(command + args, stdout=output, stderr=subprocess.STDOUT)
        stack.callback(stop_process, proc)
        display = Display(proc, qmp_session(proc, stack, deadline), log, trace, deadline)
        try:
            if guest is None:
                display.nested()
            else:
                display.oracle(guest)
            qmp(display.stream, 'quit')
            if proc.wait(timeout=5) != 0:
                raise RuntimeError(f'{label}: QEMU exit {proc.returncode}')
        except Exception:
            print(display.text[-5000:], file=sys.stderr)
            raise


if __name__ == '__main__':
    mode, work, seconds, *cmd = sys.argv[1:]
    os.chdir(work)
    deadline = time.monotonic() + int(seconds)
    for guest in (0, 1) if mode == 'oracle' else (None,):
        run(guest, deadline, cmd)
    Path('screen.ppm').unlink()
