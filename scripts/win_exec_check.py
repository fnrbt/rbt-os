#!/usr/bin/env python3
"""Prove the Win32 executive on the native scanout and PS/2 input path."""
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
from composit_qmp import ACTIVE
from engine_screen import CURSOR, FRAME, TITLE, close_point
from qemu_session import qmp, qmp_session, stop_process


SCREEN = (1600, 900)
CLIENT = (320, 200)
RED = (0xe9, 0x43, 0x27)
GREEN = (0x4d, 0xc2, 0x7a)
BLUE = (0x32, 0x69, 0xdf)
WHITE = (255, 255, 255)
MARKERS = ((17, 11, 76, 34), (309, 193, 320, 200))
# Motif menu-button ridge, nine pixels starting at client (3,-12).
# The unfocused button is a separate greyscale sprite, not a tint.
CLOSE_RIDGES = {
    ACTIVE: bytes.fromhex('598BCE A2C4F1' + ' 9EC1EF' * 7),
    (111, 111, 111): bytes(v for v in (154, 140, 143, 146, 147, 146, 143, 145, 148) for _ in range(3)),
}
PASS = b'[WIN] executive PASS'
BAD = re.compile(rb'\[WIN(?:-GPU)?\][^\n]*\bFAIL\b|KERNEL PANIC|\[PANIC\]|\*\*\* system halted')

PROFILES = {'--d3d9': 'Direct3D 9 cube', '--d3d11': 'Direct3D 11 triangle',
            '--vertices': 'Microsoft Tut02_Vertices'}
# Per backend: the per-frame present marker, the other markers that must appear,
# and those that must not. A backend name counts only once its line is complete,
# since serial reads can split it.
GPU_PATHS = {
    'virgl': (b'[WIN] image queued', (b'[WIN-GPU] backend=virgl', b'[GPU-IMAGE] composed'),
              re.compile(rb'\[WIN\] present accepted bytes=|\[GPU-IMAGE\] failed:[^\n]*|'
                         rb'\[WIN-GPU\] backend=(?!virgl\s)\S+\s')),
    'software': (b'[WIN] present accepted bytes=', (b'[WIN-GPU] backend=software',),
                 re.compile(rb'\[WIN\] image queued|\[GPU-IMAGE\] composed|'
                            rb'\[WIN-GPU\] backend=(?!software\s)\S+\s')),
}


def client_pattern(color):
    image = Image.new('RGB', CLIENT, color)
    for rect in MARKERS:
        image.paste(WHITE, rect)
    return image


PATTERNS = {color: client_pattern(color) for color in (RED, GREEN, BLUE)}
COLOR_LUTS = {color: [[255 if i == value else 0 for i in range(256)] for value in color]
              for color in PATTERNS}


def colored_clients(image, cursor=None):
    """Locate the patterned windows and verify every visible client pixel."""
    if image.size != SCREEN or image.mode != 'RGB':
        return None
    channels = image.split()
    boxes = {}
    for color, pattern in PATTERNS.items():
        r, g, b = (channel.point(lut) for channel, lut in zip(channels, COLOR_LUTS[color]))
        box = ImageChops.darker(ImageChops.darker(r, g), b).getbbox()
        if box is None:
            continue
        x, y, right, bottom = box
        if (right - x, bottom - y) != CLIENT:
            return None
        diff = ImageChops.difference(image.crop(box), pattern)
        if cursor is not None:
            cx, cy = cursor[0] - x, cursor[1] - y
            diff.paste(0, (cx, cy), CURSOR)
        if diff.getbbox() is not None:
            return None
        boxes[color] = box
    return boxes


def center(box):
    x, y, right, bottom = box
    return (x + right) // 2, (y + bottom) // 2


def close_visible(image, origin):
    x, y = origin
    title = image.getpixel((x + 35, y - 11))
    return (title in CLOSE_RIDGES and
            image.crop((x + 3, y - 12, x + 12, y - 11)).tobytes() == CLOSE_RIDGES[title])


def motif_frame(image, origin, size):
    x, y = origin
    w, h = size
    if not (FRAME <= x <= image.width - w - FRAME and TITLE <= y <= image.height - h - FRAME
            and close_visible(image, origin)):
        return False
    # The middle lane of each bevel and the title share the base colour.
    base = image.getpixel((x + 35, y - 11))
    return (image.getpixel((x - 2, y + h // 2)) == base
            and image.getpixel((x + w + 1, y + h // 2)) == base
            and image.getpixel((x + w // 2, y + h + 1)) == base)


def titlebar_close(shot, box):
    origin = box[:2]
    with Image.open(shot + '.ppm') as image:
        if not close_visible(image, origin):
            raise RuntimeError(f'{shot}: native titlebar close button not visible at {origin}')
    return close_point(origin)


class Proof:
    rejected = None  # Serial markers of the wrong presentation path, if any.

    def __init__(self, proc, qmp_stream, serial, deadline):
        self.proc = proc
        self.qmp = qmp_stream
        self.serial = serial
        self.deadline = deadline
        self.log = b''
        # gpuProc initializes the native pointer to the scanout center.
        self.pointer = (SCREEN[0] // 2, SCREEN[1] // 2)

    def read_serial(self):
        self.log += self.serial.read()
        bad = BAD.search(self.log)
        if bad:
            raise RuntimeError(bad.group().decode('ascii', 'replace'))
        wrong = self.rejected and self.rejected.search(self.log)
        if wrong:
            raise RuntimeError(f'wrong presentation path: {wrong.group().decode("ascii", "replace").strip()}')

    def update(self):
        self.read_serial()
        if self.proc.poll() is not None:
            raise RuntimeError(f'QEMU exited before the proof completed (rc={self.proc.returncode})')

    def until(self, label, observe, seconds=None, interval=.15):
        end = self.deadline if seconds is None else min(self.deadline, time.monotonic() + seconds)
        while time.monotonic() < end:
            self.update()
            result = observe()
            if result is not None:
                return result
            time.sleep(interval)
        raise RuntimeError(f'timed out waiting for {label}')

    def picture(self, name, matches, seconds=15, vacated=(), cursor=None):
        path = name + '.ppm'

        def observe():
            qmp(self.qmp, 'screendump', filename=path)
            observed = time.monotonic_ns()
            with Image.open(path) as image:
                boxes = colored_clients(image, cursor)
                if boxes is not None and matches(boxes) and all(
                        not close_visible(image, origin) for origin in vacated):
                    return boxes, observed
            return None

        return self.until(path, observe, seconds, interval=.02 if cursor else .15)

    def send_mouse(self, *events):
        qmp(self.qmp, 'input-send-event', events=events)

    def move(self, target):
        while self.pointer != target:
            x, y = self.pointer
            # Pace bounded deltas so PS/2 never saturates a report.
            dx = max(-100, min(100, target[0] - x))
            dy = max(-100, min(100, target[1] - y))
            self.send_mouse({'type': 'rel', 'data': {'axis': 'x', 'value': dx}},
                            {'type': 'rel', 'data': {'axis': 'y', 'value': dy}})
            self.pointer = x + dx, y + dy
            time.sleep(.06)

    def button(self, down):
        self.send_mouse({'type': 'btn', 'data': {'button': 'left', 'down': down}})

    def click(self, where):
        self.move(where)
        self.button(True)
        time.sleep(.1)
        self.button(False)
        self.move((0, 0))

    def repaint(self, name, box, expected, vacated=()):
        where = center(box)
        self.move(where)
        # Measure input submission to the first matching scanout readback,
        # not the paint RPC or the later cursor-cleared verification shot.
        submitted = time.monotonic_ns()
        self.button(True)
        def matches(boxes):
            return boxes == expected

        _, observed = self.picture(f'{name}-sampled', matches, vacated=vacated, cursor=where)
        self.button(False)
        self.move((0, 0))
        self.picture(name, matches, vacated=vacated)
        bound_us = (observed - submitted + 999) // 1000
        print(f'{name}: PS/2 press to first matching scanout <= {bound_us} us', flush=True)
        return name, submitted, observed, bound_us

    def run(self):
        self.until('native PS/2 mouse', lambda: b'[PS2] mouse ready' in self.log or None)
        both, _ = self.picture('before', lambda boxes: boxes.keys() == {RED, GREEN}, 45)
        red, green = both[RED], both[GREEN]

        first = self.repaint('first-blue', red, {BLUE: red, GREEN: green})

        first_close = titlebar_close('first-blue', red)
        self.click(first_close)
        self.picture('survivor', lambda boxes: boxes == {GREEN: green}, vacated=(red[:2],))

        second = self.repaint('survivor-blue', green, {BLUE: green}, vacated=(red[:2],))

        self.update()
        if PASS in self.log:
            raise RuntimeError('executive reported PASS before closing the survivor')
        last_close = titlebar_close('survivor-blue', green)
        self.click(last_close)
        self.picture('closed', lambda boxes: not boxes, vacated=(red[:2], green[:2]))
        self.until(PASS.decode(), lambda: PASS in self.log or None, 15)
        with open('presentation.tsv', 'w', encoding='ascii') as report:
            report.write('event\tinput_monotonic_ns\tscanout_monotonic_ns\tupper_bound_us\n')
            for event, start, observed, bound in (first, second):
                report.write(f'{event}\t{start}\t{observed}\t{bound}\n')


def main():
    work, seconds, *command = sys.argv[1:]
    profile = backend = None
    if command[0] in PROFILES:
        profile = command.pop(0)
        backend = command.pop(0)
        presented, markers, rejected = GPU_PATHS[backend]
        name = f'{PROFILES[profile]} ({backend})'
    else:
        name = 'Win32 DIB'
    os.chdir(work)
    Path('presentation.tsv').unlink(missing_ok=True)
    deadline = time.monotonic() + int(seconds)
    socket = Path('qmp.sock')
    socket.unlink(missing_ok=True)
    with ExitStack() as stack:
        stack.callback(socket.unlink, missing_ok=True)
        out = stack.enter_context(open('qemu.out', 'wb'))
        serial = stack.enter_context(open('serial.log', 'w+b'))
        if backend == 'virgl':
            stack.callback(Path('scanout.sock').unlink, missing_ok=True)
        proc = subprocess.Popen(command, stdout=out, stderr=subprocess.STDOUT)
        stack.callback(stop_process, proc)
        stream = qmp_session(proc, stack, deadline)
        proof = Proof(proc, stream, serial, deadline)
        if profile:
            import d3d9_check
            proof.rejected = rejected
            capture = d3d9_check.egl_scanout if backend == 'virgl' else (
                lambda path: qmp(stream, 'screendump', filename=path))
            if profile == '--d3d9':
                d3d9_check.run(proof, capture, center, titlebar_close, PASS)
            else:
                d3d9_check.run_triangles(proof, capture, center, titlebar_close, PASS, profile, presented)
        else:
            proof.run()
        qmp(stream, 'quit')
        if proc.wait(timeout=5) != 0:
            raise RuntimeError(f'QEMU shutdown failed (rc={proc.returncode})')
        if profile:
            # Include anything logged after the last screenshot.
            proof.read_serial()
            missing = [marker.decode() for marker in (presented, *markers) if marker not in proof.log]
            if missing:
                raise RuntimeError(f'{backend} path not proven, missing serial markers: {missing}')
    action = 'presented' if profile == '--vertices' else 'repainted'
    print(f'PASS: {name} pixels reached scanout; both sessions {action} and closed independently ({work})')


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        main()
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as exc:
        sys.exit(f'Win executive proof: {exc} (see {sys.argv[1]}/serial.log and qemu.out)')
