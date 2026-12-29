#!/usr/bin/env python3
"""Drag and click upstream Nuklear's unmodified D3D9 demo on the real scanout.

CRYSIS_DRIVER=$PWD/scripts/d3d9_nuklear.py D3D_REFERENCE=/abs/dir GL=0 \\
    WORKDIR=/fresh/dir OS_EFI=... ENGINE_PAGES=... \\
    WIN_GPU_WORKER=/abs/gpu-worker.elf bash scripts/crysis_vm.sh

D3D_REFERENCE holds stock WineD3D's initial 800x600 frame, 0.bgra, in the format of
d3d9_parity.py. Before any interaction every client pixel must equal it. WORKDIR
receives that comparison as nuklear-1-initial-client.png, nuklear-1-initial-diff.png
and nuklear-1-initial.json, and after a mismatch also the scanout compared, as
nuklear-1-initial-mismatch.png. A mismatch fails the run, but the interaction below
is still tried, for diagnosis. Its checks are functional only, not pixel parity.

GL=0 captures with QMP screendump; set GL=1 instead to capture the EGL scanout. The
guest must log the matching GPU backend, as for d3d9_pipeline.py.
ENGINE_PAGES must launch nuklear.exe, built by scripts/d3d_apps/nuklear.sh, on
split desktop 10. The "Overview" panel first hides the "Demo" panel. The driver
opens and closes Overview's "Window" tab in place, drags Overview aside by its
title, then selects "hard" in Demo. Each verified scanout is saved in WORKDIR:
nuklear-1-initial.png, nuklear-tab-open.png, nuklear-tab-closed.png,
nuklear-2-held.png (button still down), nuklear-3-moved.png and nuklear-4-hard.png.
A failed tab check still tries the drag, to diagnose input, but fails the run.

nuklear-seen-*.png are unverified scanouts taken after an input, whether or not the
app reacted. nuklear-input.jsonl lists the events submitted to QEMU, the pointer and
button state they request, and whether the scanout showed the cursor there. That
cursor is the compositor's: it does not show that the app received any input.

D3D_MIN_PRESENTS=N, a positive integer, is unset by default. If set, then once every
check above has passed the same session is left running, without input, until N
presents by the app's root have been logged since it started. The final state is then
checked again in a new scanout, nuklear-5-final.png.

After a failure last.ppm holds the last scanout captured, if any. TIMEOUT bounds
every wait for the guest, including that for D3D_MIN_PRESENTS.
"""
import json
import math
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import time

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from d3d9_pipeline import DESKTOP, FAILED, PRESENT, GpuDrive, load_references
from engine_screen import LAST, SCREEN, cursor_at, run_session


EXE = rb'(?:.*\\)?(?i:nuklear\.exe) '
ADMITTED = re.compile(DESKTOP + rb'admitted ' + EXE + rb'root ([1-9][0-9]*)')
EXITED = re.compile(DESKTOP + EXE + rb'exited status [0-9A-Fa-f]{8}')

# Size, clear color, tolerance and the Demo panel's samples. Its coverage does not
# apply here, because Overview is drawn too.
ORACLE = json.loads((Path(__file__).resolve().parent / 'd3d_apps/nuklear.json').read_text())['frames'][0]
WIDTH, HEIGHT = SIZE = ORACLE['width'], ORACLE['height']
CLEAR = tuple(ORACLE['clear'][:3])
TOL = ORACLE['tolerance']

# Everything below is in client pixels, from main.c, overview.c and the default style.
HEADER, PANEL = (40,) * 3, (45,) * 3
LIGHT = 110  # Text is gray 175 before antialiasing; no other fill checked exceeds 100.
LEFT, DRAG = 10, 320  # Overview's initial left edge, and how far to drag it.
GRAB = 94, 16  # In Overview's header; the cursor here covers no pixel checked below.
EASY, HARD = (62, 133), (168, 133)  # Radio button centers.
DEMO_TEXT = {'title': (56, 56, 90, 74), 'button': (75, 92, 118, 108), 'easy': (73, 126, 103, 142),
             'hard': (179, 126, 209, 142), 'background:': (56, 181, 135, 198)}
# What stays clear around the panels, less 3 pixels for their antialiased borders.
INITIAL_CLEAR = (0, 0, 800, 7), (0, 7, 7, 600), (413, 7, 800, 600)
MOVED_CLEAR = ((0, 0, 800, 7), (0, 7, 47, 600), (47, 7, 283, 47), (47, 303, 283, 600),
               (283, 7, 327, 600), (733, 7, 800, 600))
ASIDE = 765, 300  # Clear once Overview has moved, so nothing there is hovered.
# Overview's tabs before the drag. The clicks are apart so they never make a double click.
OPEN_AT, CLOSE_AT = (42, 84), (142, 84)
TABS = 109, 134, 159, 184, 209  # Centers of the tabs below Window, when it is closed.
ROWS = 114, 148, 182, 216, 250  # Centers of Window's checkbox rows, when it is open.
SHIFT = 170  # Five rows of 30 pixels, each with 4 of spacing.
PLAIN = 16, 224, 390, 590  # Bare panel while every tab is closed.

PARK = SCREEN[0] - 1, SCREEN[1] - 1
FRAMES = 3  # The first present after an input may be of a frame begun before it.
PATIENCE = 10  # Seconds to await presents or the cursor before recording their absence.


def min_presents():
    """Return D3D_MIN_PRESENTS, or None if it is unset."""
    value = os.environ.get('D3D_MIN_PRESENTS')
    if value is None:
        return None
    if not re.fullmatch(r'0*[1-9][0-9]*', value):
        raise ValueError(f'D3D_MIN_PRESENTS must be a positive integer: {value!r}')
    return int(value)


def near(got, rgb):
    return all(abs(a - b) <= TOL for a, b in zip(got, rgb))


def flat(client, box, rgb):
    return all(near(ends, (c, c)) for ends, c in zip(client.crop(box).getextrema(), rgb))


def count(client, box, test):
    return sum(n for n, rgb in client.crop(box).getcolors(WIDTH * HEIGHT) if test(rgb))


def light(client, box):
    return count(client, box, lambda rgb: min(rgb) >= LIGHT and max(rgb) - min(rgb) <= 2 * TOL)


def overview(client, x, clear):
    """Describe what is wrong with Overview at left edge x, or return None."""
    for box in clear:
        if not flat(client, box, CLEAR):
            return f'{box} is not clear'
    if not flat(client, (x + 100, 14, x + 360, 36), HEADER):
        return f'no Overview header at x={x}'
    if (n := light(client, (x + 6, 16, x + 66, 34))) < 40:
        return f'Overview title at x={x} has only {n} light pixels'
    body = x + 6, 42, x + 390, 596
    if (n := count(client, body, lambda rgb: near(rgb, PANEL))) < (body[2] - body[0]) * (body[3] - body[1]) / 2:
        return f'Overview body at x={x} has only {n} panel pixels'
    if (n := light(client, body)) < 100:
        return f'Overview contents at x={x} have only {n} light pixels'
    if not flat(client, (x + 10, 560, x + 390, HEIGHT), PANEL):
        return f'Overview at x={x} does not reach the bottom'
    return None


def initial(client):
    return overview(client, LEFT, INITIAL_CLEAR)


def tabs(client, shift):
    """Check that the five tabs below Window are shift pixels below their closed places."""
    for y in (tab + shift for tab in TABS):
        if not flat(client, (200, y - 4, 380, y + 5), HEADER):
            return f'no tab at y={y}'
        if (n := light(client, (36, y - 7, 90, y + 8))) < 15:
            return f'tab at y={y} has only {n} light pixels'
    return None


def closed(client):
    if fault := initial(client) or tabs(client, 0):
        return fault
    return None if flat(client, PLAIN, PANEL) else f'{PLAIN} is not plain'


def opened(client):
    """Check Window's nine checkbox labels, the last in PLAIN, and the displaced tabs."""
    if fault := initial(client) or tabs(client, SHIFT):
        return fault
    for y in ROWS:
        for x in (26, 212)[:1 if y == ROWS[-1] else 2]:
            if (n := light(client, (x, y - 10, x + 178, y + 11))) < 15:
                return f'checkbox at {x},{y} has only {n} light pixels'
    return None


def moved(client, selected, other):
    """Check Overview after the drag, and the Demo panel it uncovered."""
    if fault := overview(client, LEFT + DRAG, MOVED_CLEAR):
        return fault
    for x, y, *rgba in ORACLE['samples']:
        if not near(got := client.getpixel((x, y)), rgba[:3]):
            return f'Demo sample {x},{y} is {got}, expected {tuple(rgba[:3])}'
    for name, box in DEMO_TEXT.items():
        if (n := light(client, box)) < 15:
            return f'Demo text {name!r} has only {n} light pixels'
    # A radio button is a gray 100 disc; the selected one has a gray 45 dot in it.
    dot, disc = (client.crop((x - 1, y - 1, x + 2, y + 2)).convert('L').getextrema() for x, y in (selected, other))
    if dot[1] > 60 or disc[0] < 90:
        return f'radio centers: {selected} is {dot}, expected dark; {other} is {disc}, expected light'
    return None


class Nuklear(GpuDrive):
    def __init__(self, reference, target, *session):
        super().__init__(*session)
        self.reference = reference
        self.target = target
        self.parsed = 0
        self.root = None
        self.presents = 0
        self.left = False
        self.inputs = Path('nuklear-input.jsonl')
        self.inputs.write_text('')

    def record(self, **entry):
        with self.inputs.open('a') as out:
            print(json.dumps(entry), file=out)

    def input(self, *events):
        super().input(*events)
        self.record(submitted=events)

    def update(self):
        super().update()
        end = self.log.rfind(b'\n') + 1
        lines = self.log[self.parsed:end].split(b'\n')
        self.parsed = end
        for line in lines:
            text = line.decode('ascii', 'replace')
            if FAILED.fullmatch(line):
                raise RuntimeError(f'guest failure: {text}')
            self.gpu_line(line, text)
            if EXITED.fullmatch(line):
                raise RuntimeError(f'nuklear.exe exited early: {text}')
            if match := ADMITTED.fullmatch(line):
                if self.root is not None:
                    raise RuntimeError(f'nuklear.exe admitted twice: {text}')
                self.root = int(match[1])
            elif b'[NT-GPU] presented' in line:
                match = PRESENT.fullmatch(line)
                if match is None:
                    raise RuntimeError(f'malformed present: {text}')
                root, _, *size = map(int, match.groups())
                if root != self.root or tuple(size) != SIZE:
                    raise RuntimeError(f'expected root {self.root}, size {SIZE}: {text}')
                self.presents += 1

    def within(self, label, check, seconds, interval=.03):
        """Return whether check passes in time. Guest failures and TIMEOUT still raise."""
        end = time.monotonic() + seconds
        late = object()
        return self.until(label, lambda: check() or (late if time.monotonic() >= end else None),
                          math.inf, interval) is not late

    def settle(self, seconds=math.inf):
        """Let the guest present new frames, so its next input is not merged with the last."""
        self.update()
        target = self.presents + FRAMES
        return self.within(f'present {target}', lambda: self.presents >= target, seconds)

    def client_origin(self, image):
        """Prefer the logged viewport, which does not depend on any client pixel."""
        if self.viewport is not None and self.viewport[2:] == SIZE:
            return self.viewport[:2]
        return self.locate(image)

    def locate(self, image):
        """Find the client by its top row, which is all clear."""
        data, row = image.tobytes(), bytes(CLEAR) * WIDTH
        offset = data.find(row)
        while offset >= 0 and offset % 3:
            offset = data.find(row, offset + 1)
        y, x = divmod(offset // 3, SCREEN[0])
        if offset < 0 or x + WIDTH > PARK[0] or y + HEIGHT > PARK[1]:
            return None
        return x, y

    def match(self, name, check, seconds=math.inf):
        """Save the first scanout, after new presents, whose client passes check.

        If seconds run out before TIMEOUT does, return what was wrong.
        """
        if not self.settle(seconds):
            return f'{name}: no new presents'
        mismatch = None

        def observe():
            nonlocal mismatch
            self.capture()
            with Image.open(LAST) as image:
                if image.mode != 'RGB' or image.size != SCREEN:
                    mismatch = f'scanout is {image.mode} {image.size}'
                    return False
                origin = self.locate(image)
                if origin is None:
                    mismatch = f'no {WIDTH}x{HEIGHT} client, clear of the parked cursor, found by its clear row'
                elif self.origin not in (None, origin):
                    mismatch = f'client moved from {self.origin} to {origin}'
                else:
                    x, y = origin
                    mismatch = check(image.crop((x, y, x + WIDTH, y + HEIGHT)))
                if mismatch is not None:
                    return False
                image.save(f'{name}.png')
                self.origin = origin
                return True

        try:
            matched = self.within(f'{name} pixels', observe, seconds, interval=.10)
        except RuntimeError as exc:
            raise RuntimeError(f'{exc}; {mismatch}') from exc
        if not matched:
            return f'{name}: {mismatch}'
        self.update()  # An exit by now is a failure.
        print(f'{name}: matched, client at {self.origin}, {self.presents} presents by root {self.root}', flush=True)
        return None

    def after_input(self, name):
        """Record the state requested and, if named, the scanout seen, whatever it shows."""
        entry = {'requested': {'client': [a - b for a, b in zip(self.pointer, self.origin)],
                               'screen': self.pointer, 'left_down': self.left},
                 'new_presents': self.settle(PATIENCE)}
        if name is not None:
            def cursor():
                self.capture()
                with Image.open(LAST) as image:
                    return image.mode == 'RGB' and image.size == SCREEN and cursor_at(image, self.pointer)

            entry['cursor_seen'] = self.within(f'the cursor for {name}', cursor, PATIENCE, interval=.10)
            entry['png'] = f'nuklear-seen-{name}.png'
            with Image.open(LAST) as image:
                image.save(entry['png'])
            print(json.dumps(entry), flush=True)
        self.record(**entry)

    def point(self, u, v, name=None):
        self.move((self.origin[0] + u, self.origin[1] + v))
        self.after_input(name)

    def press(self, down, name=None):
        self.button(down)
        self.left = down
        self.after_input(name)

    def park(self):
        self.point(*ASIDE)  # The app sees no motion outside, so first end any hover.
        self.move(PARK)

    def run(self):
        self.until('PS/2 mouse ready', lambda: b'[PS2] mouse ready' in self.log, math.inf)
        self.move(PARK)
        self.until('a nuklear.exe present', lambda: self.presents, math.inf)
        unequal = self.exact('nuklear-1-initial', self.reference, self.client_origin)
        if unequal is None:
            print(f'nuklear-1-initial: every pixel equals the reference, client at {self.origin}', flush=True)
        else:
            print(f'FAILED parity: {unequal}; trying the interaction anyway', flush=True)
        try:
            if unequal is not None:
                self.match('nuklear-1-initial', initial)  # Otherwise toggle() checks the equal scanout.
            self.interact()
            self.check_backend()
        except RuntimeError as exc:
            if unequal is None:
                raise
            raise RuntimeError(f'{exc}; earlier, parity failed: {unequal}') from exc
        if unequal is not None:
            raise RuntimeError(f'parity failed: {unequal}; the interaction checks then passed')
        if self.target is not None:
            self.hold()

    def hold(self):
        """Await the target without input, then check the final state in a new scanout."""
        self.until(f'D3D_MIN_PRESENTS={self.target}', lambda: self.presents >= self.target, math.inf)
        self.match('nuklear-5-final', lambda client: moved(client, HARD, EASY))
        print(f'nuklear-hold: final count {self.presents} presents by root {self.root}, target {self.target}',
              flush=True)

    def interact(self):
        # The checks before and after each action exclude each other, so every match
        # below that follows an action is of a frame drawn in response to it.
        fault = self.toggle()
        if fault is not None:
            print(f'FAILED tab check: {fault}; trying the drag anyway', flush=True)
        try:
            self.drag()
        except RuntimeError as exc:
            if fault is None:
                raise
            raise RuntimeError(f'{exc}; earlier, the tab check failed: {fault}') from exc
        if fault is not None:
            raise RuntimeError(f'the tab check failed: {fault}; the drag and radio checks then passed')

    def toggle(self):
        """Open and close the Window tab in place. Return any fault, leaving time to drag."""
        x, y = self.origin
        with Image.open('nuklear-1-initial.png') as image:
            before = closed(image.crop((x, y, x + WIDTH, y + HEIGHT)))
        for name, at, check in (('open', OPEN_AT, opened), ('closed', CLOSE_AT, closed)):
            self.point(*at, f'tab-{name}-target')
            self.press(True, f'tab-{name}-held')
            self.press(False, f'tab-{name}-released')
            self.park()
            if fault := self.match(f'nuklear-tab-{name}', check, (self.deadline - time.monotonic()) / 4):
                return fault
        return before and f'before any click: {before}'

    def drag(self):
        self.point(*GRAB, 'drag-target')
        self.press(True, 'drag-start')
        for step in range(1, 5):
            self.point(GRAB[0] + DRAG * step // 4, GRAB[1], 'drag-end' if step == 4 else None)
        # Release only once the scanout shows the panel in place.
        self.match('nuklear-2-held', lambda client: moved(client, EASY, HARD))
        self.press(False, 'drag-released')
        self.park()
        self.match('nuklear-3-moved', lambda client: moved(client, EASY, HARD))

        self.point(*HARD)
        self.press(True)
        self.press(False)
        self.park()
        self.match('nuklear-4-hard', lambda client: moved(client, HARD, EASY))


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        target = min_presents()  # Reject a bad target or reference before starting QEMU.
        reference, = load_references((SIZE,))
        run_session(lambda *session: Nuklear(reference, target, *session))
        print('PASS: the initial nuklear.exe frame equals its reference; functionally, it then opened and closed '
              f'a tab, moved Overview, uncovered Demo and selected hard ({Path.cwd()})')
    except (OSError, RuntimeError, subprocess.TimeoutExpired, ValueError) as exc:
        sys.exit(f'Nuklear: {exc} (see serial.log, qemu.out and any last.ppm/PNGs in {sys.argv[1]})')
