#!/usr/bin/env python3
"""Drive the two hosted engine GDI surfaces and witness the real scanout."""
from contextlib import ExitStack
from itertools import product
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import time

from PIL import Image, ImageChops

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parent / 'storage'))
from composit_qmp import active
from qemu_session import qmp, qmp_session, stop_process


SCREEN = (1920, 1080)
SIZES = ((1024, 768), (800, 600))
START = ((0x70, 0x35, 0x12), (0x32, 0x61, 0xc2))
END = ((0x36, 0x7d, 0x42), (0x8c, 0x45, 0x95))
BLACK = (0, 0, 0)
LUTS = {value: [255 if i == value else 0 for i in range(256)]
        for color in START + END + (BLACK,) for value in color}
FRAME = 5
TITLE = 23
# Composit.Desktop.Scene.cursor: twelve-pixel arrow, hot spot (0,0).
# Mask only opaque pixels so client data between the arrow and stem counts.
CURSOR = Image.new('L', (12, 19))
for y in range(12):
    CURSOR.paste(255, (0, y, y + 1, y + 1))
for y, width in enumerate((12, 8, 4, 3, 2), 12):
    CURSOR.paste(255, (0, y, width, y + 1))
CURSOR.paste(255, (5, 14, 9, 16))
CURSOR.paste(255, (6, 16, 10, 18))
CURSOR.paste(255, (7, 18, 9, 19))
PASS = b'[PAGER] concurrent executive namespaces PASS\n'
DONE = (b'[PAGER] report mode=10 word=0x000000000c200102\n',
        b'[PAGER] report mode=11 word=0x000000000c200000\n')
BAD = re.compile(rb'\[PAGER\][^\n]*\b(?:FAIL|failed|denied)\b[^\n]*|'
                 rb'\[COMP\] failed argument=1[01]\b[^\n]*|KERNEL PANIC|\[PANIC\]|\*\*\* system halted')
LAST = Path('last.ppm')


def inset(box, n):
    x, y, r, b = box
    return x + n, y + n, r - n, b - n


def frame(box):
    x, y, r, b = box
    return x - FRAME, y - TITLE, r + FRAME, b + FRAME


def close_point(origin):
    x, y = origin
    return x + 9, y - 11


def origins(bounds, size):
    # Either side of each axis can survive clipping by the other window.
    x, y, r, b = bounds
    w, h = size
    if r - x > w - 2 or b - y > h - 2:
        return
    for l, t in product({x - 1, r + 1 - w}, {y - 1, b + 1 - h}):
        if 0 <= l <= SCREEN[0] - w and 0 <= t <= SCREEN[1] - h:
            yield l, t, l + w, t + h


def exclusive_center(box, other):
    """Pick interior that stays clickable under either stacking order."""
    x, y, r, b = inset(box, 12)
    u, v, s, t = frame(other)
    if r <= u or s <= x or b <= v or t <= y:
        return (x + r) // 2, (y + b) // 2
    candidates = ((x, y, u, b), (s, y, r, b), (x, y, r, v), (x, t, r, b))
    valid = (p for p in candidates if p[2] - p[0] >= 16 and p[3] - p[1] >= 16)
    best = max(valid, key=lambda p: (p[2] - p[0]) * (p[3] - p[1]), default=None)
    if best is not None:
        l, top, right, bottom = best
        return (l + right) // 2, (top + bottom) // 2
    return None


def cursor_at(image, point):
    x, y = point
    return (image.getpixel((x, y)) == BLACK and image.getpixel((x + 11, y + 11)) == BLACK
            and image.getpixel((x + 7, y + 18)) == BLACK
            and image.getpixel((x + 1, y + 2)) == (255, 255, 255)
            and image.getpixel((x + 7, y + 17)) == (255, 255, 255))


def shadow_pixels(image, missing, above, color):
    """Only the rear client can be tinted, and only by the foreground Motif halo."""
    bounds = missing.getbbox()
    if bounds is None:
        return True
    if above is None:
        return False
    x, y, r, b = frame(above)
    # Largest shadow: radius 56, three passes, offset (0, 20).
    if bounds[0] < x - 168 or bounds[1] < y - 148 or bounds[2] > r + 168 or bounds[3] > b + 188:
        return False
    # Two black shadows attenuate the underlying RGB together. The accent
    # adds a fraction of (92,149,219), not an arbitrary change of hue.
    patch = image.crop(bounds)
    patch.paste(color, mask=ImageChops.invert(missing.crop(bounds)))
    # Check whether a single transmission factor works for all three
    # channels, with the renderer's quantised (0..40/255) glow coverage.
    # Each of the six box passes truncates by less than one level.
    def shaded(rgb):
        if color == BLACK:
            return 0 <= rgb[0] <= rgb[1] <= rgb[2] <= 35
        for tint in range(41):
            lo, hi = .4, 1 - tint / 255
            for p, c, g in zip(rgb, color, (92, 149, 219)):
                value = p - g * tint / 255
                lo, hi = max(lo, (value - 7) / c), min(hi, (value + 7) / c)
                if lo > hi:
                    break
            else:
                return True
        return False

    samples = patch.getcolors(16384)
    return samples is not None and all(shaded(rgb) for _, rgb in samples)


def surface_boxes(image, colors, cursor, boxes=None, focus=None):
    """Check exact GDI fills, except for cursor, occlusion and the rear client's shadow."""
    if focus is not None and not active(image, boxes[focus][:2]):
        return None
    channels = image.split()

    def mask(color):
        red, green, blue = (channel.point(LUTS[c]) for channel, c in zip(channels, color))
        return ImageChops.darker(ImageChops.darker(red, green), blue)

    actual = tuple(mask(color) for color in colors)
    bounds = tuple(field.getbbox() for field in actual)
    if None in bounds or any(mask(color).getbbox() for color in START + END if color not in colors):
        return None
    layouts = (boxes,) if boxes is not None else product(*(origins(bound, size) for bound, size in zip(bounds, SIZES)))

    def visible(field, layout, above):
        if above is not None:
            field.paste(0, frame(layout[above]))
        if cursor is not None:
            field.paste(0, cursor, CURSOR)

    black = None

    def matches(index, layout, above):
        nonlocal black
        expected = Image.new('L', SCREEN)
        box = layout[index]
        inner = inset(box, 1)
        expected.paste(255, inner)
        visible(expected, layout, above)
        cover = layout[above] if above is not None else None
        if (ImageChops.subtract(actual[index], expected).getbbox() is not None or
                not shadow_pixels(image, ImageChops.subtract(expected, actual[index]), cover, colors[index])):
            return False
        # Verify the one-pixel black GDI border independently of the frame.
        if black is None:
            black = mask(BLACK)
        expected.paste(255, box)
        expected.paste(0, inner)
        visible(expected, layout, above)
        return shadow_pixels(image, ImageChops.subtract(expected, black), cover, BLACK)

    for layout in layouts:
        for front in ((focus,) if focus is not None else (0, 1)):
            if matches(front, layout, None) and matches(1 - front, layout, front):
                return layout
    return None


class Drive:
    def __init__(self, proc, stream, serial, deadline):
        self.proc = proc
        self.stream = stream
        self.serial = serial
        self.deadline = deadline
        self.log = b''
        self.pointer = tuple(n // 2 for n in SCREEN)
        self.pointer_on = False

    def update(self):
        self.log += self.serial.read().replace(b'\r', b'')
        if bad := BAD.search(self.log):
            raise RuntimeError(bad.group().decode('ascii', 'replace'))
        if self.proc.poll() is not None:
            raise RuntimeError(f'QEMU exited early (rc={self.proc.returncode})')

    def until(self, label, check, seconds, interval=.03):
        end = min(self.deadline, time.monotonic() + seconds)
        while time.monotonic() < end:
            self.update()
            if result := check():
                return result
            time.sleep(interval)
        raise RuntimeError(f'timed out waiting for {label}')

    def picture(self, label, colors, boxes=None, focus=None, save=None):
        def observe():
            qmp(self.stream, 'screendump', filename=str(LAST))
            with Image.open(LAST) as image:
                if image.size != SCREEN:
                    return None
                cursor = self.pointer if cursor_at(image, self.pointer) else None
                if self.pointer_on and cursor is None:
                    return None
                layout = surface_boxes(image, colors, cursor, boxes, focus)
                if layout is not None and save is not None:
                    image.save(f'{save}.png')
                    if boxes is None:
                        for name, box in zip(('left', 'right'), layout):
                            image.crop(box).save(f'{name}.png')
                return layout

        return self.until(label, observe, 45 if boxes is None else 15, interval=.10)

    def input(self, *events):
        qmp(self.stream, 'input-send-event', events=events)

    def drain_ps2(self):
        # Read the i8042 status only; never consume data from the guest's queue.
        # In particular, don't queue a keyboard scancode ahead of mouse bytes.
        def drained():
            status = qmp(self.stream, 'human-monitor-command', **{'command-line': 'i /xb 0x64'})
            match = re.fullmatch(r'portb\[0x0064\] = (0x[0-9a-fA-F]{2})\s*', status)
            if match is None:
                raise RuntimeError(f'unexpected i8042 status response: {status!r}')
            return (int(match[1], 16) & 1) == 0

        self.until('guest to drain the i8042 output buffer', drained, 3)

    def move(self, target):
        while self.pointer != target:
            x, y = self.pointer
            dx = max(-100, min(100, target[0] - x))
            dy = max(-100, min(100, target[1] - y))
            self.input({'type': 'rel', 'data': {'axis': 'x', 'value': dx}},
                       {'type': 'rel', 'data': {'axis': 'y', 'value': dy}})
            self.drain_ps2()
            self.pointer = x + dx, y + dy
            self.pointer_on = True

    def button(self, down, button='left'):
        self.input({'type': 'btn', 'data': {'button': button, 'down': down}})
        self.drain_ps2()
        self.pointer_on = True

    def key(self, name):
        self.input(*({'type': 'key', 'data': {'key': {'type': 'qcode', 'data': name}, 'down': down}}
                     for down in (True, False)))
        self.drain_ps2()

    def run(self):
        self.until('PS/2 mouse ready', lambda: b'[PS2] mouse ready' in self.log, 45)
        boxes = self.picture('both initial GDI fills', START, save='before')
        points = tuple(exclusive_center(boxes[i], boxes[1 - i]) for i in (0, 1))
        if None in points:
            raise RuntimeError(f'no exclusive click area for both surfaces: {boxes}')
        print(f'Initial GDI surface bounds {boxes}; exclusive PS/2 targets {points}', flush=True)

        colors = START
        for i, name, key, evidence in ((0, 'left', 'a', 'left-a'), (1, 'right', 'b', 'right-b')):
            self.move(points[i])
            self.picture(f'pointer on {name}', colors, boxes)
            self.button(True)
            self.picture(f'{name} focused with unchanged fills after button-down', colors, boxes, focus=i)
            colors = (END[0], START[1]) if i == 0 else END
            self.key(key)
            self.picture(f'only {name} repainted after {key}', colors, boxes, focus=i, save=evidence)
            self.button(False)
            print(f'Only the {name} GDI fill repainted after {key}', flush=True)

        self.move(points[0])
        self.button(True)
        self.picture('left focused before Enter', colors, boxes, focus=0)
        for i, name in enumerate(('left', 'right')):
            if i == 1:
                self.move(points[i])
                self.button(True)
            self.update()
            if DONE[i] in self.log or PASS in self.log:
                raise RuntimeError(f'engine completed before Enter on {name}')
            self.key('ret')
            self.until(f'{name} Enter completion report', lambda: DONE[i] in self.log, 15)
            self.button(False)
            print(f'{name} engine reported completion after Enter', flush=True)
        self.until(PASS.decode().strip(), lambda: PASS in self.log, 15)


def run_session(driver):
    work, seconds, *command = sys.argv[1:]
    os.chdir(work)
    socket = Path('qmp.sock')
    for path in (socket, LAST, *(Path(f'{name}.png') for name in ('before', 'left', 'right', 'left-a', 'right-b'))):
        path.unlink(missing_ok=True)
    deadline = time.monotonic() + int(seconds)
    with ExitStack() as stack:
        stack.callback(socket.unlink, missing_ok=True)
        out = stack.enter_context(open('qemu.out', 'wb'))
        serial_path = Path('serial.log')
        serial_path.write_bytes(b'')
        serial = stack.enter_context(serial_path.open('rb'))
        proc = subprocess.Popen(command, stdout=out, stderr=subprocess.STDOUT)
        stack.callback(stop_process, proc)
        stream = qmp_session(proc, stack, deadline)
        driver(proc, stream, serial, deadline).run()
        qmp(stream, 'quit')
        if proc.wait(timeout=5) != 0:
            raise RuntimeError(f'QEMU shutdown failed (rc={proc.returncode})')
    LAST.unlink()


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        run_session(Drive)
        print(f'PASS: both engine GDI surfaces repainted independently and retired ({Path.cwd()})')
    except (OSError, RuntimeError, subprocess.TimeoutExpired, ValueError) as exc:
        sys.exit(f'Engine screen: {exc} (see serial.log, qemu.out and any last.ppm/PNGs in {sys.argv[1]})')
